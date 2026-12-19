using System.Text.Json;
using CounterStrikeSharp.API.Modules.Entities.Constants;
using RetakesAllocatorCore;
using RetakesAllocatorCore.Config;

namespace RetakesAllocatorTest;

public class RoundMixAndSetupTests : BaseTestFixture
{
    private static readonly Dictionary<RoundType, int> PistolOnly = new()
    {
        {RoundType.Pistol, 100}, {RoundType.HalfBuy, 0}, {RoundType.FullBuy, 0},
    };

    [Test]
    public void RoundMixRewriteKeepsTemplateAndSwitchesToRandom()
    {
        var template = Configs.DefaultConfigTemplate.Replace(
            "\"RoundTypeSelection\": \"Random\"", "\"RoundTypeSelection\": \"ManualOrdering\"");
        var result = RoundMixWriter.Rewrite(template, PistolOnly);

        var parsed = Configs.ParseConfigDataForTests(result)!;
        Assert.That(parsed.RoundTypePercentages, Is.EqualTo(PistolOnly));
        Assert.That(parsed.RoundTypeSelection, Is.EqualTo(RoundTypeSelectionOption.Random));
        Assert.That(result, Does.Contain(
            "\"RoundTypePercentages\": {\n    \"Pistol\": 100,\n    \"HalfBuy\": 0,\n    \"FullBuy\": 0\n  },"));

        // The fixed-count block has the same keys but must not be touched.
        var original = Configs.ParseConfigDataForTests(Configs.DefaultConfigTemplate)!;
        Assert.That(parsed.RoundTypeRandomFixedCounts, Is.EqualTo(original.RoundTypeRandomFixedCounts));
        Assert.That(parsed.UsableWeapons, Is.EqualTo(original.UsableWeapons));
        Assert.That(result, Does.Contain("// │ 6) Round type mix"));
    }

    [TestCase("pistol", 100, 0, 0)]
    [TestCase("P", 100, 0, 0)]
    [TestCase("pistol-only", 100, 0, 0)]
    [TestCase("half", 0, 100, 0)]
    [TestCase("fullbuy", 0, 0, 100)]
    [TestCase("mixed", 15, 25, 60)]
    [TestCase("default", 15, 25, 60)]
    public void FindRoundMix(string key, int p, int h, int f)
    {
        var mix = RoundMixCatalog.Find(key)!;
        Assert.That((mix.Pistol, mix.HalfBuy, mix.FullBuy), Is.EqualTo((p, h, f)));
    }

    [Test]
    public void MixedMatchesTemplateDefault()
    {
        var template = Configs.ParseConfigDataForTests(Configs.DefaultConfigTemplate)!;
        Assert.That(RoundMixCatalog.Match(template.RoundTypePercentages)?.Key, Is.EqualTo("mixed"));
        Assert.That(SetupCatalog.Match(template)?.Key, Is.EqualTo("default"));
    }

    [TestCase("pistolonly", "pistolonly")]
    [TestCase("pistol", "pistolonly")]
    [TestCase("rifles", "fullbuy")]
    [TestCase("reset", "default")]
    [TestCase("nope", null)]
    public void FindSetup(string key, string? expected)
    {
        Assert.That(SetupCatalog.Find(key)?.Key, Is.EqualTo(expected));
    }

    [Test]
    public void EverySetupResolvesAndIsRecognised()
    {
        foreach (var setup in SetupCatalog.Setups)
        {
            Assert.That(setup.WeaponPreset, Is.Not.Null, setup.Key);
            Assert.That(setup.RoundMix, Is.Not.Null, setup.Key);

            var config = new ConfigData
            {
                UsableWeapons = setup.WeaponPreset.Weapons.ToList(),
                RoundTypePercentages = setup.RoundMix.ToPercentages(),
            };
            Assert.That(SetupCatalog.Match(config), Is.EqualTo(setup), setup.Key);
        }
    }

    [Test]
    public void PistolOnlySetupGivesOnlyPistols()
    {
        var setup = SetupCatalog.Find("pistolonly")!;
        Configs.OverrideConfigDataForTests(new ConfigData
        {
            UsableWeapons = setup.WeaponPreset.Weapons.ToList(),
            RoundTypePercentages = setup.RoundMix.ToPercentages(),
        });

        Assert.That(setup.WeaponPreset.Weapons.All(w => WeaponCatalog.Categories[0].Weapons.Contains(w)), Is.True);
        foreach (var team in new[] {CounterStrikeSharp.API.Modules.Utils.CsTeam.Terrorist,
                     CounterStrikeSharp.API.Modules.Utils.CsTeam.CounterTerrorist})
        {
            var weapons = WeaponHelpers.GetWeaponsForRoundType(RoundType.Pistol, team, null, false);
            Assert.That(weapons, Is.Not.Empty);
            Assert.That(weapons.All(w => setup.WeaponPreset.Weapons.Contains(w)), Is.True);
        }
    }

