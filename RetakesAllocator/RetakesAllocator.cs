using System.Text;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Core.Attributes;
using CounterStrikeSharp.API.Core.Attributes.Registration;
using CounterStrikeSharp.API.Core.Capabilities;
using CounterStrikeSharp.API.Core.Translations;
using CounterStrikeSharp.API.Modules.Admin;
using CounterStrikeSharp.API.Modules.Commands;
using CounterStrikeSharp.API.Modules.Entities;
using CounterStrikeSharp.API.Modules.Entities.Constants;
using CounterStrikeSharp.API.Modules.Memory.DynamicFunctions;
using CounterStrikeSharp.API.Modules.Timers;
using CounterStrikeSharp.API.Modules.Utils;
using RetakesAllocatorCore.Managers;
using RetakesAllocator.Menus;
using RetakesAllocatorCore;
using RetakesAllocatorCore.Config;
using RetakesAllocatorCore.Db;
using SQLitePCL;
using RetakesAllocator.AdvancedMenus;
using static RetakesAllocatorCore.PluginInfo;
using RetakesPluginShared;
using RetakesPluginShared.Events;
using CounterStrikeSharp.API.Modules.Events;

namespace RetakesAllocator;

public class RetakesAllocator : BasePlugin
{
    public override string ModuleName => "Retakes Allocator Plugin";
    public override string ModuleVersion => PluginInfo.Version;
    public override string ModuleAuthor => "Yoni Lerner, B3none, Gold KingZ (Forked by Miksen)";
    public override string ModuleDescription => "https://github.com/mrc4tt/cs2-retakes-allocator";

    private readonly AllocatorMenuManager _allocatorMenuManager = new();
    private readonly AdvancedGunMenu _advancedGunMenu = new();
    private readonly WeaponPoolAdmin _weaponPoolAdmin;
    private readonly AdminWeaponsMenu _adminWeaponsMenu;
    // Root admins who got the "!gpool / !gphelp" chat hint on this map.
    private readonly HashSet<ulong> _adminsHintedThisMap = new();
    private readonly Dictionary<CCSPlayerController, Dictionary<ItemSlotType, CsItem>> _allocatedPlayerItems = new();
    private IRetakesPluginEventSender? RetakesPluginEventSender { get; set; }

    private CustomGameData? CustomFunctions { get; set; }

    private bool IsAllocatingForRound { get; set; }
    private string _bombsite = "";
    private bool _announceBombsite;
    private bool _bombsiteAnnounceOneTime;

    public RetakesAllocator()
    {
        // The center gun menu caches its weapon lists; drop them whenever the pool changes.
        _weaponPoolAdmin = new WeaponPoolAdmin(() => _advancedGunMenu.InvalidateWeaponCache());
        _adminWeaponsMenu = new AdminWeaponsMenu(_weaponPoolAdmin, this);
    }

    #region Setup

    public override void Load(bool hotReload)
    {
        Configs.Shared.Module = ModuleDirectory;
        
        Log.Debug($"Loaded. Hot reload: {hotReload}");
        ResetState();
        Batteries.Init();

        RegisterListener<Listeners.OnMapStart>(mapName =>
        {
            ResetState();
            _adminsHintedThisMap.Clear();
            Log.Debug($"Setting map name {mapName}");
            RoundTypeManager.Instance.SetMap(mapName);
            // Picks up a retakes plugin that was (re)loaded since we last subscribed.
            TrySubscribeToRetakesEvents();
        });

        Configs.MigrateLegacyGamedata(ModuleDirectory);

        _ = Task.Run(async () =>
        {
            var downloadedNewGameData = await Helpers.DownloadMissingFiles();
            if (!downloadedNewGameData)
            {
                return;
            }

            Server.NextFrame(() =>
            {
                CustomFunctions ??= new();
                // Must unhook the old functions before reloading and rehooking
                CustomFunctions.CCSPlayer_ItemServices_CanAcquireFunc?.Unhook(OnWeaponCanAcquire, HookMode.Pre);
                CustomFunctions.LoadCustomGameData();
                if (Configs.GetConfigData().EnableCanAcquireHook)
                {
                    CustomFunctions.CCSPlayer_ItemServices_CanAcquireFunc?.Hook(OnWeaponCanAcquire, HookMode.Pre);
                }
            });

        });

        if (Configs.GetConfigData().UseOnTickFeatures)
        {
            RegisterListener<Listeners.OnTick>(OnTick);
        }

        if (Configs.GetConfigData().MigrateOnStartup)
        {
            Queries.Migrate();
        }

        CustomFunctions = new();

        if (Configs.GetConfigData().EnableCanAcquireHook)
        {
            CustomFunctions.CCSPlayer_ItemServices_CanAcquireFunc?.Hook(OnWeaponCanAcquire, HookMode.Pre);
        }

        if (hotReload)
        {
            HandleHotReload();
        }
        else if (IsMapRunning())
        {
            // Loaded with css_plugins load while a map is already running (how fshost's
            // CustomCommands switches to retakes): OnMapStart already fired for this map.
            RoundTypeManager.Instance.SetMap(Server.MapName);
        }

        // css_plugins load never calls OnAllPluginsLoaded, so subscribe here as well. The
        // retakes plugin is normally loaded just before us; if it is not there yet, retry
        // for a while instead of silently never allocating.
        if (!TrySubscribeToRetakesEvents())
        {
            var attempts = 0;
            _subscribeRetryTimer = AddTimer(1.0f, () =>
            {
                attempts++;
                if (TrySubscribeToRetakesEvents() || attempts >= 30)
                {
                    if (RetakesPluginEventSender is null)
                    {
                        Log.Error(
                            "Retakes plugin event sender not found. Is the retakes plugin loaded? " +
                            "Players will not receive weapons until it is (or until the next map).");
                    }

                    _subscribeRetryTimer?.Kill();
                    _subscribeRetryTimer = null;
                }
            }, TimerFlags.REPEAT);
        }
    }

    private CounterStrikeSharp.API.Modules.Timers.Timer? _subscribeRetryTimer;

    private static bool IsMapRunning()
    {
        try
        {
            return !string.IsNullOrEmpty(Server.MapName);
        }
        catch
        {
            // Globals are not available before the first map has started.
            return false;
        }
    }

    // Subscribe here rather than in Load(): capabilities registered by other plugins
    // (retakes_plugin:event_sender) are only guaranteed available once every plugin's
    // Load() has run. A timer-based grab during Load() races plugin load order and
    // silently fails when the allocator loads before the retakes plugin.
    public override void OnAllPluginsLoaded(bool hotReload)
    {
        if (!TrySubscribeToRetakesEvents())
        {
            Log.Error(
                "Failed to subscribe to retakes plugin events. " +
                "Is the retakes plugin loaded? Players will not receive weapons without it.");
        }
    }

