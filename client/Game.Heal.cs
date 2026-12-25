using System.Text.Json;

namespace SpBot.Client;

/// <summary>
/// The life the characters get back: their heals (engine/data/alea-heals.json, the game's own table) and half of what a steal takes. As in the
/// game, a part of what is lost (10 %) cannot be given back.
/// </summary>
internal sealed partial class Game
{
    /// <summary>SPBOT_ESSAI_SOIN=0: the bot plays without its heals, to compare.</summary>
    private static readonly Dictionary<int, JsonElement> Heals = ReadHeals();

    private readonly Dictionary<long, int> _worn = [];
    private int _healed, _healCasts;

    public string Healing => $"{_healed} PV rendus, {_healCasts} soins lancés, {_leaps} téléportations";

    private static Dictionary<int, JsonElement> ReadHeals()
    {
        var path = (World.Folder ?? World.Source(null)) is { } data ? Path.Combine(data, "alea-heals.json") : string.Empty;
        return !File.Exists(path) ? [] : JsonDocument.Parse(File.ReadAllText(path)).RootElement.EnumerateObject().ToDictionary(s => int.Parse(s.Name), s => s.Value.Clone());
    }

    private void Heal(Fighter hero, Spell spell, int cell, List<object> hits)
    {
        if (!Heals.TryGetValue(spell.Id, out var grades) || !grades.TryGetProperty(spell.Grade.ToString(), out var level))
        {
            return;
        }

        var area = level.GetProperty("area").GetString() ?? "P1";
        var wide = area.Length > 1 && int.TryParse(area[1..].Split(',')[0], out var n) ? n : 0;
        bool Covers(int at)
        {
            var ((ax, ay), (bx, by)) = (World.Point(cell), World.Point(at));
            return at == cell || (area[0] is 'C' or 'X' && World.Far(at, cell) <= wide && (area[0] == 'C' || ax == bx || ay == by));
        }

        foreach (var one in Heroes.Where(h => Covers(h.Cell) && level.GetProperty(h == hero ? "self" : "team").GetBoolean()).ToList())
        {
            var stat = hero.Who!.Stats.GetValueOrDefault(level.GetProperty("el").GetInt32() switch { 2 => 15, 3 => 13, 4 => 14, _ => 10 });
            _healCasts++;
            Restore(hero, one, (int)((level.GetProperty("part").GetDouble() * one.LifeMax / 100) + (level.GetProperty("flat").GetDouble() * (100 + stat) / 100)), spell.Name, hits);
        }
    }

    private void Restore(Fighter from, Fighter to, int amount, string with, List<object>? hits = null)
    {
        var given = Math.Clamp(amount, 0, Math.Max(0, to.LifeMax - _worn.GetValueOrDefault(to.Id) - to.Life));
        if (given == 0 && hits is null)
        {
            return;
        }

        to.Life += given;
        _healed += given;
        Tell("GameActionFightLifePointsGainMessage", ("actionId", 108L), ("sourceId", (double)from.Id), ("targetId", (double)to.Id), ("delta", (long)given));
        Note($"{from.Name} : {with}, {to.Name} récupère {given} PV.", "me");
        hits?.Add(new { id = to.Id, loss = -given, dead = false });
    }

    /// <summary>The part of a spell's hit that is a steal.</summary>
    private static double Stolen(A2B.Relay.SpellLevel level)
    {
        var all = level.Effects.Where(e => e.Element >= 0 && e.HitsEnemies).Select(e => (Steal: e.EffectId is (>= 91 and <= 95) or 2828, Hit: e.Max <= 0 ? e.Min : (e.Min + e.Max) / 2.0)).ToList();
        return all.Sum(e => e.Hit) is var sum and > 0 ? all.Where(e => e.Steal).Sum(e => e.Hit) / sum : 0;
    }
}
