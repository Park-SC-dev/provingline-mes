using FactorySim.Line;

namespace Sim.Tests;

/// <summary>WMS review M12: the lot sizes of config materialLots must let one P01 batch or P03 roll declare at most the PLC's six input lots; a config that does not fails at load.</summary>
public class InputLotFitTests
{
    static List<MaterialConfig> Line1Materials() => LineConfig.Load(LineConfig.PathFor("line1")).Materials.ToList();

    [Fact]
    public void The_shipped_lot_sizes_fit_six_slots_exactly_at_worst()
    {
        // NCM may straddle (3), PVDF, CB, NMP line up with their lots (1 each): the cathode batch is at the limit
        Assert.Empty(LineConfig.InputLotMisfits(Line1Materials()));
    }

    [Fact]
    public void A_smaller_conductive_carbon_lot_needs_more_than_six_slots_and_is_named()
    {
        // CB lots of 40 kg do not line up with a 45 kg batch (2 + 1 lots): NCM 3 + PVDF 1 + CB 3 + NMP 1 = 8
        var materials = Line1Materials().Select(m => m.Code == "CB" ? m with { LotQty = 40 } : m).ToList();
        var problems = LineConfig.InputLotMisfits(materials);
        var text = Assert.Single(problems);
        Assert.Contains("P01 양극", text);
        Assert.Contains("CB 3", text);
        Assert.Contains("PLC 입력칸은 6칸", text);
    }

    [Fact]
    public void A_config_that_does_not_fit_fails_to_load_with_the_message()
    {
        var path = Path.Combine(Path.GetTempPath(), $"vgf-lotfit-{Guid.NewGuid():N}.json");
        var root = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(LineConfig.PathFor("line1")))!;
        foreach (var m in root["materialLots"]!.AsArray()) if (m!["material"]!.GetValue<string>() == "NMP") m["lotQty"] = 400;
        File.WriteAllText(path, root.ToJsonString());
        try
        {
            var e = Assert.Throws<InvalidDataException>(() => LineConfig.Load(path));
            Assert.Contains("PLC 입력칸", e.Message);
            Assert.Contains("NMP", e.Message);
        }
        finally { File.Delete(path); }
    }
}