    /// <summary>
    /// Subscribes to the retakes plugin's event sender. Always re-reads the capability, so a
    /// retakes plugin that was unloaded and loaded again (a new sender instance) is picked up
    /// and the stale sender is dropped. Idempotent; returns false when retakes is not loaded.
    /// </summary>
    private bool TrySubscribeToRetakesEvents()
    {
        IRetakesPluginEventSender? sender;
        try
        {
            sender = new PluginCapability<IRetakesPluginEventSender>("retakes_plugin:event_sender").Get();
        }
        catch (Exception ex)
        {
            Log.Debug($"Retakes plugin event sender not available: {ex.Message}");
            sender = null;
        }

        if (sender is null)
        {
            return false;
        }

        if (!ReferenceEquals(sender, RetakesPluginEventSender))
        {
            UnsubscribeFromRetakesEvents();
            RetakesPluginEventSender = sender;
        }

        sender.RetakesPluginEventHandlers -= RetakesEventHandler;
        sender.RetakesPluginEventHandlers += RetakesEventHandler;
        Log.Debug("Subscribed to retakes plugin events");
        return true;
    }

    private void UnsubscribeFromRetakesEvents()
    {
        if (RetakesPluginEventSender is null)
        {
            return;
        }

        try
        {
            RetakesPluginEventSender.RetakesPluginEventHandlers -= RetakesEventHandler;
        }
        catch (Exception ex)
        {
            // The retakes plugin may already be unloaded; nothing left to detach from.
            Log.Debug($"Could not unsubscribe from retakes plugin events: {ex.Message}");
        }

        RetakesPluginEventSender = null;
    }

    private void ResetState(bool loadConfig = true)
    {
        if (loadConfig)
        {
            Configs.Load(ModuleDirectory, true);
        }

        Translator.Initialize(Localizer);

        RoundTypeManager.Instance.SetNextRoundTypeOverride(null);
        RoundTypeManager.Instance.SetCurrentRoundType(null);
        RoundTypeManager.Instance.Initialize();

        _allocatedPlayerItems.Clear();
        _bombsite = "";
        _announceBombsite = false;
        _bombsiteAnnounceOneTime = false;
    }

    private void HandleHotReload()
    {
        Server.ExecuteCommand($"map {Server.MapName}");
    }

    public override void Unload(bool hotReload)
    {
        Log.Debug("Unloaded");
        _adminWeaponsMenu.CloseAll();
        ResetState(loadConfig: false);
        Queries.Disconnect();

        _subscribeRetryTimer?.Kill();
        _subscribeRetryTimer = null;
        UnsubscribeFromRetakesEvents();

        // Unhook regardless of the current EnableCanAcquireHook value: css_reload_allocator_config
        // can flip it after the hook was installed, and a hook left behind points into this
        // plugin's unloaded assembly.
        try
        {
            CustomFunctions?.CCSPlayer_ItemServices_CanAcquireFunc?.Unhook(OnWeaponCanAcquire, HookMode.Pre);
        }
        catch (Exception ex)
        {
            Log.Debug($"CanAcquire unhook failed: {ex.Message}");
        }
    }

    private void RetakesEventHandler(object? _, IRetakesPluginEvent @event)
    {
        Log.Trace("Got retakes event");
        Action? handler = @event switch
        {
            AllocateEvent => HandleAllocateEvent,
            _ => null
        };
        handler?.Invoke();
    }

    #endregion

    #region Commands

    [ConsoleCommand("css_nextround", "Opens the menu to vote for the next round type.")]
    [CommandHelper(whoCanExecute: CommandUsage.CLIENT_ONLY)]
    public void OnNextRoundCommand(CCSPlayerController? player, CommandInfo commandInfo)
    {
        if (!Helpers.PlayerIsValid(player))
        {
            commandInfo.ReplyToCommand($"{MessagePrefix}{Translator.Instance.ForPlayer(player, "command.player_only")}");
            return;
        }

        if (!Configs.GetConfigData().EnableNextRoundTypeVoting)
        {
            commandInfo.ReplyToCommand($"{MessagePrefix}{Translator.Instance.ForPlayer(player, "vote.disabled")}");
            return;
        }

        _allocatorMenuManager.OpenMenuForPlayer(player!, MenuType.NextRoundVote);
    }

    [ConsoleCommand("css_gun")]
    [CommandHelper(usage: "<gun> [T|CT]", whoCanExecute: CommandUsage.CLIENT_ONLY)]
    public void OnWeaponCommand(CCSPlayerController? player, CommandInfo commandInfo)
    {
        HandleWeaponCommand(player, commandInfo);
    }

    private void HandleWeaponCommand(CCSPlayerController? player, CommandInfo commandInfo)
    {
        if (!Helpers.PlayerIsValid(player))
        {
            return;
        }

        var playerId = Helpers.GetSteamId(player);
        var currentTeam = player!.Team;

        using var langScope = Translator.PlayerScope(player);
        var result = OnWeaponCommandHelper.Handle(
            Helpers.CommandInfoToArgList(commandInfo),
            playerId,
            RoundTypeManager.Instance.GetCurrentRoundType(),
            currentTeam,
            false,
            out var selectedWeapon
        );
        Helpers.WriteNewlineDelimited(result, commandInfo.ReplyToCommand);

        if (Helpers.IsWeaponAllocationAllowed() && selectedWeapon is not null)
        {
            var selectedWeaponAllocationType =
                WeaponHelpers.GetWeaponAllocationTypeForWeaponAndRound(RoundTypeManager.Instance.GetCurrentRoundType(),
                    currentTeam,
                    selectedWeapon.Value);
            if (selectedWeaponAllocationType is not null)
            {
                Helpers.RemoveWeapons(
                    player,
                    item =>
                        WeaponHelpers.GetWeaponAllocationTypeForWeaponAndRound(
                            RoundTypeManager.Instance.GetCurrentRoundType(), currentTeam, item) ==
                        selectedWeaponAllocationType
                );

                var slotType = WeaponHelpers.GetSlotTypeForItem(selectedWeapon.Value);
                var slot = WeaponHelpers.GetSlotNameForSlotType(slotType);
                AllocateItemsForPlayer(player, new List<CsItem> {selectedWeapon.Value}, slot);
            }
        }
    }

