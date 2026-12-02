using System;
using System.Collections.Generic;
using System.Reflection;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Util;
using Vintagestory.GameContent;

namespace TorchTime
{
    public class TorchTimeConfig
    {
        public bool ShowBurnTime = true;
        public bool Automation = true;
        public bool RefreshOldTorches = true;
        public int RefreshAtHours = 24;
        public bool ReplaceBurntOut = true;
        public bool ReplaceExtinct = true;
    }

    public class TorchTimeSystem : ModSystem
    {
        const string ConfigFile = "tildestorchtime.json";
        const int RetryMs = 3000;
        const float MaxScanRange = 6f;
        public static TorchTimeConfig Config = new TorchTimeConfig();
        ICoreClientAPI capi;
        MethodInfo tryDestroy, tryPlace;
        readonly Dictionary<BlockPos, long> sentAt = new Dictionary<BlockPos, long>();
        bool failed;

        public override bool ShouldLoad(EnumAppSide forSide) => forSide == EnumAppSide.Client;

        public override void StartClientSide(ICoreClientAPI api)
        {
            capi = api;
            LoadConfig();
            // Integrated Mod Manager pushes this after saving the file from its menu
            api.Event.RegisterEventBusListener((string _, ref EnumHandling _, IAttribute _) => LoadConfig(), filterByEventName: "imm." + Mod.Info.ModID);
            HookConfigLib();
            // ClientMain's own handlers for a finished left click and a right click place
            tryDestroy = api.World.GetType().GetMethod("OnPlayerTryDestroyBlock");
            tryPlace = api.World.GetType().GetMethod("OnPlayerTryPlace");
            // Block types come from the server, so they're only complete here
            api.Event.BlockTexturesLoaded += () =>
            {
                foreach (Block block in api.World.Blocks)
                    if (block is BlockTorch && block.Attributes?["transientProps"].Exists == true)
                        block.BlockBehaviors = block.BlockBehaviors.Append(new BurnTimeInfo(block));
            };
            // One torch per 250 ms is 8 break/place events a second, under the server's burst limit of 40 in 2 s
            api.Event.RegisterGameTickListener(_ => RefreshOne(), 250);
        }

        void LoadConfig()
        {
            failed = false;
            try { Config = capi.LoadModConfig<TorchTimeConfig>(ConfigFile) ?? new TorchTimeConfig(); }
            catch (Exception e)
            {
                // Left as is so a typo can be fixed by hand
                capi.Logger.Error("[{0}] {1} unreadable, using defaults: {2}", Mod.Info.ModID, ConfigFile, e.Message);
                Config = new TorchTimeConfig();
                return;
            }
            // Writes defaults on first run and adds options new to this version
            capi.StoreModConfig(Config, ConfigFile);
        }

        // ConfigLib builds its menu from assets/tildestorchtime/config/configlib-patches.json and saves to our file.
        // Its SettingChanged event is bound by name, so the mod builds and runs without ConfigLib.
        void HookConfigLib()
        {
            ModSystem configLib = capi.ModLoader.IsModEnabled("configlib") ? capi.ModLoader.GetModSystem("ConfigLib.ConfigLibModSystem") : null;
            EventInfo changed = configLib?.GetType().GetEvent("SettingChanged");
            if (changed == null) return;
            try
            {
                MethodInfo handler = GetType().GetMethod(nameof(OnConfigLibSetting), BindingFlags.Instance | BindingFlags.NonPublic);
                changed.AddEventHandler(configLib, Delegate.CreateDelegate(changed.EventHandlerType, this, handler));
            }
            catch (Exception e) { capi.Logger.Warning("[{0}] ConfigLib found but not hooked: {1}", Mod.Info.ModID, e.Message); }
        }

        // Applies a value as soon as it changes in ConfigLib's menu; the setting's name is our field name
        void OnConfigLibSetting(string domain, object config, object setting)
        {
            if (domain != Mod.Info.ModID) return;
            FieldInfo field = typeof(TorchTimeConfig).GetField(setting.GetType().GetProperty("YamlCode")?.GetValue(setting) as string ?? "");
            if (field == null || setting.GetType().GetProperty("Value")?.GetValue(setting) is not JsonObject value) return;
            try { field.SetValue(Config, value.Token.ToObject(field.FieldType)); }
            catch (Exception e) { capi.Logger.Warning("[{0}] ConfigLib value for {1} ignored: {2}", Mod.Info.ModID, field.Name, e.Message); }
        }

