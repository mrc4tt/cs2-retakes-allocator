using CounterStrikeSharp.API.Core;
using RetakesAllocatorCore;
using RetakesAllocatorCore.Config;

namespace RetakesAllocator.Menus;

/// <summary>
/// Menu for admins to pick a ready setup, the round types and the weapons of the whole server
/// (UsableWeapons). Every change is saved right away, so no file access is needed. Pages: main ->
/// setups / round types / weapons in a category (toggle one, or all at once) / presets.
/// Shown with CS2MenuManager when the server has it, otherwise as a chat menu.
/// Keep titles and labels short (about 25 characters): the on-screen menus wrap longer lines, and a
/// page with wrapped lines no longer fits on the screen.
/// </summary>
public class AdminWeaponsMenu
{
    private readonly WeaponPoolAdmin _admin;
    private readonly ChatAdminMenuBackend _chatBackend = new();
    private Cs2MenuManagerAdminMenuBackend? _menuManagerBackend;

    public AdminWeaponsMenu(WeaponPoolAdmin admin, BasePlugin plugin)
    {
        _admin = admin;
        _menuManagerBackend = new Cs2MenuManagerAdminMenuBackend(plugin);
    }

    /// <summary>Closes the CS2MenuManager menus of this plugin. Call when the plugin unloads.</summary>
    public void CloseAll()
    {
        try
        {
            _menuManagerBackend?.CloseAll();
        }
        catch (Exception ex)
        {
            Log.Debug($"Closing admin menus failed: {ex.Message}");
        }
    }

    public void OpenMain(CCSPlayerController player)
    {
        using var langScope = Translator.PlayerScope(player);
        var config = Configs.GetConfigData();
        var pool = WeaponPoolAdmin.CurrentPool();
        var total = WeaponCatalog.AllCatalogWeapons.Count;
        var enabled = WeaponCatalog.AllCatalogWeapons.Count(pool.Contains);
        var current = SetupCatalog.Match(config);
        var setupName = current is null
            ? Translator.Instance["admin_setup.custom"]
            : Translator.Instance[$"admin_setup.short.{current.Key}"];
        var mix = config.RoundTypePercentages;
        int Get(RoundType t) => mix.TryGetValue(t, out var v) ? v : 0;

        var items = new List<AdminMenuItem>
        {
            // 1. Ready-made setups first: the one-click answer for "I want pistol only".
            new(() => Translator.Instance["admin_setup.menu_option", setupName], OpenSetups),
            // 2. Round types, then 3. the weapon categories: together that is "build your own".
            new(() => Translator.Instance["admin_rounds.menu_option",
                Get(RoundType.Pistol), Get(RoundType.HalfBuy), Get(RoundType.FullBuy)], OpenRounds),
        };

        foreach (var category in WeaponCatalog.Categories)
        {
            var on = category.Weapons.Count(pool.Contains);
            items.Add(new AdminMenuItem(() => $"{category.DisplayName} ({on}/{category.Weapons.Count})",
                p => OpenCategory(p, category)));
        }

        items.Add(new AdminMenuItem(() => Translator.Instance["admin_weapons.presets"], OpenPresets));
        items.Add(new AdminMenuItem(() => Translator.Instance["admin_help.menu_option"], p =>
        {
            foreach (var line in WeaponPoolAdmin.HelpLines())
            {
                Helpers.WriteNewlineDelimited(line, p.PrintToChat);
            }
        }));

        Show(player, Translator.Instance["admin_weapons.menu_title", enabled, total], items, null, OpenMain);
    }

    private void OpenSetups(CCSPlayerController player)
    {
        using var langScope = Translator.PlayerScope(player);
        var items = new List<AdminMenuItem>();
        foreach (var setup in SetupCatalog.Setups)
        {
            items.Add(new AdminMenuItem(
                () => WithActiveMark(Translator.Instance[$"admin_setup.short.{setup.Key}"],
                    setup == SetupCatalog.Match(Configs.GetConfigData())),
                p => _admin.ApplySetup(setup, p.PrintToChat),
                Stay: true));
        }

        Show(player, Translator.Instance["admin_setup.title"], items, OpenMain, OpenSetups);
    }

