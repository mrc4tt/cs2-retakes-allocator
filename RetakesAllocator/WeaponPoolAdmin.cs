using CounterStrikeSharp.API.Modules.Entities.Constants;
using CounterStrikeSharp.API.Modules.Utils;
using RetakesAllocatorCore;
using RetakesAllocatorCore.Config;
using RetakesAllocatorCore.Managers;

namespace RetakesAllocator;

/// <summary>
/// Changes the server's weapon pool (UsableWeapons) at runtime and saves it to config.json.
/// Shared by the in-game admin menu and the css_allocator_weapon / css_allocator_preset console
/// commands, so admins without FTP access can manage it from chat, the server console or RCON.
/// </summary>
public class WeaponPoolAdmin
{
    private readonly Action _onChanged;

    /// <param name="onChanged">Called after a successful save, e.g. to drop cached gun-menu lists.</param>
    public WeaponPoolAdmin(Action onChanged)
    {
        _onChanged = onChanged;
    }

    public static HashSet<CsItem> CurrentPool() => Configs.GetConfigData().UsableWeapons.ToHashSet();

    public static bool IsEnabled(CsItem weapon) => Configs.GetConfigData().UsableWeapons.Contains(weapon);

    /// <param name="enable">true/false to set, null to toggle.</param>
    public bool SetWeapon(CsItem weapon, bool? enable, Action<string> reply)
    {
        var pool = CurrentPool();
        var newState = enable ?? !pool.Contains(weapon);
        if (newState)
        {
            pool.Add(weapon);
        }
        else
        {
            pool.Remove(weapon);
        }

        if (!Save(pool, reply))
        {
            return false;
        }

        var key = newState ? "admin_weapons.enabled" : "admin_weapons.disabled";
        Reply(reply, Translator.Instance[key, WeaponCatalog.GetDisplayName(weapon)]);
        ReportProblems(reply);
        return true;
    }

    /// <summary>Turns several weapons on or off with a single save.</summary>
    public bool SetWeapons(IReadOnlyCollection<CsItem> weapons, bool enable, Action<string> reply)
    {
        var pool = CurrentPool();
        foreach (var weapon in weapons)
        {
            if (enable)
            {
                pool.Add(weapon);
            }
            else
            {
                pool.Remove(weapon);
            }
        }

        if (!Save(pool, reply))
        {
            return false;
        }

        var key = enable ? "admin_weapons.enabled" : "admin_weapons.disabled";
        var names = string.Join(", ", WeaponCatalog.SortForConfig(weapons).Select(WeaponCatalog.GetDisplayName));
        Reply(reply, Translator.Instance[key, names]);
        ReportProblems(reply);
        return true;
    }

    public bool SetCategory(WeaponCatalog.WeaponCategory category, bool enable, Action<string> reply)
    {
        var pool = CurrentPool();
        foreach (var weapon in category.Weapons)
        {
            if (enable)
            {
                pool.Add(weapon);
            }
            else
            {
                pool.Remove(weapon);
            }
        }

        if (!Save(pool, reply))
        {
            return false;
        }

        var key = enable ? "admin_weapons.enabled" : "admin_weapons.disabled";
        Reply(reply, Translator.Instance[key, category.DisplayName]);
        ReportProblems(reply);
        return true;
    }

    public bool ApplyPreset(WeaponCatalog.WeaponPreset preset, Action<string> reply)
    {
        if (!Save(preset.Weapons, reply))
        {
            return false;
        }

        Reply(reply, Translator.Instance["admin_weapons.preset_applied", preset.Key, preset.Weapons.Count]);
        ReportProblems(reply);
        return true;
    }

    public static Dictionary<RoundType, int> CurrentRoundMix() =>
        new(Configs.GetConfigData().RoundTypePercentages);

    /// <summary>
    /// Sets the round type mix (e.g. 100/0/0 for pistol only) and saves it to config.json. It stays
    /// until an admin changes it again, across map changes and restarts. Applies from the next round.
    /// </summary>
    public bool SetRoundMix(IReadOnlyDictionary<RoundType, int> percentages, Action<string> reply)
    {
        var previousSelection = Configs.GetConfigData().RoundTypeSelection;
        try
        {
            Configs.SaveRoundMix(percentages);
        }
        catch (Exception e)
        {
            Log.Error($"Failed to save RoundTypePercentages: {e}");
            Reply(reply, Translator.Instance["admin_weapons.save_failed", e.Message]);
            return false;
        }

        Log.Info($"RoundTypePercentages updated and saved to '{Configs.ConfigFilePath}'.");
        RoundTypeManager.Instance.Reconfigure();

        var mix = CurrentRoundMix();
        Reply(reply, Translator.Instance["admin_rounds.saved",
            mix[RoundType.Pistol], mix[RoundType.HalfBuy], mix[RoundType.FullBuy]]);
        if (previousSelection != RoundTypeSelectionOption.Random)
        {
            Reply(reply, Translator.Instance["admin_rounds.selection_switched", previousSelection]);
        }

        return true;
    }

