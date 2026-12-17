using System.Globalization;
using Arcadia.EA;

namespace Arcadia.Handlers;

public sealed class PlayNowProps(Packet request)
{
    private const string Prefix = "players.0.props.{";

    private readonly Dictionary<string, string> _props = request.DataDict
        .Where(x => x.Key.StartsWith(Prefix) && x.Key.EndsWith('}'))
        .ToDictionary(x => x.Key[Prefix.Length..^1], x => x.Value);

    public string? this[string name] => _props.GetValueOrDefault(name);

    public bool Matches(GameServerListing game)
    {
        return Named("filter-").All(name => Matches(name, game));
    }

    public bool CanReset(GameServerListing game)
    {
        return Named("filter-").Where(name => !IsSetting(name)).All(name => Matches(name, game));
    }

    public IEnumerable<KeyValuePair<string, string>> Settings()
    {
        return Named("filter-").Where(IsSetting).Select(name => KeyValuePair.Create($"B-{this[$"filterToGame-{name}"]}", Values($"filter-{name}").FirstOrDefault() ?? string.Empty));
    }

    private bool IsSetting(string name)
    {
        return this[$"filterToGame-{name}"]?.StartsWith("U-") == true;
    }

    private bool Matches(string name, GameServerListing game)
    {
        var attribute = this[$"filterToGame-{name}"];
        return string.IsNullOrEmpty(attribute) || Values($"filter-{name}").Contains(game.Data.GetValueOrDefault($"B-{attribute}"));
    }

    public float Fit(GameServerListing game)
    {
        return Named("pref-").Sum(name => Preference(name, game));
    }

    private float Preference(string name, GameServerListing game)
    {
        var attribute = this[$"prefToGame-{name}"];
        var table = this[$"fitTable-{name}"];
        if (string.IsNullOrEmpty(attribute) || table is null) return 0f;

        var values = Values($"fitValues-{name}");
        var row = Array.IndexOf(values, this[$"pref-{name}"]);
        var column = Array.IndexOf(values, game.Data.GetValueOrDefault($"B-{attribute}"));
        var cells = table.Split('|', ';');
        var index = row * values.Length + column;
        if (row < 0 || column < 0 || index >= cells.Length) return 0f;

        return Number(this[$"fitWeight-{name}"]) * Math.Clamp(Number(cells[index]), 0f, 1f);
    }

    private IEnumerable<string> Named(string prefix)
    {
        return _props.Keys.Where(x => x.StartsWith(prefix)).Select(x => x[prefix.Length..]);
    }

    private string[] Values(string name)
    {
        return this[name]?.Trim('"').Split(',') ?? [];
    }

    private static float Number(string? text)
    {
        return float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && float.IsFinite(number) ? number : 0f;
    }
}