    private void OpenRounds(CCSPlayerController player)
    {
        using var langScope = Translator.PlayerScope(player);
        var items = new List<AdminMenuItem>();
        foreach (var mix in RoundMixCatalog.Mixes)
        {
            items.Add(new AdminMenuItem(
                () => WithActiveMark(
                    Translator.Instance[$"admin_rounds.mix.{mix.Key}", mix.Pistol, mix.HalfBuy, mix.FullBuy],
                    mix == CurrentMix()),
                p => _admin.SetRoundMix(mix.ToPercentages(), p.PrintToChat),
                Stay: true));
        }

        Show(player, Translator.Instance["admin_rounds.title"], items, OpenMain, OpenRounds);
    }

    private void OpenCategory(CCSPlayerController player, WeaponCatalog.WeaponCategory category)
    {
        using var langScope = Translator.PlayerScope(player);
        var items = new List<AdminMenuItem>();
        foreach (var weapon in category.Weapons)
        {
            items.Add(new AdminMenuItem(
                () =>
                {
                    var state = WeaponPoolAdmin.IsEnabled(weapon)
                        ? Translator.Instance["admin_weapons.on"]
                        : Translator.Instance["admin_weapons.off"];
                    return $"{state} {WeaponCatalog.GetDisplayName(weapon)}";
                },
                p => _admin.SetWeapon(weapon, null, p.PrintToChat),
                Stay: true));
        }

        items.Add(new AdminMenuItem(
            () => Translator.Instance["admin_weapons.enable_all", category.DisplayName],
            p => _admin.SetCategory(category, true, p.PrintToChat),
            Stay: true));
        items.Add(new AdminMenuItem(
            () => Translator.Instance["admin_weapons.disable_all", category.DisplayName],
            p => _admin.SetCategory(category, false, p.PrintToChat),
            Stay: true));

        Show(player, Translator.Instance["admin_weapons.category_title", category.DisplayName], items, OpenMain,
            p => OpenCategory(p, category));
    }

    private void OpenPresets(CCSPlayerController player)
    {
        using var langScope = Translator.PlayerScope(player);
        var items = new List<AdminMenuItem>();
        foreach (var preset in WeaponCatalog.Presets)
        {
            items.Add(new AdminMenuItem(() => $"{preset.Key} ({preset.Weapons.Count})", p =>
            {
                _admin.ApplyPreset(preset, p.PrintToChat);
                OpenMain(p);
            }));
        }

        Show(player, Translator.Instance["admin_weapons.presets_title"], items, OpenMain, OpenPresets);
    }

    private static RoundMixCatalog.RoundMix? CurrentMix()
    {
        var config = Configs.GetConfigData();
        return config.RoundTypeSelection == RoundTypeSelectionOption.Random
            ? RoundMixCatalog.Match(config.RoundTypePercentages)
            : null;
    }

    private static string WithActiveMark(string label, bool active)
    {
        // Same mark as an enabled weapon, in front so it is never the part that gets cut off.
        return active ? $"{Translator.Instance["admin_weapons.on"]} {label}" : label;
    }

    private void Show(CCSPlayerController player, string title, IReadOnlyList<AdminMenuItem> items,
        Action<CCSPlayerController>? back, Action<CCSPlayerController> reopen)
    {
        if (_menuManagerBackend is not null)
        {
            try
            {
                _menuManagerBackend.Open(player, title, items, back, reopen);
                return;
            }
            catch (Exception ex) when (ex is IOException or TypeLoadException or MissingMemberException
                                           or BadImageFormatException)
            {
                // CS2MenuManager is not installed (or is a build without these members): use chat menus from now on.
                Log.Warn($"CS2MenuManager is not available, the admin menu uses chat menus: {ex.Message}");
                _menuManagerBackend = null;
            }
        }

        _chatBackend.Open(player, title, items, back, reopen);
    }
}