    [ConsoleCommand("css_awp", "Join or leave the AWP queue.")]
    [CommandHelper(whoCanExecute: CommandUsage.CLIENT_ONLY)]
    public void OnAwpCommand(CCSPlayerController? player, CommandInfo commandInfo)
    {
        if (!Helpers.PlayerIsValid(player))
        {
            return;
        }

        var playerId = Helpers.GetSteamId(player);
        if (playerId == 0)
        {
            commandInfo.ReplyToCommand(Translator.Instance.ForPlayer(player, "guns_menu.invalid_steam_id"));
            return;
        }

        var currentTeam = player!.Team;

        if (Configs.GetConfigData().NumberOfExtraVipChancesForPreferredWeapon == -1 && !Helpers.IsVip(player))
        {
            var message = Translator.Instance.ForPlayer(player, "weapon_preference.only_vip_can_use");
            commandInfo.ReplyToCommand($"{MessagePrefix}{message}");
            return;
        }

        // Queries.GetUserSettings is a real database round trip. Blocking the game thread on
        // it (the old Task.Run(...).Result) froze the whole server for the duration of the
        // query, which every connected player sees as a lag/choke spike. Run it off-thread and
        // deliver the reply on the next frame instead.
        var currentRoundType = RoundTypeManager.Instance.GetCurrentRoundType();
        var playerSlot = player.Slot;
        // The reply is built off the game thread: capture the player's language here.
        var playerCulture = player.GetLanguage();

        _ = Task.Run(async () =>
        {
            using var langScope = Translator.CultureScope(playerCulture);
            Tuple<string, CsItem?> result;
            try
            {
                var currentPreferredSetting = (await Queries.GetUserSettings(playerId))
                    ?.GetWeaponPreference(currentTeam, WeaponAllocationType.Preferred);

                result = await OnWeaponCommandHelper.HandleAsync(
                    new List<string> {CsItem.AWP.ToString()},
                    playerId,
                    currentRoundType,
                    currentTeam,
                    currentPreferredSetting is not null
                );
            }
            catch (Exception e)
            {
                Console.WriteLine($"{LogPrefix}css_awp failed for {playerId}: {e.Message}");
                return;
            }

            Server.NextFrame(() =>
            {
                // The player may have disconnected (or their slot been reused) while the
                // query was in flight.
                var target = Utilities.GetPlayerFromSlot(playerSlot);
                if (target is null || !target.IsValid || Helpers.GetSteamId(target) != playerId)
                {
                    return;
                }

                Helpers.WriteNewlineDelimited(result.Item1, target.PrintToChat);
            });
        });
    }

    [ConsoleCommand("css_removegun")]
    [CommandHelper(minArgs: 1, usage: "<gun> [T|CT]", whoCanExecute: CommandUsage.CLIENT_ONLY)]
    public void OnRemoveWeaponCommand(CCSPlayerController? player, CommandInfo commandInfo)
    {
        if (!Helpers.PlayerIsValid(player))
        {
            return;
        }

        var playerId = Helpers.GetSteamId(player);
        var currentTeam = player!.Team;

        using var langScope = Translator.PlayerScope(player);
        var result = OnWeaponCommandHelper.Handle(
            Helpers.CommandInfoToArgList(commandInfo),
            playerId,
            RoundTypeManager.Instance.GetCurrentRoundType(),
            currentTeam,
            true,
            out _
        );
        commandInfo.ReplyToCommand($"{MessagePrefix}{result}");
    }

    [ConsoleCommand("css_setnextround", "Sets the next round type.")]
    [CommandHelper(minArgs: 1, usage: "<P/H/F>", whoCanExecute: CommandUsage.CLIENT_ONLY)]
    [RequiresPermissions("@css/root")]
    public void OnSetNextRoundCommand(CCSPlayerController? player, CommandInfo commandInfo)
    {
        var roundTypeInput = commandInfo.GetArg(1).ToLower();
        var roundType = RoundTypeHelpers.ParseRoundType(roundTypeInput);
        if (roundType is null)
        {
            var message = Translator.Instance.ForPlayer(player, "announcement.next_roundtype_set_invalid", roundTypeInput);
            commandInfo.ReplyToCommand($"{MessagePrefix}{message}");
        }
        else
        {
            RoundTypeManager.Instance.SetNextRoundTypeOverride(roundType);
            using var langScope = Translator.PlayerScope(player);
            var roundTypeName = RoundTypeHelpers.TranslateRoundTypeName(roundType.Value);
            var message = Translator.Instance["announcement.next_roundtype_set", roundTypeName];
            commandInfo.ReplyToCommand($"{MessagePrefix}{message}");
        }
    }

    [ConsoleCommand("css_reload_allocator_config", "Reloads the cs2-retakes-allocator config.")]
    [RequiresPermissions("@css/root")]
    public void OnReloadAllocatorConfigCommand(CCSPlayerController? player, CommandInfo commandInfo)
    {
        commandInfo.ReplyToCommand($"{MessagePrefix}Reloading config for version {ModuleVersion}");
        Configs.Load(ModuleDirectory);
        RoundTypeManager.Instance.Initialize();
        _advancedGunMenu.InvalidateWeaponCache();
        commandInfo.ReplyToCommand($"{MessagePrefix}Config: {Configs.ConfigFilePath}");
    }

    [ConsoleCommand("css_allocator_weapons", "Opens the admin weapon menu (in game) or lists the weapon pool (console).")]
    [ConsoleCommand("css_gpool", "Alias of css_allocator_weapons.")]
    [ConsoleCommand("css_weaponpool", "Alias of css_allocator_weapons.")]
    [CommandHelper(whoCanExecute: CommandUsage.CLIENT_AND_SERVER)]
    [RequiresPermissions("@css/root")]
    public void OnAllocatorWeaponsCommand(CCSPlayerController? player, CommandInfo commandInfo)
    {
        // Replies go to the admin who ran it: their language (server language from the console).
        using var langScope = Translator.PlayerScope(player);
        if (player is not null && Helpers.PlayerIsValid(player))
        {
            _adminWeaponsMenu.OpenMain(player);
            commandInfo.ReplyToCommand($"{MessagePrefix}{Translator.Instance["admin_help.hint"]}");
            return;
        }

        foreach (var line in WeaponPoolAdmin.DescribePool())
        {
            commandInfo.ReplyToCommand($"{MessagePrefix}{line}");
        }

        commandInfo.ReplyToCommand(
            $"{MessagePrefix}Change with: css_gpon <weapon...> / css_gpoff <weapon...> / css_gpreset <name>");
        commandInfo.ReplyToCommand($"{MessagePrefix}{WeaponPoolAdmin.DescribeRoundMix()}");
        commandInfo.ReplyToCommand($"{MessagePrefix}Config: {Configs.ConfigFilePath}");
    }