    /// <summary>Applies a ready-made setup (weapon preset + round mix) in a single save.</summary>
    public bool ApplySetup(SetupCatalog.Setup setup, Action<string> reply)
    {
        var previousSelection = Configs.GetConfigData().RoundTypeSelection;
        try
        {
            Configs.SaveSetup(setup.WeaponPreset.Weapons, setup.RoundMix.ToPercentages());
        }
        catch (Exception e)
        {
            Log.Error($"Failed to save setup '{setup.Key}': {e}");
            Reply(reply, Translator.Instance["admin_weapons.save_failed", e.Message]);
            return false;
        }

        Log.Info($"Setup '{setup.Key}' applied and saved to '{Configs.ConfigFilePath}'.");
        RoundTypeManager.Instance.Reconfigure();
        _onChanged();

        var mix = setup.RoundMix;
        Reply(reply, Translator.Instance["admin_setup.applied", Translator.Instance[$"admin_setup.name.{setup.Key}"],
            setup.WeaponPreset.Weapons.Count, mix.Pistol, mix.HalfBuy, mix.FullBuy]);
        if (previousSelection != RoundTypeSelectionOption.Random)
        {
            Reply(reply, Translator.Instance["admin_rounds.selection_switched", previousSelection]);
        }

        return true;
    }

    /// <summary>The admin command overview for !gphelp, in the current translation scope.</summary>
    public static IEnumerable<string> HelpLines()
    {
        yield return Translator.Instance["admin_help.header"];
        yield return Translator.Instance["admin_help.menu"];
        yield return Translator.Instance["admin_help.setup", string.Join(", ", SetupCatalog.Setups.Select(s => s.Key))];
        yield return Translator.Instance["admin_help.rounds", string.Join(", ", RoundMixCatalog.Mixes.Select(m => m.Key))];
        yield return Translator.Instance["admin_help.preset", string.Join(", ", WeaponCatalog.Presets.Select(p => p.Key))];
        yield return Translator.Instance["admin_help.onoff"];
        yield return Translator.Instance["admin_help.toggle"];
        yield return Translator.Instance["admin_help.list"];
        yield return Translator.Instance["admin_help.nextround"];
        yield return Translator.Instance["admin_help.reload"];
        yield return Translator.Instance["admin_help.saved"];

        var current = SetupCatalog.Match(Configs.GetConfigData());
        yield return Translator.Instance["admin_help.current",
            current is null ? Translator.Instance["admin_setup.custom"] : Translator.Instance[$"admin_setup.name.{current.Key}"]];
        yield return DescribeRoundMix();
    }

    public static string DescribeRoundMix()
    {
        var config = Configs.GetConfigData();
        var mix = config.RoundTypePercentages;
        int Get(RoundType t) => mix.TryGetValue(t, out var v) ? v : 0;
        return Translator.Instance["admin_rounds.current",
            Get(RoundType.Pistol), Get(RoundType.HalfBuy), Get(RoundType.FullBuy), config.RoundTypeSelection];
    }

    /// <summary>One line per category: "Rifles (5/7): AK-47, M4A4, ... | off: SG 553, AUG".</summary>
    public static IEnumerable<string> DescribePool()
    {
        var pool = CurrentPool();
        foreach (var category in WeaponCatalog.Categories)
        {
            var on = category.Weapons.Where(pool.Contains).Select(WeaponCatalog.GetDisplayName).ToList();
            var off = category.Weapons.Where(w => !pool.Contains(w)).Select(WeaponCatalog.GetDisplayName).ToList();
            var line = $"{category.DisplayName} ({on.Count}/{category.Weapons.Count}): " +
                       (on.Count > 0 ? string.Join(", ", on) : "-");
            if (off.Count > 0)
            {
                line += $" | off: {string.Join(", ", off)}";
            }

            yield return line;
        }
    }

    private bool Save(IEnumerable<CsItem> pool, Action<string> reply)
    {
        try
        {
            Configs.SaveUsableWeapons(pool);
        }
        catch (Exception e)
        {
            Log.Error($"Failed to save UsableWeapons: {e}");
            Reply(reply, Translator.Instance["admin_weapons.save_failed", e.Message]);
            return false;
        }

        Log.Info($"UsableWeapons updated and saved to '{Configs.ConfigFilePath}'.");
        _onChanged();
        return true;
    }

    /// <summary>
    /// Warns about round slots that are now empty for a team (players would get no gun there) and
    /// about DefaultWeapons entries that point at a disabled gun (that default is skipped).
    /// </summary>
    private static void ReportProblems(Action<string> reply)
    {
        var slots = new[]
        {
            (WeaponAllocationType.PistolRound, "roundtype.Pistol"),
            (WeaponAllocationType.HalfBuyPrimary, "roundtype.HalfBuy"),
            (WeaponAllocationType.FullBuyPrimary, "roundtype.FullBuy"),
        };
        var teams = new[]
        {
            (CsTeam.Terrorist, "teams.terrorist_short"),
            (CsTeam.CounterTerrorist, "teams.counter_terrorist_short"),
        };

        foreach (var (team, teamKey) in teams)
        {
            foreach (var (slot, slotKey) in slots)
            {
                if (WeaponHelpers.GetPossibleWeaponsForAllocationType(slot, team).Count == 0)
                {
                    Reply(reply, Translator.Instance["admin_weapons.empty_slot",
                        Translator.Instance[slotKey], Translator.Instance[teamKey]]);
                }
            }
        }
    }

    private static void Reply(Action<string> reply, string message)
    {
        Helpers.WriteNewlineDelimited(message, reply);
    }
}
