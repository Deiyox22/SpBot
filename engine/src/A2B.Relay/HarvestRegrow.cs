using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;

namespace A2B.Relay;

/// <summary>
/// How long each resource takes to grow back, learned by every character and kept from one run to the next (data/harvest-regrow.json).
/// The time follows what is seen grow back; a resource found still cut only raises it to a quarter over the shortest time known, as
/// another player may have cut it again unseen: without that bound the time goes up and up, and the bot waits for what is ready.
/// </summary>
internal static class HarvestRegrow
{
    /// <summary>The time reckoned, the shortest one seen (0: none yet), in seconds.</summary>
    internal sealed record Time(double Seconds, double Shortest);

    private const double Unknown = 300;
    private const double Over = 1.25;

    private static readonly object Gate = new();
    private static ConcurrentDictionary<int, Time>? _times;
    private static DateTime _saveAt = DateTime.MinValue;

    // Found still cut once it should have grown back: not looked at again before then.
    private static readonly ConcurrentDictionary<long, DateTime> Held = new();

    private static string FilePath => Path.Combine(BotHub.DataDir, "harvest-regrow.json");

    private static ConcurrentDictionary<int, Time> Times()
    {
        lock (Gate)
        {
            if (_times is null)
            {
                _times = new();
                try
                {
                    if (File.Exists(FilePath))
                    {
                        foreach (var (item, time) in JsonSerializer.Deserialize<Dictionary<string, Time>>(File.ReadAllText(FilePath)) ?? [])
                        {
                            if (time is { Seconds: >= 45 and <= 3600 } && int.TryParse(item, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
                            {
                                _times[id] = time;
                            }
                        }
                    }
                }
                catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
                {
                }
            }

            return _times;
        }
    }

    /// <summary>The seconds a resource takes: its own when seen, else what the others of its job take, else five minutes.</summary>
    public static double Of(int item)
    {
        var times = Times();
        if (times.TryGetValue(item, out var time))
        {
            return time.Seconds;
        }

        var job = HarvestBook.OfItem(item)?.Job ?? 0;
        var like = times.Where(t => HarvestBook.OfItem(t.Key)?.Job == job).Select(t => t.Value.Seconds).Order().ToList();
        return like.Count == 0 ? Unknown : like[like.Count / 2];
    }

    /// <summary>Seen grown back (<paramref name="exact"/>: at that very moment, else at most that long after the cut), or still cut.</summary>
    public static void Learn(int item, double seconds, bool exact, bool grown)
    {
        if (item == 0 || (grown && seconds < 45))
        {
            return;
        }

        var times = Times();
        var known = times.GetValueOrDefault(item);
        var (now, shortest) = (Of(item), known?.Shortest ?? 0);
        var next = now;
        if (grown)
        {
            shortest = shortest == 0 ? seconds : Math.Min(shortest, seconds);
            next = exact ? known is null ? seconds : (now * 0.6) + (seconds * 0.4) : seconds < now ? (now * 0.75) + (seconds * 0.25) : now;
        }
        else if (seconds > now)
        {
            next = Math.Max(now, Math.Min((now * 0.75) + (seconds * 1.15 * 0.25), (shortest == 0 ? Unknown : shortest) * Over));
        }

        next = Math.Clamp(next, 45, 3600);
        if (known is not null ? known.Seconds == next && known.Shortest == shortest : !grown && next == now)
        {
            return;
        }

        times[item] = new Time(Math.Round(next, 1), Math.Round(Math.Min(shortest, 3600), 1));
        Save();
    }

    /// <summary>When an element cut then should be ready again.</summary>
    public static DateTime BackAt(long element, int item, DateTime cut)
    {
        var back = cut.AddSeconds(Of(item));
        return Held.TryGetValue(element, out var held) && held > back ? held : back;
    }

    /// <summary>Found still cut: when it should have been back by now, it is left for a quarter of its time.</summary>
    public static void StillCut(long element, int item, DateTime cut, DateTime now)
    {
        if (BackAt(element, item, cut) <= now)
        {
            Held[element] = now.AddSeconds(Of(item) / 4);
        }
    }

    public static void Forget(long element) => Held.TryRemove(element, out _);

    private static void Save()
    {
        lock (Gate)
        {
            if (DateTime.UtcNow < _saveAt)
            {
                return;
            }

            _saveAt = DateTime.UtcNow.AddSeconds(10);
            try
            {
                File.WriteAllText(FilePath + ".new", JsonSerializer.Serialize(_times!.OrderBy(t => t.Key).ToDictionary(t => t.Key.ToString(CultureInfo.InvariantCulture), t => t.Value)));
                File.Move(FilePath + ".new", FilePath, true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }
    }
}