    [ConsoleCommand("css_allocator_weapon", "Turns a weapon on or off for the whole server and saves it.")]
    [ConsoleCommand("css_gpt", "Alias of css_allocator_weapon.")]
    [CommandHelper(minArgs: 1, usage: "<weapon> [on|off]", whoCanExecute: CommandUsage.CLIENT_AND_SERVER)]
    [RequiresPermissions("@css/root")]
    public void OnAllocatorWeaponCommand(CCSPlayerController? player, CommandInfo commandInfo)
    {
        // Replies go to the admin who ran it: their language (server language from the console).
        using var langScope = Translator.PlayerScope(player);
        var weapon = WeaponCatalog.ParseWeapon(commandInfo.GetArg(1));
        if (weapon is null)
        {
            commandInfo.ReplyToCommand(
                $"{MessagePrefix}{Translator.Instance["admin_weapons.unknown_weapon", commandInfo.GetArg(1)]}");
            return;
        }

        bool? enable = null;
        if (commandInfo.ArgCount > 2)
        {
            switch (commandInfo.GetArg(2).ToLowerInvariant())
            {
                case "on" or "1" or "true" or "enable":
                    enable = true;
                    break;
                case "off" or "0" or "false" or "disable":
                    enable = false;
                    break;
                default:
                    commandInfo.ReplyToCommand($"{MessagePrefix}Usage: css_allocator_weapon <weapon> [on|off]");
                    return;
            }
        }

        _weaponPoolAdmin.SetWeapon(weapon.Value, enable, commandInfo.ReplyToCommand);
    }

    [ConsoleCommand("css_gpon", "Turns one or more weapons on for the whole server: css_gpon ak47 m4a4 awp")]
    [CommandHelper(minArgs: 1, usage: "<weapon> [weapon...]", whoCanExecute: CommandUsage.CLIENT_AND_SERVER)]
    [RequiresPermissions("@css/root")]
    public void OnWeaponPoolOnCommand(CCSPlayerController? player, CommandInfo commandInfo)
    {
        // Replies go to the admin who ran it: their language (server language from the console).
        using var langScope = Translator.PlayerScope(player);
        SetWeaponsFromArgs(commandInfo, true);
    }

    [ConsoleCommand("css_gpoff", "Turns one or more weapons off for the whole server: css_gpoff ump ssg08 scar20")]
    [CommandHelper(minArgs: 1, usage: "<weapon> [weapon...]", whoCanExecute: CommandUsage.CLIENT_AND_SERVER)]
    [RequiresPermissions("@css/root")]
    public void OnWeaponPoolOffCommand(CCSPlayerController? player, CommandInfo commandInfo)
    {
        // Replies go to the admin who ran it: their language (server language from the console).
        using var langScope = Translator.PlayerScope(player);
        SetWeaponsFromArgs(commandInfo, false);
    }

    private void SetWeaponsFromArgs(CommandInfo commandInfo, bool enable)
    {
        var weapons = new List<CsItem>();
        for (var i = 1; i < commandInfo.ArgCount; i++)
        {
            var arg = commandInfo.GetArg(i);
            var weapon = WeaponCatalog.ParseWeapon(arg);
            if (weapon is null)
            {
                // Nothing is saved when one name is wrong, so a typo never half-applies a list.
                commandInfo.ReplyToCommand(
                    $"{MessagePrefix}{Translator.Instance["admin_weapons.unknown_weapon", arg]}");
                return;
            }

            weapons.Add(weapon.Value);
        }

        _weaponPoolAdmin.SetWeapons(weapons, enable, commandInfo.ReplyToCommand);
    }

    [ConsoleCommand("css_allocator_help", "Lists the admin commands for weapons, round types and setups.")]
    [ConsoleCommand("css_gphelp", "Alias of css_allocator_help.")]
    [CommandHelper(whoCanExecute: CommandUsage.CLIENT_AND_SERVER)]
    [RequiresPermissions("@css/root")]
    public void OnAllocatorHelpCommand(CCSPlayerController? player, CommandInfo commandInfo)
    {
        // Replies go to the admin who ran it: their language (server language from the console).
        using var langScope = Translator.PlayerScope(player);
        foreach (var line in WeaponPoolAdmin.HelpLines())
        {
            Helpers.WriteNewlineDelimited(line, commandInfo.ReplyToCommand);
        }
    }

    [ConsoleCommand("css_allocator_setup", "Applies a ready-made setup (weapons + round types) and saves it.")]
    [ConsoleCommand("css_gpsetup", "Alias of css_allocator_setup.")]
    [CommandHelper(usage: "[pistolonly|standard|fullbuy|nosnipers|default]", whoCanExecute: CommandUsage.CLIENT_AND_SERVER)]
    [RequiresPermissions("@css/root")]
    public void OnAllocatorSetupCommand(CCSPlayerController? player, CommandInfo commandInfo)
    {
        // Replies go to the admin who ran it: their language (server language from the console).
        using var langScope = Translator.PlayerScope(player);
        var setup = commandInfo.ArgCount >= 2 ? SetupCatalog.Find(commandInfo.GetArg(1)) : null;
        if (setup is null)
        {
            foreach (var s in SetupCatalog.Setups)
            {
                commandInfo.ReplyToCommand(
                    $"{MessagePrefix}{s.Key}: {Translator.Instance[$"admin_setup.name.{s.Key}"]}");
            }

            commandInfo.ReplyToCommand($"{MessagePrefix}{Translator.Instance["admin_setup.usage"]}");
            return;
        }

        _weaponPoolAdmin.ApplySetup(setup, commandInfo.ReplyToCommand);
    }

    [ConsoleCommand("css_allocator_rounds", "Sets the round type mix (e.g. pistol only) and saves it.")]
    [ConsoleCommand("css_gprounds", "Alias of css_allocator_rounds.")]
    [CommandHelper(usage: "[pistol|halfbuy|fullbuy|mixed] or <pistol%> <halfbuy%> <fullbuy%>",
        whoCanExecute: CommandUsage.CLIENT_AND_SERVER)]
    [RequiresPermissions("@css/root")]
    public void OnAllocatorRoundsCommand(CCSPlayerController? player, CommandInfo commandInfo)
    {
        // Replies go to the admin who ran it: their language (server language from the console).
        using var langScope = Translator.PlayerScope(player);
        if (commandInfo.ArgCount < 2)
        {
            commandInfo.ReplyToCommand($"{MessagePrefix}{WeaponPoolAdmin.DescribeRoundMix()}");
            commandInfo.ReplyToCommand($"{MessagePrefix}{Translator.Instance["admin_rounds.usage"]}");
            return;
        }

        Dictionary<RoundType, int>? percentages = null;
        if (commandInfo.ArgCount == 2)
        {
            percentages = RoundMixCatalog.Find(commandInfo.GetArg(1))?.ToPercentages();
        }
        else if (commandInfo.ArgCount == 4 &&
                 int.TryParse(commandInfo.GetArg(1).TrimEnd('%'), out var pistol) &&
                 int.TryParse(commandInfo.GetArg(2).TrimEnd('%'), out var halfBuy) &&
                 int.TryParse(commandInfo.GetArg(3).TrimEnd('%'), out var fullBuy) &&
                 pistol >= 0 && halfBuy >= 0 && fullBuy >= 0 && pistol + halfBuy + fullBuy == 100)
        {
            percentages = new()
            {
                {RoundType.Pistol, pistol},
                {RoundType.HalfBuy, halfBuy},
                {RoundType.FullBuy, fullBuy},
            };
        }

        if (percentages is null)
        {
            commandInfo.ReplyToCommand($"{MessagePrefix}{Translator.Instance["admin_rounds.usage"]}");
            return;
        }

        _weaponPoolAdmin.SetRoundMix(percentages, commandInfo.ReplyToCommand);
    }

