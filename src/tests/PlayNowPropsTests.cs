using Arcadia.EA;
using static Arcadia.EA.Constants.FeslTransmissionType;
using Xunit;
using Arcadia.Handlers;

namespace tests;

public class PlayNowPropsTests
{
    private static PlayNowProps Props(Dictionary<string, string> props)
    {
        var data = new Dictionary<string, string> { ["TXN"] = "Start", ["players.[]"] = "1" };
        foreach (var (key, value) in props) data[$"players.0.props.{{{key}}}"] = value;
        data["players.0.props.{}"] = $"{props.Count}";

        return new PlayNowProps(new Packet("pnow", SinglePacketRequest, 1, data));
    }

    private static GameServerListing Game(Dictionary<string, string> data)
    {
        return new GameServerListing { PartitionId = "/ps3/hl2-2008", Platform = "PS3", Data = new(data) };
    }

    [Fact]
    public void Indexer_ReadsPropsOfFirstPlayer()
    {
        var props = Props(new() { ["sessionType"] = "listServers", ["maxListServersResult"] = "9" });

        Assert.Equal("listServers", props["sessionType"]);
        Assert.Equal("9", props["maxListServersResult"]);
        Assert.Null(props["hostSetupTimeout"]);
    }

    [Theory]
    [InlineData("1.10", true)]
    [InlineData("1.00", false)]
    [InlineData(null, false)]
    public void Matches_VersionFilter_ComparesGameAttribute(string? gameVersion, bool expected)
    {
        var props = Props(new() { ["filter-version"] = "1.10", ["filterToGame-version"] = "version" });
        var game = Game(gameVersion is null ? [] : new() { ["B-version"] = gameVersion });

        Assert.Equal(expected, props.Matches(game));
    }

    [Theory]
    [InlineData("cp_well", true)]
    [InlineData("tc_hydro", true)]
    [InlineData("ctf_2fort", false)]
    public void Matches_ValueList_AcceptsAnyListedValue(string map, bool expected)
    {
        var props = Props(new() { ["filter-MapFilter"] = "\"cp_well,tc_hydro\"", ["filterToGame-MapFilter"] = "U-MapName" });

        Assert.Equal(expected, props.Matches(Game(new() { ["B-U-MapName"] = map })));
    }

    [Fact]
    public void Matches_FilterWithoutGameAttribute_IsIgnored()
    {
        var props = Props(new() { ["filter-version"] = "1.10" });

        Assert.True(props.Matches(Game([])));
    }

    [Fact]
    public void CanReset_IgnoresSettingsButNotOtherFilters()
    {
        var props = Props(new()
        {
            ["filter-version"] = "1.10",
            ["filterToGame-version"] = "version",
            ["filter-MapFilter"] = "cp_well",
            ["filterToGame-MapFilter"] = "U-MapName",
        });

        var idle = Game(new() { ["B-version"] = "1.10", ["B-U-MapName"] = "ctf_2fort" });
        var outdated = Game(new() { ["B-version"] = "1.00", ["B-U-MapName"] = "cp_well" });

        Assert.False(props.Matches(idle));
        Assert.True(props.CanReset(idle));
        Assert.False(props.CanReset(outdated));
    }

    [Fact]
    public void Settings_MapsUserFiltersToGameAttributes()
    {
        var props = Props(new()
        {
            ["filter-version"] = "1.10",
            ["filterToGame-version"] = "version",
            ["filter-MapFilter"] = "cp_well",
            ["filterToGame-MapFilter"] = "U-MapName",
            ["filter-RankedFilter"] = "Ranked",
            ["filterToGame-RankedFilter"] = "U-IsRanked",
        });

        var settings = props.Settings().ToDictionary();

        Assert.Equal(2, settings.Count);
        Assert.Equal("cp_well", settings["B-U-MapName"]);
        Assert.Equal("Ranked", settings["B-U-IsRanked"]);
    }

    [Theory]
    [InlineData("Low", 500f)]
    [InlineData("High", 125f)]
    [InlineData("Medium", 0f)]
    public void Fit_WeightsTableCellOfPreferenceAndGameValue(string duration, float expected)
    {
        var props = Props(new()
        {
            ["pref-TimeRemainPreference"] = "Low",
            ["fitValues-TimeRemainPreference"] = "Low,High",
            ["fitTable-TimeRemainPreference"] = "1;0.25|1;0.25",
            ["fitWeight-TimeRemainPreference"] = "500",
            ["prefToGame-TimeRemainPreference"] = "U-Duration",
        });

        Assert.Equal(expected, props.Fit(Game(new() { ["B-U-Duration"] = duration })));
    }

    [Fact]
    public void Fit_SumsPreferencesAndClampsCells()
    {
        var props = Props(new()
        {
            ["pref-A"] = "x",
            ["fitValues-A"] = "x,y",
            ["fitTable-A"] = "2;0|0;1",
            ["fitWeight-A"] = "100",
            ["prefToGame-A"] = "U-A",
            ["pref-B"] = "y",
            ["fitValues-B"] = "x,y",
            ["fitTable-B"] = "1;-1|0.5;1",
            ["fitWeight-B"] = "10",
            ["prefToGame-B"] = "U-B",
        });

        Assert.Equal(105f, props.Fit(Game(new() { ["B-U-A"] = "x", ["B-U-B"] = "x" })));
        Assert.Equal(0f, props.Fit(Game(new() { ["B-U-A"] = "y", ["B-U-B"] = "z" })));
    }

    [Theory]
    [InlineData("1;1", "500")]
    [InlineData("1;0.25|1;0.25", "NaN")]
    [InlineData(null, "500")]
    public void Fit_IncompletePreference_IsZero(string? table, string weight)
    {
        var props = new Dictionary<string, string>
        {
            ["pref-TimeRemainPreference"] = "High",
            ["fitValues-TimeRemainPreference"] = "Low,High",
            ["fitWeight-TimeRemainPreference"] = weight,
            ["prefToGame-TimeRemainPreference"] = "U-Duration",
        };
        if (table is not null) props["fitTable-TimeRemainPreference"] = table;

        Assert.Equal(0f, Props(props).Fit(Game(new() { ["B-U-Duration"] = "High" })));
    }
}
