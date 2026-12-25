using System.Text.Json;

namespace A2B.Relay;

internal sealed partial class FightBot
{
    /// <summary>
    /// The upgrades a Fontaine Onirique sells, for the player to choose which ones the bot may buy: the ones seen in real runs
    /// (name and cost), and any new one a Fontaine shows. What each does is told by the server in the Fontaine: kept with it in data/dream-offers.json.
    /// </summary>
    internal static class DreamBook
    {
        internal sealed record Upgrade(string Label, int Cost, string? Effect = "");

        private static readonly object Gate = new();
        private static List<Upgrade>? _all;

        private static readonly Upgrade[] Known =
        [
            new("Acrobate", 15), new("Affûtage", 20), new("Ardeur", 10), new("Belliciste", 15), new("Carambolage", 10), new("Croissance onirique", 10), new("Évasion", 20),
            new("Longévité", 20), new("Pétulance", 20), new("Sable de Draconiros", 20), new("Sentinelle", 15), new("Souplesse", 15), new("Tempête Astrale", 10), new("Veine onirique", 15),
        ];

        private static string File => Path.Combine(BotHub.DataDir, "dream-offers.json");

        private static List<Upgrade> Load()
        {
            if (_all is null)
            {
                _all = [.. Known];
                try
                {
                    if (System.IO.File.Exists(File))
                    {
                        Merge(JsonSerializer.Deserialize<List<Upgrade>>(System.IO.File.ReadAllText(File)) ?? []);
                    }
                }
                catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
                {
                    // The known ones are enough; the file is written again at the next new upgrade.
                }
            }

            return _all;
        }

        /// <summary>Adds what is new or costs another price; true when something changed.</summary>
        private static bool Merge(IEnumerable<Upgrade> seen)
        {
            var changed = false;
            foreach (var s in seen.Where(u => !string.IsNullOrWhiteSpace(u.Label) && u.Label.Length <= 60))
            {
                var u = s with { Effect = Plain(s.Effect) };
                var at = _all!.FindIndex(k => Same(k.Label, u.Label));
                if (at < 0 && _all.Count < 100)
                {
                    _all.Add(u);
                    changed = true;
                }
                else if (at >= 0)
                {
                    var now = _all[at] with { Cost = u.Cost > 0 ? u.Cost : _all[at].Cost, Effect = u.Effect!.Length > 0 ? u.Effect : _all[at].Effect };
                    changed |= now != _all[at];
                    _all[at] = now;
                }
            }

            return changed;
        }

        /// <summary>The server's text on one line: its line breaks become commas, its markup goes.</summary>
        private static string Plain(string? text)
        {
            var lines = System.Text.RegularExpressions.Regex.Replace(System.Text.RegularExpressions.Regex.Replace(text ?? string.Empty, @"<br\s*/?>", "\n"), "<[^>]*>", string.Empty)
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var plain = string.Join(", ", lines);
            return plain.Length <= 200 ? plain : plain[..199] + "…";
        }

        private static bool Same(string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

        public static bool Skipped(IEnumerable<string>? skip, string label) => skip?.Any(s => Same(s, label)) == true;

        /// <summary>Every upgrade known, in the order of their names.</summary>
        public static IReadOnlyList<Upgrade> All
        {
            get
            {
                lock (Gate)
                {
                    return [.. Load().OrderBy(u => u.Label, StringComparer.Create(System.Globalization.CultureInfo.GetCultureInfo("fr-FR"), true))];
                }
            }
        }

        /// <summary>The points the cheapest upgrade the player wants costs: with fewer, a Fontaine is of no use. None wanted: never enough.</summary>
        public static int Cheapest(IReadOnlyCollection<string>? skip)
        {
            lock (Gate)
            {
                return Load().Where(u => !Skipped(skip, u.Label)).Select(u => u.Cost).DefaultIfEmpty(int.MaxValue).Min();
            }
        }

        public static void See(IEnumerable<Upgrade>? offers)
        {
            if (offers is null)
            {
                return;
            }

            lock (Gate)
            {
                Load();
                if (!Merge(offers))
                {
                    return;
                }

                try
                {
                    System.IO.File.WriteAllText(File, JsonSerializer.Serialize(_all));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    // Kept in memory for this run.
                }
            }
        }
    }
}