    [ConsoleCommand("css_allocator_preset", "Replaces the weapon pool with a preset and saves it.")]
    [ConsoleCommand("css_gpreset", "Alias of css_allocator_preset.")]
    [CommandHelper(usage: "[pistols|standard|nosnipers|noauto|all]", whoCanExecute: CommandUsage.CLIENT_AND_SERVER)]
    [RequiresPermissions("@css/root")]
    public void OnAllocatorPresetCommand(CCSPlayerController? player, CommandInfo commandInfo)
    {
        // Replies go to the admin who ran it: their language (server language from the console).
        using var langScope = Translator.PlayerScope(player);
        if (commandInfo.ArgCount < 2)
        {
            foreach (var p in WeaponCatalog.Presets)
            {
                commandInfo.ReplyToCommand($"{MessagePrefix}{p.Key}: {p.Description}");
            }

            return;
        }

        var preset = WeaponCatalog.FindPreset(commandInfo.GetArg(1));
        if (preset is null)
        {
            commandInfo.ReplyToCommand($"{MessagePrefix}{Translator.Instance["admin_weapons.unknown_preset",
                commandInfo.GetArg(1), string.Join(", ", WeaponCatalog.Presets.Select(p => p.Key))]}");
            return;
        }

        _weaponPoolAdmin.ApplyPreset(preset, commandInfo.ReplyToCommand);
    }

    [ConsoleCommand("css_print_config", "Print the entire config or a specific config.")]
    [CommandHelper(usage: "<config>", whoCanExecute: CommandUsage.CLIENT_AND_SERVER)]
    [RequiresPermissions("@css/root")]
    public void OnPrintConfigCommand(CCSPlayerController? player, CommandInfo commandInfo)
    {
        var configName = commandInfo.ArgCount > 1 ? commandInfo.GetArg(1) : null;
        var response = Configs.StringifyConfig(configName);
        if (response is null)
        {
            commandInfo.ReplyToCommand($"{MessagePrefix}Invalid config name.");
            return;
        }

        commandInfo.ReplyToCommand($"{MessagePrefix}{response}");
        Log.Info(response);
    }

    #endregion

    #region Events

    public HookResult OnWeaponCanAcquire(DynamicHook hook)
    {
        Log.Debug("OnWeaponCanAcquire");
        
        var acquireMethod = hook.GetParam<AcquireMethod>(2);
        if (acquireMethod == AcquireMethod.PickUp)
        {
            return HookResult.Continue;
        }

        if (Helpers.IsWarmup())
        {
            return HookResult.Continue;
        }

        // Log.Trace($"OnWeaponCanAcquire enter {IsAllocatingForRound}");
        if (IsAllocatingForRound)
        {
            Log.Debug("Skipping OnWeaponCanAcquire because we're allocating for round");
            return HookResult.Continue;
        }

        HookResult RetStop()
        {
            // Log.Debug($"Exiting OnWeaponCanAcquire {acquireMethod}");
            hook.SetReturn(
                acquireMethod != AcquireMethod.PickUp
                    ? AcquireResult.AlreadyOwned
                    : AcquireResult.InvalidItem
            );

            return HookResult.Stop;
        }

        if (CustomFunctions is null)
        {
            return RetStop();
        }

        var weaponData = CustomFunctions.GetCSWeaponDataFromKeyFunc?.Invoke(-1,
            hook.GetParam<CEconItemView>(1).ItemDefinitionIndex.ToString());

        var player = hook.GetParam<CCSPlayer_ItemServices>(0).Pawn.Value.Controller.Value?.As<CCSPlayerController>();
        if (player is null || !player.IsValid || !player.PawnIsAlive)
        {
            Log.Debug($"Invalid player controller {player} {player?.IsValid} {player?.PawnIsAlive}");
            return HookResult.Continue;
        }

        if (weaponData == null)
        {
            Log.Warn($"Invalid weapon data {hook.GetParam<CEconItemView>(1).ItemDefinitionIndex}");
            return HookResult.Continue;
        }

        var team = player.Team;
        var item = Utils.ToEnum<CsItem>(weaponData.Name);

        if (item is CsItem.KnifeT or CsItem.KnifeCT)
        {
            return HookResult.Continue;
        }

        if (item is CsItem.Taser)
        {
            return Configs.GetConfigData().ZeusPreference == ZeusPreference.Always ? HookResult.Continue : RetStop();
        }

        if (!WeaponHelpers.IsUsableWeapon(item))
        {
            return RetStop();
        }

        var isPreferred = WeaponHelpers.IsPreferred(team, item);
        var purchasedAllocationType = RoundTypeManager.Instance.GetCurrentRoundType() is not null
            ? WeaponHelpers.GetWeaponAllocationTypeForWeaponAndRound(
                RoundTypeManager.Instance.GetCurrentRoundType(), team, item
            )
            : null;
        var isValidAllocation = WeaponHelpers.IsAllocationTypeValidForRound(purchasedAllocationType,
            RoundTypeManager.Instance.GetCurrentRoundType());

        // Log.Debug($"item {item} team {team} player {playerId}");
        // Log.Debug($"weapon alloc {purchasedAllocationType} valid? {isValidAllocation}");
        // Log.Debug($"Preferred? {isPreferred}");

        if (
            Helpers.IsWeaponAllocationAllowed() &&
            !isPreferred &&
            isValidAllocation &&
            purchasedAllocationType is not null
        )
        {
            return HookResult.Continue;
        }

        return RetStop();
    }

    [GameEventHandler]
    public HookResult OnPostItemPurchase(EventItemPurchase @event, GameEventInfo info)
    {
        var player = @event.Userid;
        if (Helpers.IsWarmup() || !Helpers.PlayerIsValid(player) || player?.PlayerPawn?.IsValid != true)
        {
            return HookResult.Continue;
        }

        var item = Utils.ToEnum<CsItem>(@event.Weapon);
        var team = player.Team;
        var playerId = Helpers.GetSteamId(player);
        var isPreferred = WeaponHelpers.IsPreferred(team, item);

        var purchasedAllocationType = RoundTypeManager.Instance.GetCurrentRoundType() is not null
            ? WeaponHelpers.GetWeaponAllocationTypeForWeaponAndRound(
                RoundTypeManager.Instance.GetCurrentRoundType(), team, item
            )
            : null;

        var isValidAllocation = WeaponHelpers.IsAllocationTypeValidForRound(purchasedAllocationType,
            RoundTypeManager.Instance.GetCurrentRoundType()) && WeaponHelpers.IsUsableWeapon(item);

        Log.Debug($"item {item} team {team} player {playerId}");
        Log.Debug($"weapon alloc {purchasedAllocationType} valid? {isValidAllocation}");
        Log.Debug($"Preferred? {isPreferred}");

        if (
            Helpers.IsWeaponAllocationAllowed() &&
            // Preferred weapons are treated like un-buy-able weapons, but at the end we'll set the user preference
            !isPreferred &&
            isValidAllocation &&
            // redundant, just for null checker
            purchasedAllocationType is not null
        )
        {
            Queries.SetWeaponPreferenceForUser(
                playerId,
                team,
                purchasedAllocationType.Value,
                item
            );
            var slotType = WeaponHelpers.GetSlotTypeForItem(item);
            if (slotType is not null)
            {
                SetPlayerRoundAllocation(player, slotType.Value, item);
            }
            else
            {
                Log.Debug($"WARN: No slot for {item}");
            }
        }
        else
        {
            var removedAnyWeapons = Helpers.RemoveWeapons(player,
                i =>
                {
                    if (!WeaponHelpers.IsWeapon(i))
                    {
                        return i == item;
                    }

                    if (RoundTypeManager.Instance.GetCurrentRoundType() is null)
                    {
                        return true;
                    }

                    var at = WeaponHelpers.GetWeaponAllocationTypeForWeaponAndRound(
                        RoundTypeManager.Instance.GetCurrentRoundType(), team, i);
                    Log.Trace($"at: {at}");
                    return at is null || at == purchasedAllocationType;
                });
            Log.Debug($"Removed {item}? {removedAnyWeapons}");

            var replacementSlot = RoundTypeManager.Instance.GetCurrentRoundType() == RoundType.Pistol
                ? ItemSlotType.Secondary
                : ItemSlotType.Primary;

            var replacedWeapon = false;
            var slotToSelect = WeaponHelpers.GetSlotNameForSlotType(replacementSlot);
            if (removedAnyWeapons && RoundTypeManager.Instance.GetCurrentRoundType() is not null &&
                WeaponHelpers.IsWeapon(item))
            {
                var replacementAllocationType =
                    WeaponHelpers.GetReplacementWeaponAllocationTypeForWeapon(RoundTypeManager.Instance
                        .GetCurrentRoundType());
                Log.Debug($"Replacement allocation type {replacementAllocationType}");
                if (replacementAllocationType is not null)
                {
                    var replacementItem = GetPlayerRoundAllocation(player, replacementSlot);
                    Log.Debug($"Replacement item {replacementItem} for slot {replacementSlot}");
                    if (replacementItem is not null)
                    {
                        replacedWeapon = true;
                        AllocateItemsForPlayer(player, new List<CsItem>
                        {
                            replacementItem.Value
                        }, slotToSelect);
                    }
                }
            }

            if (!replacedWeapon)
            {
                AddTimer(0.1f, () =>
                {
                    if (Helpers.PlayerIsValid(player) && player.UserId is not null)
                    {
                        NativeAPI.IssueClientCommand((int) player.UserId, slotToSelect);
                    }
                });
            }
        }

        var playerPos = player.PlayerPawn.Value?.AbsOrigin;

        var pEntity = new CEntityIdentity(EntitySystem.FirstActiveEntity);
        for (; pEntity is not null && pEntity.Handle != IntPtr.Zero; pEntity = pEntity.Next)
        {
            var p = Utilities.GetEntityFromIndex<CBasePlayerWeapon>((int) pEntity.EntityInstance.Index);
            if (
                p is null ||
                !p.IsValid ||
                !p.DesignerName.StartsWith("weapon") ||
                p.DesignerName.Equals("weapon_c4") ||
                playerPos is null ||
                p.AbsOrigin is null
            )
            {
                continue;
            }

            var distance = Helpers.GetVectorDistance(playerPos, p.AbsOrigin);
            if (distance < 30)
            {
                AddTimer(.5f, () =>
                {
                    if (p.IsValid && !p.OwnerEntity.IsValid)
                    {
                        Log.Trace($"Removing {p.DesignerName}");
                        p.Remove();
                    }
                });
            }
        }

        if (isPreferred)
        {
            var itemName = Enum.GetName(item);
            if (itemName is not null)
            {
                using var langScope = Translator.PlayerScope(player);
                var message = OnWeaponCommandHelper.Handle(
                    new List<string> {itemName},
                    Helpers.GetSteamId(player),
                    RoundTypeManager.Instance.GetCurrentRoundType(),
                    team,
                    false,
                    out _
                );
                Helpers.WriteNewlineDelimited(message, player.PrintToChat);
            }
        }

        return HookResult.Continue;
    }

    private void HandleAllocateEvent()
    {
        IsAllocatingForRound = true;
        Log.Debug($"Handling allocate event");
        Server.ExecuteCommand("mp_max_armor 0");
        Server.ExecuteCommand($"mp_buy_anywhere {(Configs.GetConfigData().EnableBuyMenu ? 1 : 0)}");

        var menu = _allocatorMenuManager.GetMenu<VoteMenu>(MenuType.NextRoundVote);
        menu.GatherAndHandleVotes();

        var allPlayers = Utilities.GetPlayers()
            .Where(player => Helpers.PlayerIsValid(player) && player.Connected == PlayerConnectedState.Connected)
            .ToList();

        OnRoundPostStartHelper.Handle(
            allPlayers,
            Helpers.GetSteamId,
            Helpers.GetTeam,
            GiveDefuseKit,
            AllocateItemsForPlayer,
            Helpers.IsVip,
            out var currentRoundType
        );
        RoundTypeManager.Instance.SetCurrentRoundType(currentRoundType);
        RoundTypeManager.Instance.SetNextRoundTypeOverride(null);

        switch(currentRoundType)
        {
            case RoundType.Pistol:
            {
                Server.ExecuteCommand("execifexists cs2-retakes/Pistol.cfg");
                break;
            }
            case RoundType.HalfBuy:
            {
                Server.ExecuteCommand("execifexists cs2-retakes/SmallBuy.cfg");
                break;
            }
            case RoundType.FullBuy:
            {
                Server.ExecuteCommand("execifexists cs2-retakes/FullBuy.cfg");
                break;
            }
        }

        if (Configs.GetConfigData().EnableRoundTypeAnnouncement)
        {
            var roundType = RoundTypeManager.Instance.GetCurrentRoundType()!.Value;
            Translator.ForEachHuman(player =>
            {
                var roundTypeName = RoundTypeHelpers.TranslateRoundTypeName(roundType);
                player.PrintToChat($"{MessagePrefix}{Translator.Instance["announcement.roundtype", roundTypeName]}");
            });
            if (Configs.GetConfigData().EnableRoundTypeAnnouncementCenter)
            {
                foreach (var player in allPlayers)
                {
                    using var langScope = Translator.PlayerScope(player);
                    var roundTypeName = RoundTypeHelpers.TranslateRoundTypeName(roundType);
                    player.PrintToCenter(
                        $"{MessagePrefix}{Translator.Instance["center.announcement.roundtype", roundTypeName]}");
                }
            }
        }

        AddTimer(.5f, () =>
        {
            Log.Debug("Turning off round allocation");
            IsAllocatingForRound = false;
        });
    }

    // The bombsite center message was rebuilt and sent to every alive player on every tick while it was
    // shown. It stays up 5s per send and its counts change slowly, so send it at most once a second.
    private float _bombsiteAnnounceLastSend = float.MinValue;

    private bool ShouldSendBombsiteAnnouncement()
    {
        var now = Server.CurrentTime;
        if (now >= _bombsiteAnnounceLastSend && now - _bombsiteAnnounceLastSend < 1.0f)
            return false;

        _bombsiteAnnounceLastSend = now;
        return true;
    }

    public void OnTick()
    {
        if (!string.IsNullOrEmpty(Configs.GetConfigData().InGameGunMenuCenterCommands))
        {
            _advancedGunMenu.OnTick();
        }

        if (_announceBombsite && ShouldSendBombsiteAnnouncement())
        {
            // One player list per send instead of an entity scan plus two GetPlayers calls every tick.
            var playerEntities = Utilities.GetPlayers();
            var countct = playerEntities
                .Count(p => p.TeamNum == (int) CsTeam.CounterTerrorist && p.PawnIsAlive && !p.IsHLTV);
            var countt = playerEntities
                .Count(p => p.TeamNum == (int) CsTeam.Terrorist && p.PawnIsAlive && !p.IsHLTV);
            foreach (var player in playerEntities)
            {
                if (!player.IsValid || !player.PawnIsAlive || player.IsBot || player.IsHLTV) continue;

                using var langScope = Translator.PlayerScope(player);
                string image = _bombsite == "A" ? Translator.Instance["BombSite.A"] :
                    _bombsite == "B" ? Translator.Instance["BombSite.B"] : "";

                if (player.TeamNum == (byte) CsTeam.Terrorist &&
                    !Configs.GetConfigData().BombSiteAnnouncementCenterToCTOnly)
                {
                    StringBuilder builder = new StringBuilder();
                    builder.AppendFormat(Localizer["T.Message"], _bombsite, image, countt, countct);
                    var centerhtml = builder.ToString();
                    player.PrintToCenterHtml(centerhtml);
                }
                else if (player.TeamNum == (byte) CsTeam.CounterTerrorist)
                {
                    StringBuilder builder = new StringBuilder();
                    builder.AppendFormat(Localizer["CT.Message"], _bombsite, image, countt, countct);
                    var centerhtml = builder.ToString();
                    player.PrintToCenterHtml(centerhtml);
                }
            }
        }
    }

    [GameEventHandler(HookMode.Pre)]
    public HookResult OnEventBombPlanted(EventBombPlanted @event, GameEventInfo info)
    {
        // ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract
        if (@event == null) return HookResult.Continue;

        if (Configs.GetConfigData().DisableDefaultBombPlantedCenterMessage)
        {
            info.DontBroadcast = true;
        }

        if (Configs.GetConfigData().ForceCloseBombSiteAnnouncementCenterOnPlant)
        {
            _bombsite = "";
            _announceBombsite = false;
        }

        return HookResult.Continue;
    }

    [GameEventHandler]
    public HookResult OnEventRoundStart(EventRoundStart @event, GameEventInfo info)
    {
        // ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract
        if (@event == null) return HookResult.Continue;
        _bombsiteAnnounceOneTime = false;
        HintAdminCommands();
        return HookResult.Continue;
    }

    /// <summary>
    /// Tells each root admin once per map, in chat, that weapons and round types are changed with
    /// !gpool and that !gphelp lists the commands. Without it an admin only finds them in the docs.
    /// </summary>
    private void HintAdminCommands()
    {
        if (!Configs.GetConfigData().EnableAdminCommandHint)
        {
            return;
        }

        Translator.ForEachHuman(player =>
        {
            if (!AdminManager.PlayerHasPermissions(player, "@css/root") ||
                !_adminsHintedThisMap.Add(player.SteamID))
            {
                return;
            }

            Helpers.WriteNewlineDelimited(Translator.Instance["admin_help.round_hint"], player.PrintToChat);
        });
    }

    [GameEventHandler]
    public HookResult OnEventRoundEnd(EventRoundEnd @event, GameEventInfo info)
    {
        // ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract
        if (@event == null) return HookResult.Continue;
        _bombsite = "";
        _announceBombsite = false;
        return HookResult.Continue;
    }

    [GameEventHandler]
    public HookResult OnEventEnterBombzone(EventEnterBombzone @event, GameEventInfo info)
    {
        // ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract
        if (@event == null || Helpers.IsWarmup() || _bombsiteAnnounceOneTime) return HookResult.Continue;

        var player = @event.Userid;
        if (player == null || !player.IsValid || player.TeamNum != (byte) CsTeam.Terrorist) return HookResult.Continue;

        var playerPawn = player.PlayerPawn;
        // ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract
        if (playerPawn == null || !playerPawn.IsValid) return HookResult.Continue;

        var playerPosition = playerPawn.Value!.AbsOrigin;

        foreach (var entity in Utilities.FindAllEntitiesByDesignerName<CBombTarget>("info_bomb_target"))
        {
            var entityPosition = entity.AbsOrigin;
            if (entityPosition != null)
            {
                var distanceVector = playerPosition! - entityPosition;
                var distance = distanceVector.Length();
                float thresholdDistance = 400.0f;

                if (distance <= thresholdDistance)
                {
                    if (entity.DesignerName == "info_bomb_target_hint_A")
                    {
                        _bombsite = "A";
                        if (Configs.GetConfigData().EnableBombSiteAnnouncementCenter)
                        {
                            Server.NextFrame(() =>
                            {
                                AddTimer(Configs.GetConfigData().BombSiteAnnouncementCenterDelay, () =>
                                {
                                    _bombsiteAnnounceOneTime = true;
                                    _announceBombsite = true;
                                    _bombsiteAnnounceLastSend = float.MinValue; // show it right away
                                    AddTimer(Configs.GetConfigData().BombSiteAnnouncementCenterShowTimer, () =>
                                    {
                                        _bombsite = "";
                                        _announceBombsite = false;
                                    }, TimerFlags.STOP_ON_MAPCHANGE);
                                }, TimerFlags.STOP_ON_MAPCHANGE);
                            });
                        }

                        if (Configs.GetConfigData().EnableBombSiteAnnouncementChat)
                        {
                            Translator.ForEachHuman(p =>
                            {
                                for (var line = 1; line <= 6; line++)
                                {
                                    p.PrintToChat(Localizer[$"chatAsite.line{line}"]);
                                }
                            });
                        }

                        break;
                    }
                    else if (entity.DesignerName == "info_bomb_target_hint_B")
                    {
                        _bombsite = "B";
                        if (Configs.GetConfigData().EnableBombSiteAnnouncementCenter)
                        {
                            Server.NextFrame(() =>
                            {
                                AddTimer(Configs.GetConfigData().BombSiteAnnouncementCenterDelay, () =>
                                {
                                    _bombsiteAnnounceOneTime = true;
                                    _announceBombsite = true;
                                    _bombsiteAnnounceLastSend = float.MinValue; // show it right away
                                    AddTimer(Configs.GetConfigData().BombSiteAnnouncementCenterShowTimer, () =>
                                    {
                                        _bombsite = "";
                                        _announceBombsite = false;
                                    }, TimerFlags.STOP_ON_MAPCHANGE);
                                }, TimerFlags.STOP_ON_MAPCHANGE);
                            });
                        }

                        if (Configs.GetConfigData().EnableBombSiteAnnouncementChat)
                        {
                            Translator.ForEachHuman(p =>
                            {
                                for (var line = 1; line <= 6; line++)
                                {
                                    p.PrintToChat(Localizer[$"chatBsite.line{line}"]);
                                }
                            });
                        }

                        break;
                    }
                }
            }
        }

        return HookResult.Continue;
    }


    [GameEventHandler]
    public HookResult OnEventPlayerDisconnect(EventPlayerDisconnect @event, GameEventInfo info)
    {
        if (!string.IsNullOrEmpty(Configs.GetConfigData().InGameGunMenuCenterCommands))
        {
            _advancedGunMenu.OnEventPlayerDisconnect(@event, info);
        }

        return HookResult.Continue;
    }

    // ReSharper disable once RedundantArgumentDefaultValue
    [GameEventHandler(HookMode.Post)]
    public HookResult OnEventPlayerChat(EventPlayerChat @event, GameEventInfo info)
    {
        // ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract
        if (@event == null) return HookResult.Continue;

        if (!string.IsNullOrEmpty(Configs.GetConfigData().InGameGunMenuCenterCommands))
        {
            _advancedGunMenu.OnEventPlayerChat(@event, info);
        }

        var eventplayer = @event.Userid;
        var eventmessage = @event.Text;
        var player = Utilities.GetPlayerFromUserid(eventplayer);

        // ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract
        if (player == null || !player.IsValid) return HookResult.Continue;

        if (string.IsNullOrWhiteSpace(eventmessage)) return HookResult.Continue;
        string trimmedMessageStart = eventmessage.TrimStart();
        string message = trimmedMessageStart.TrimEnd();

        if (!string.IsNullOrEmpty(Configs.GetConfigData().InGameGunMenuChatCommands))
        {
            string[] chatMenuCommands = Configs.GetConfigData().InGameGunMenuChatCommands.Split(',');

            if (chatMenuCommands.Any(cmd => cmd.Equals(message, StringComparison.OrdinalIgnoreCase)))
            {
                _allocatorMenuManager.OpenMenuForPlayer(player, MenuType.Guns);
            }
        }


        return HookResult.Continue;
    }

    [GameEventHandler]
    public HookResult OnEventRoundAnnounceWarmup(EventRoundAnnounceWarmup @event, GameEventInfo info)
    {
        // ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract
        if (!Configs.GetConfigData().ResetStateOnGameRestart || @event == null) return HookResult.Continue;
        ResetState();
        return HookResult.Continue;
    }

    #endregion

    #region Helpers

    private void SetPlayerRoundAllocation(CCSPlayerController player, ItemSlotType slotType, CsItem item)
    {
        if (!_allocatedPlayerItems.TryGetValue(player, out _))
        {
            _allocatedPlayerItems[player] = new();
        }

        _allocatedPlayerItems[player][slotType] = item;
        Log.Trace($"Round allocation for player {player.Slot} {slotType} {item}");
    }

    private CsItem? GetPlayerRoundAllocation(CCSPlayerController player, ItemSlotType? slotType)
    {
        if (slotType is null || !_allocatedPlayerItems.TryGetValue(player, out var playerItems))
        {
            return null;
        }

        if (playerItems.TryGetValue(slotType.Value, out var localReplacementItem))
        {
            return localReplacementItem;
        }

        return null;
    }

    private void AllocateItemsForPlayer(CCSPlayerController player, ICollection<CsItem> items, string? slotToSelect)
    {
        Log.Trace($"Allocating items: {string.Join(",", items)}; selecting slot {slotToSelect}");

        AddTimer(0.1f, () =>
        {
            if (!Helpers.PlayerIsValid(player))
            {
                Log.Trace("Player is not valid when allocating item");
                return;
            }

            foreach (var item in items)
            {
                string? itemString = EnumUtils.GetEnumMemberAttributeValue(item);
                if (string.IsNullOrWhiteSpace(itemString))
                {
                    continue;
                }

                if (Configs.GetConfigData().CapabilityWeaponPaints && CustomFunctions != null && CustomFunctions.PlayerGiveNamedItemEnabled())
                {
                    CustomFunctions?.PlayerGiveNamedItem(player, itemString);
                }
                else
                {
                    player.GiveNamedItem(itemString);
                }
                
                var slotType = WeaponHelpers.GetSlotTypeForItem(item);
                if (slotType is not null)
                {
                    SetPlayerRoundAllocation(player, slotType.Value, item);
                }
            }

            if (slotToSelect is not null)
            {
                AddTimer(0.1f, () =>
                {
                    if (Helpers.PlayerIsValid(player) && player.UserId is not null)
                    {
                        NativeAPI.IssueClientCommand((int) player.UserId, slotToSelect);
                    }
                });
            }
        });
    }

    private void GiveDefuseKit(CCSPlayerController player)
    {
        AddTimer(0.1f, () =>
        {
            if (!Helpers.PlayerIsValid(player) || !player.PlayerPawn.IsValid || player.PlayerPawn.Value is null ||
                !player.PlayerPawn.Value.IsValid || player.PlayerPawn.Value?.ItemServices?.Handle is null)
            {
                Log.Trace($"Player is not valid when giving defuse kit");
                return;
            }

            var itemServices = new CCSPlayer_ItemServices(player.PlayerPawn.Value.ItemServices.Handle);
            itemServices.HasDefuser = true;
        });
    }

    #endregion
}
