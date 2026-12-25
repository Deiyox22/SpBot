using System.Text.Json;
using System.Text.Json.Nodes;

namespace A2B.Relay;

/// <summary>
/// What a server allows: its activities and its features. Each server takes one of two models, "alea" or "zia", which hold exactly what
/// the bot does today on those games; a new server only says how it differs, in data/servers/&lt;name&gt;.json:
/// <code>{ "nom": "Nouveau", "modele": "alea", "sans": ["table", "dreams"], "avec": [] }</code>
/// Alea, RetroZia and MultiZia need no file and are never limited by one, so nothing changes for them. For a server with a file, an
/// activity it lacks is not played (the bot farms instead and says so), and an activity whose messages its protocol does not have is
/// turned off by itself. A file never adds a message the bot may send: that list stays the one checked by hand.
/// </summary>
internal sealed class ServerProfile
{
    /// <summary>The two models: the activities and features the bot has on each kind of game today.</summary>
    private static readonly Dictionary<string, (string[] Modes, string[] Features)> Models = new()
    {
        ["alea"] = (["auto", "farm", "dungeon", "route", "table", "dreams", "arena", "harvest"], ["keys", "tourment", "companion", "challenges", "capture", "gear-wisdom", "bank"]),
        ["zia"] = (["farm", "harvest", "dungeon"], ["companion", "gear-stats", "raise-stats", "risk", "rest", "bank-command"]),
    };

    /// <summary>The messages an activity or a feature sends: a new server's protocol must have them, or it is turned off.</summary>
    private static readonly Dictionary<string, string[]> Needs = new()
    {
        ["dreams"] = ["SongeActionMessage"],
        ["arena"] = ["ObjectUseMessage"],
        ["table"] = ["TourmentLaunchRequestMessage", "DungeonLaunchRequestMessage"],
        ["tourment"] = ["TourmentLaunchRequestMessage"],
        ["harvest"] = ["InteractiveUseRequestMessage"],
    };

    private readonly HashSet<string> _warned = [];

    private ServerProfile(string name, string model, string[] modes, string[] features, bool fromFile, string[] missing)
    {
        Name = name;
        Model = model;
        Modes = modes;
        Features = features;
        FromFile = fromFile;
        Missing = missing;
    }

    /// <summary>The server this relay plays on.</summary>
    public static ServerProfile Current { get; private set; } = new("Alea", "alea", Models["alea"].Modes, Models["alea"].Features, false, []);

    public string Name { get; }

    public string Model { get; }

    public string[] Modes { get; }

    public string[] Features { get; }

    /// <summary>True when a file describes this server: only then does the profile limit the bot.</summary>
    public bool FromFile { get; }

    /// <summary>What the server's protocol lacks, as "activity: message".</summary>
    public string[] Missing { get; }

    /// <summary>Sets the server played on: its model, then its file when there is one, then what its protocol lacks.</summary>
    public static void Use(string name, string model, string dataDir, IEnumerable<string>? messages)
    {
        var modes = Models[model].Modes.ToList();
        var features = Models[model].Features.ToList();
        var fromFile = false;
        var path = Path.Combine(dataDir, "servers", name.ToLowerInvariant() + ".json");
        if (File.Exists(path))
        {
            try
            {
                var file = JsonNode.Parse(File.ReadAllText(path))?.AsObject();
                if (file?["modele"]?.GetValue<string>() is { } other && Models.ContainsKey(other))
                {
                    model = other;
                    modes = Models[model].Modes.ToList();
                    features = Models[model].Features.ToList();
                }

                foreach (var gone in file?["sans"]?.AsArray().Select(x => x?.GetValue<string>()) ?? [])
                {
                    modes.Remove(gone ?? string.Empty);
                    features.Remove(gone ?? string.Empty);
                }

                foreach (var more in file?["avec"]?.AsArray().Select(x => x?.GetValue<string>()) ?? [])
                {
                    if (more is not null && !features.Contains(more) && !modes.Contains(more))
                    {
                        (Models.Values.Any(m => m.Modes.Contains(more)) ? modes : features).Add(more);
                    }
                }

                fromFile = true;
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException)
            {
                Console.WriteLine($"server file {path} not read ({e.Message}): the {model} model is used as it is");
            }
        }

        // The protocol: what a new server lacks is turned off; on the three known servers it is only noted.
        var missing = new List<string>();
        if (messages is not null)
        {
            var known = messages.ToHashSet();
            foreach (var (what, needs) in Needs)
            {
                if ((modes.Contains(what) || features.Contains(what)) && needs.FirstOrDefault(n => !known.Contains(n)) is { } lacking)
                {
                    missing.Add($"{what}: {lacking}");
                    if (fromFile)
                    {
                        modes.Remove(what);
                        features.Remove(what);
                    }
                }
            }
        }

        Current = new ServerProfile(name, model, [.. modes], [.. features], fromFile, [.. missing]);
        Console.WriteLine($"server {name} ({model}{(fromFile ? ", from " + path : string.Empty)}): {string.Join(' ', Current.Modes)} | {string.Join(' ', Current.Features)}"
            + (missing.Count > 0 ? $" | protocol lacks {string.Join(", ", missing)}" : string.Empty));
    }

    /// <summary>The activity to play: the one chosen, unless this server's file leaves it out (then farm, said once).</summary>
    public string Mode(string mode)
    {
        if (!FromFile || mode is "follow" or "" || Modes.Contains(mode == "zdungeon" ? "dungeon" : mode))
        {
            return mode;
        }

        lock (_warned)
        {
            if (_warned.Add(mode))
            {
                Console.WriteLine($"server {Name}: the activity {mode} is not available here, the bot farms instead");
            }
        }

        return Modes.Contains("farm") ? "farm" : mode;
    }

    /// <summary>True when the server has this feature.</summary>
    public bool Has(string feature) => Features.Contains(feature);

    /// <summary>What the interface needs: the server's name, its model, its activities and features.</summary>
    public object View => new { name = Name, model = Model, modes = Modes, features = Features, fromFile = FromFile, missing = Missing };
}
