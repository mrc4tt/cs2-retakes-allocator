using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Menu;
using RetakesAllocatorCore;
using RetakesAllocatorCore.Config;

namespace RetakesAllocator.Menus;

/// <summary>
/// Chat menu for admins to turn weapons on/off for the whole server (UsableWeapons). Every change
/// is saved to config.json right away, so no FTP access is needed. Pages: category list ->
/// weapons in a category (toggle one, or all at once) / presets.
/// </summary>
public class AdminWeaponsMenu
{
    private readonly WeaponPoolAdmin _admin;

    public AdminWeaponsMenu(WeaponPoolAdmin admin)
    {
        _admin = admin;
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
            : Translator.Instance[$"admin_setup.name.{current.Key}"];

        var menu = new ChatMenu(Translator.Instance["admin_weapons.menu_title", enabled, total]);

        // 1. Ready-made setups first: the one-click answer for "I want pistol only".
        menu.AddMenuOption(Translator.Instance["admin_setup.menu_option", setupName], (p, _) => OpenSetups(p));

        // 2. Round types, then 3. the weapon categories: together that is "build your own".
        var mix = config.RoundTypePercentages;
        int Get(RoundType t) => mix.TryGetValue(t, out var v) ? v : 0;
        menu.AddMenuOption(
            Translator.Instance["admin_rounds.menu_option",
                Get(RoundType.Pistol), Get(RoundType.HalfBuy), Get(RoundType.FullBuy)],
            (p, _) => OpenRounds(p));

        foreach (var category in WeaponCatalog.Categories)
        {
            var on = category.Weapons.Count(pool.Contains);
            menu.AddMenuOption($"{category.DisplayName} ({on}/{category.Weapons.Count})",
                (p, _) => OpenCategory(p, category));
        }

        menu.AddMenuOption(Translator.Instance["admin_weapons.presets"], (p, _) => OpenPresets(p));
        menu.AddMenuOption(Translator.Instance["admin_help.menu_option"], (p, _) =>
        {
            using var scope = Translator.PlayerScope(p);
            foreach (var line in WeaponPoolAdmin.HelpLines())
            {
                Helpers.WriteNewlineDelimited(line, p.PrintToChat);
            }
        });
        MenuManager.OpenChatMenu(player, menu);
    }

    private void OpenSetups(CCSPlayerController player)
    {
        using var langScope = Translator.PlayerScope(player);
        var current = SetupCatalog.Match(Configs.GetConfigData());

        var menu = new ChatMenu(Translator.Instance["admin_setup.title"]);
        foreach (var setup in SetupCatalog.Setups)
        {
            var label = Translator.Instance[$"admin_setup.name.{setup.Key}"];
            if (setup == current)
            {
                label = $"{label} {Translator.Instance["admin_rounds.active"]}";
            }

            menu.AddMenuOption(label, (p, _) =>
            {
                using var scope = Translator.PlayerScope(p);
                _admin.ApplySetup(setup, p.PrintToChat);
                OpenMain(p);
            });
        }

        menu.AddMenuOption(Translator.Instance["admin_weapons.back"], (p, _) => OpenMain(p));
        MenuManager.OpenChatMenu(player, menu);
    }

    private void OpenRounds(CCSPlayerController player)
    {
        using var langScope = Translator.PlayerScope(player);
        var config = Configs.GetConfigData();
        var current = config.RoundTypeSelection == RoundTypeSelectionOption.Random
            ? RoundMixCatalog.Match(config.RoundTypePercentages)
            : null;

        var menu = new ChatMenu(Translator.Instance["admin_rounds.title"]);
        foreach (var mix in RoundMixCatalog.Mixes)
        {
            var label = Translator.Instance[$"admin_rounds.mix.{mix.Key}", mix.Pistol, mix.HalfBuy, mix.FullBuy];
            if (mix == current)
            {
                label = $"{label} {Translator.Instance["admin_rounds.active"]}";
            }

            menu.AddMenuOption(label, (p, _) =>
            {
                using var scope = Translator.PlayerScope(p);
                _admin.SetRoundMix(mix.ToPercentages(), p.PrintToChat);
                OpenRounds(p);
            });
        }

        menu.AddMenuOption(Translator.Instance["admin_weapons.back"], (p, _) => OpenMain(p));
        MenuManager.OpenChatMenu(player, menu);
    }

    private void OpenCategory(CCSPlayerController player, WeaponCatalog.WeaponCategory category)
    {
        using var langScope = Translator.PlayerScope(player);
        var menu = new ChatMenu(Translator.Instance["admin_weapons.category_title", category.DisplayName]);
        foreach (var weapon in category.Weapons)
        {
            var state = WeaponPoolAdmin.IsEnabled(weapon)
                ? Translator.Instance["admin_weapons.on"]
                : Translator.Instance["admin_weapons.off"];
            menu.AddMenuOption($"{state} {WeaponCatalog.GetDisplayName(weapon)}", (p, _) =>
            {
                using var langScope = Translator.PlayerScope(p);
                _admin.SetWeapon(weapon, null, p.PrintToChat);
                OpenCategory(p, category);
            });
        }

        menu.AddMenuOption(Translator.Instance["admin_weapons.enable_all", category.DisplayName], (p, _) =>
        {
            using var langScope = Translator.PlayerScope(p);
            _admin.SetCategory(category, true, p.PrintToChat);
            OpenCategory(p, category);
        });
        menu.AddMenuOption(Translator.Instance["admin_weapons.disable_all", category.DisplayName], (p, _) =>
        {
            using var langScope = Translator.PlayerScope(p);
            _admin.SetCategory(category, false, p.PrintToChat);
            OpenCategory(p, category);
        });
        menu.AddMenuOption(Translator.Instance["admin_weapons.back"], (p, _) => OpenMain(p));

        MenuManager.OpenChatMenu(player, menu);
    }

    private void OpenPresets(CCSPlayerController player)
    {
        using var langScope = Translator.PlayerScope(player);
        var menu = new ChatMenu(Translator.Instance["admin_weapons.presets_title"]);
        foreach (var preset in WeaponCatalog.Presets)
        {
            menu.AddMenuOption($"{preset.Key} - {preset.Description}", (p, _) =>
            {
                using var langScope = Translator.PlayerScope(p);
                _admin.ApplyPreset(preset, p.PrintToChat);
                OpenMain(p);
            });
        }

        menu.AddMenuOption(Translator.Instance["admin_weapons.back"], (p, _) => OpenMain(p));
        MenuManager.OpenChatMenu(player, menu);
    }
}
