using System.Text.Json;

namespace A2B.Relay;

internal sealed partial class FightBot
{
    /// <summary>The group in each pile of soul stones, learned when a stone is won or used (data/stones.json): a pile keeps its number from one day to the next.</summary>
    internal static class StoneBook
    {
        private static readonly object Gate = new();
        private static Dictionary<long, long[]>? _all;

        private static string File => Path.Combine(BotHub.DataDir, "stones.json");

        private static Dictionary<long, long[]> Load()
        {
            if (_all is null)
            {
                _all = [];
                try
                {
                    if (System.IO.File.Exists(File))
                    {
                        _all = JsonSerializer.Deserialize<Dictionary<long, long[]>>(System.IO.File.ReadAllText(File)) ?? [];
                    }
                }
                catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
                {
                    // Learned again as the stones are won or used.
                }
            }

            return _all;
        }

        public static long[]? Of(long uid)
        {
            lock (Gate)
            {
                return Load().GetValueOrDefault(uid) is { Length: > 0 } kinds ? kinds : null;
            }
        }

        public static void See(long uid, long[] kinds)
        {
            lock (Gate)
            {
                if (kinds.Length == 0 || (Load().GetValueOrDefault(uid) is { } known && known.Order().SequenceEqual(kinds.Order())))
                {
                    return;
                }

                _all![uid] = kinds;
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