        void RefreshOne()
        {
            if (!Config.Automation || failed) return;
            IClientPlayer player = capi.World.Player;
            // Sneaking makes the torch's TryPlaceBlock refuse, which would leave it broken
            if (player?.Entity == null || player.WorldData.CurrentGameMode == EnumGameMode.Spectator || player.Entity.Controls.ShiftKey) return;
            if (player.InventoryManager.ActiveHotbarSlot?.Itemstack?.Block is not BlockTorch held || held.Variant["state"] != "lit") return;
            long now = capi.World.ElapsedMilliseconds;
            Vec3d eye = player.Entity.Pos.XYZ.Add(player.Entity.LocalEyePos);
            // Survival reach is 4.5. Creative reach is far larger, and scanning a cube that size 4 times a second lags
            float range = Math.Min(player.WorldData.PickingRange, MaxScanRange);
            BlockPos at = player.Entity.Pos.AsBlockPos;
            IBlockAccessor ba = capi.World.BlockAccessor;
            BlockPos target = null;
            ba.WalkBlocks(at.AddCopy(-(int)Math.Ceiling(range)), at.AddCopy((int)Math.Ceiling(range)), (block, x, y, z) =>
            {
                if (target != null || block is not BlockTorch || block.Variant["type"] != held.Variant["type"]) return;
                var pos = new BlockPos(x, y, z, at.dimension);
                if (sentAt.TryGetValue(pos, out long ms) && now - ms < RetryMs || !IsDue(block, pos)) return;
                // Same reach test as the server's IsInInteractionRangeOf, without its 0.25 slack
                foreach (Cuboidf box in block.GetSelectionBoxes(ba, pos))
                    if (box.ToDouble().Translate(x, y, z).ShortestDistanceFrom(eye) <= range) { target = pos; return; }
            });
            if (target == null || capi.World.Claims.TestAccess(player, target, EnumBlockAccessFlags.BuildOrBreak) != EnumWorldAccessResponse.Granted) return;
            sentAt[target] = now;
            Block torch = ba.GetBlock(target);
            var sel = new BlockSelection { Position = target, Face = BlockFacing.FromCode(torch.Variant["orientation"]), HitPosition = new Vec3d(0.5, 0.5, 0.5), Block = torch };
            // ClientMain's claim check and neighbour update read the crosshair selection, not the one passed in,
            // and it's null when looking at nothing. Point it at the torch for these two calls, then put it back.
            BlockSelection crosshair = player.Entity.BlockSelection;
            try
            {
                player.Entity.BlockSelection = sel;
                tryDestroy.Invoke(capi.World, new object[] { sel });
                sel.Block = null;
                tryPlace.Invoke(capi.World, new object[] { sel, null });
            }
            catch (Exception e)
            {
                // Stops until the config is reloaded or the game restarts, so one fault can't repeat 4 times a second
                failed = true;
                capi.Logger.Error("[{0}] Torch refresh failed at {1}, automation paused: {2}", Mod.Info.ModID, target, e);
            }
            finally { player.Entity.BlockSelection = crosshair; }
        }

        // Burnt-out torches drop nothing, so replacing one costs a torch from hand; extinct ones drop an extinct torch
        bool IsDue(Block torch, BlockPos pos) => torch.Variant["state"] switch
        {
            "lit" => Config.RefreshOldTorches && capi.World.BlockAccessor.GetBlockEntity(pos) is BlockEntityTransient be && HoursLeft(capi.World, be) <= Config.RefreshAtHours,
            "burnedout" => Config.ReplaceBurntOut,
            "extinct" => Config.ReplaceExtinct,
            _ => false
        };

        public static double HoursLeft(IWorldAccessor world, BlockEntityTransient be)
        {
            var tree = new TreeAttribute();
            be.ToTreeAttributes(tree);
            return tree.GetDouble("transitionHoursLeft")
                - (world.Calendar.TotalDays - tree.GetDouble("lastCheckAtTotalDays")) * world.Calendar.HoursPerDay;
        }
    }

    public class BurnTimeInfo : BlockBehavior
    {
        public BurnTimeInfo(Block block) : base(block) { }

        // The server never resyncs these, so count down from the client copy (chunk load or placement)
        public override string GetPlacedBlockInfo(IWorldAccessor world, BlockPos pos, IPlayer forPlayer)
        {
            if (!TorchTimeSystem.Config.ShowBurnTime || world.BlockAccessor.GetBlockEntity(pos) is not BlockEntityTransient be) return "";
            int hours = (int)Math.Ceiling(TorchTimeSystem.HoursLeft(world, be));
            return hours > 0 ? $"Burns out in {hours} hour{(hours == 1 ? "" : "s")}\n" : "Burning out\n";
        }
    }
}