    [Test]
    public void SaveRoundMixRejectsBadSums()
    {
        Assert.Throws<ArgumentException>(() => Configs.SaveRoundMix(new Dictionary<RoundType, int>
        {
            {RoundType.Pistol, 50}, {RoundType.HalfBuy, 0}, {RoundType.FullBuy, 0},
        }));
        Assert.Throws<ArgumentException>(() => Configs.SaveRoundMix(new Dictionary<RoundType, int>
        {
            {RoundType.Pistol, 120}, {RoundType.HalfBuy, -20}, {RoundType.FullBuy, 0},
        }));
    }

    [Test]
    public void SaveSetupWritesBothAndPersists()
    {
        var path = Configs.ConfigFilePath!;
        var original = File.Exists(path) ? File.ReadAllText(path) : null;
        try
        {
            var setup = SetupCatalog.Find("pistolonly")!;
            Configs.SaveSetup(setup.WeaponPreset.Weapons, setup.RoundMix.ToPercentages());

            // Survives a reload from disk, i.e. a map change or server restart.
            Configs.Load(".");
            var config = Configs.GetConfigData();
            Assert.That(config.RoundTypePercentages, Is.EqualTo(PistolOnly));
            Assert.That(config.RoundTypeSelection, Is.EqualTo(RoundTypeSelectionOption.Random));
            Assert.That(config.UsableWeapons, Is.EquivalentTo(setup.WeaponPreset.Weapons));
            Assert.That(SetupCatalog.Match(config), Is.EqualTo(setup));

            // Changing it again "until an admin changes it": back to the default setup.
            var reset = SetupCatalog.Find("default")!;
            Configs.SaveSetup(reset.WeaponPreset.Weapons, reset.RoundMix.ToPercentages());
            Configs.Load(".");
            Assert.That(SetupCatalog.Match(Configs.GetConfigData()), Is.EqualTo(reset));
        }
        finally
        {
            if (original is not null)
            {
                File.WriteAllText(path, original);
            }
            else
            {
                File.Delete(path);
            }

            File.Delete(path + ".bak");
            Configs.Load(".");
        }
    }

    [Test]
    public void EveryLanguageHasEveryKey()
    {
        const string langDir = "../../../../RetakesAllocator/lang";
        var en = Keys(Path.Combine(langDir, "en.json"));
        Assert.That(en, Does.Contain("admin_help.header").And.Contain("admin_setup.name.pistolonly"));
        foreach (var setup in SetupCatalog.Setups)
        {
            Assert.That(en, Does.Contain($"admin_setup.name.{setup.Key}"));
            Assert.That(en, Does.Contain($"admin_setup.short.{setup.Key}"));
        }

        foreach (var mix in RoundMixCatalog.Mixes)
        {
            Assert.That(en, Does.Contain($"admin_rounds.mix.{mix.Key}"));
        }

        foreach (var file in Directory.GetFiles(langDir, "*.json"))
        {
            Assert.That(Keys(file), Is.EquivalentTo(en), Path.GetFileName(file));
        }
    }

    private static HashSet<string> Keys(string path) =>
        JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path))!.Keys.ToHashSet();
}

public class RoundTypeManagerReconfigureTests : BaseTestFixture
{
    [Test]
    public void ReconfigureKeepsCurrentRoundAndOverride()
    {
        var manager = RetakesAllocatorCore.Managers.RoundTypeManager.Instance;
        manager.Initialize();
        manager.SetCurrentRoundType(RoundType.FullBuy);
        manager.SetNextRoundTypeOverride(RoundType.HalfBuy);

        Configs.OverrideConfigDataForTests(new ConfigData
        {
            RoundTypePercentages = new() {{RoundType.Pistol, 100}, {RoundType.HalfBuy, 0}, {RoundType.FullBuy, 0}},
        });
        manager.Reconfigure();

        Assert.That(manager.GetCurrentRoundType(), Is.EqualTo(RoundType.FullBuy));
        Assert.That(manager.GetNextRoundType(), Is.EqualTo(RoundType.HalfBuy));
        manager.Initialize();
    }
}
