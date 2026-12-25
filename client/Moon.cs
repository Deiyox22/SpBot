using static SpBot.Client.Link;

namespace SpBot.Client;

/// <summary>
/// Moon's own rules, as the game's data describe them and as the recorded fights show them (20 and 21 Dec): 200 % resistances; its Darkli Moon,
/// invulnerable, swaps places with whoever hits it and puts down a totem each turn, whose glyph lies where Darkli Moon ended that turn.
/// A totem hit in its own element loses nothing and comes in line to the attacker; on its glyph it takes 200 % off Moon in that element.
/// Any other element kills it.
/// </summary>
internal static class Moon
{
    public const int Boss = 226, Shade = 225;

    /// <summary>Each totem: its element, the spell of its glyph (seen in the server's messages) and the effect that lowers Moon's resistance.</summary>
    public static readonly Dictionary<int, (int Element, int Mark, int Effect)> Totems = new() { [2815] = (2, 6163, 218), [2816] = (3, 6167, 216), [2817] = (4, 6166, 217), [2818] = (1, 6165, 215) };

    public static int[]? Resists(int kind) => kind is Boss or Gourlo.Boss ? [200, 200, 200, 200, 200] : kind == Turning.Kimbo ? [400, 400, 400, 400, 400]
        : Totems.TryGetValue(kind, out var totem) ? [.. Enumerable.Range(0, 5).Select(i => i == World.Slot(totem.Element) ? 100 : 0)] : null;
}

internal sealed partial class Game
{
    private sealed record Glyph(int Id, long Totem, int Kind, int Cell);

    private readonly List<Glyph> _glyphs = [];
    private readonly Dictionary<long, long> _opened = [];
    private int _nextTotem, _glyphId;
    private long _uid = 9000;

    private Fighter? MoonHere => _fighters.FirstOrDefault(f => f.Alive && f.Kind?.Id == Moon.Boss);

    /// <summary>What Moon's side does at the start of its turn, before its blows.</summary>
    private void MoonActs(Fighter foe)
    {
        if (foe.Kind!.Id == Moon.Boss && _fighters.All(f => !f.Alive || f.Kind?.Id != Moon.Shade))
        {
            Summon(foe, Moon.Shade, 13720 * foe.LifeMax / 19650);
        }
        else if (foe.Kind.Id == Moon.Shade && MoonHere is { } boss)
        {
            int[] order = [2818, 2817, 2815, 2816];
            var totem = Summon(foe, order[_nextTotem++ % 4], 1850 * boss.LifeMax / 19650);
            var hero = Heroes.OrderBy(_ => _dice.Next()).First();
            Swap(foe, hero, 920);
            if (totem is not null)
            {
                PutGlyph(totem, foe.Cell);
            }
        }
    }

    private Fighter? Summon(Fighter by, int kindId, int life)
    {
        var spot = Enumerable.Range(0, World.Cells).Where(c => _floor[c] && On(c) is null && _glyphs.All(g => g.Cell != c)).OrderBy(c => World.Far(c, by.Cell)).ThenBy(_ => _dice.Next()).FirstOrDefault(-1);
        if (spot < 0)
        {
            return null;
        }

        var kind = World.KindOf(kindId);
        var born = new Fighter { Id = _fighters.Min(f => f.Id) - 1, Name = kind.Name, Kind = kind, Cell = spot, Life = life, LifeMax = life, Resists = [.. kind.Resists], Summoner = by.Id };
        _fighters.Insert(_fighters.IndexOf(by) + 1, born);
        Tell("GameActionFightSummonMessage", ("actionId", 181L), ("sourceId", (double)by.Id), ("summons", new List<object?> { Picture(born) }));
        Tell("GameFightShowFighterMessage", ("informations", Picture(born)));
        Note($"{by.Name} fait venir {kind.Name}.", "foe");
        Show("summon");
        return born;
    }

    private void PutGlyph(Fighter totem, int cell)
    {
        var glyph = new Glyph(++_glyphId, totem.Id, totem.Kind!.Id, cell);
        _glyphs.Add(glyph);
        Tell("GameActionFightMarkCellsMessage", ("actionId", 0L), ("sourceId", (double)totem.Id), ("mark", Obj(("markAuthorId", (double)totem.Id), ("markTeamId", 1L), ("markSpellId", (long)Moon.Totems[totem.Kind.Id].Mark), ("markSpellLevel", 4L),
            ("markId", (long)glyph.Id), ("markType", 1L), ("markimpactCell", (long)cell), ("cells", new List<object?> { Obj(("cellId", (long)cell), ("zoneSize", 0L), ("cellColor", 0L), ("cellsType", 0L)) }), ("active", true))));
        Show("glyph");
        Settle(null);
    }

    private void Swap(Fighter one, Fighter other, int spell)
    {
        (one.Cell, other.Cell) = (other.Cell, one.Cell);
        _ = spell;
        Tell("GameActionFightExchangePositionsMessage", ("actionId", 0L), ("sourceId", (double)other.Id), ("targetId", (double)one.Id), ("casterCellId", (long)other.Cell), ("targetCellId", (long)one.Cell));
        Note($"{one.Name} et {other.Name} échangent leurs places.", "foe");
        Show("swap");
        Settle(one);
    }

    /// <summary>A totem hit in its own element: it comes in a straight line to who hit it, as far as nothing is in the way.</summary>
    private void Drawn(Fighter totem, Fighter to)
    {
        var ((ax, ay), (bx, by)) = (World.Point(totem.Cell), World.Point(to.Cell));
        if ((ax != bx && ay != by) || totem.Cell == to.Cell)
        {
            Note($"{totem.Name} touché dans son élément, mais pas en ligne : il ne bouge pas.", "info");
            return;
        }

        var (sx, sy) = (Math.Sign(bx - ax), Math.Sign(by - ay));
        var from = totem.Cell;
        while (World.CellAt(ax + sx, ay + sy) is >= 0 and var next && _floor[next] && On(next) is null)
        {
            (ax, ay, totem.Cell) = (ax + sx, ay + sy, next);
        }

        if (from != totem.Cell)
        {
            Tell("GameActionFightSlideMessage", ("actionId", 6L), ("sourceId", (double)to.Id), ("targetId", (double)totem.Id), ("startCellId", (long)from), ("endCellId", (long)totem.Cell));
            Note($"{totem.Name} est attiré par {to.Name}.", "me");
            Show("slide");
            Settle(totem);
        }
    }

    /// <summary>After any move or death: which totems stand on their glyph, and whether Darkli Moon has just come onto one.</summary>
    private void Settle(Fighter? moved)
    {
        if (moved?.Kind?.Id == Moon.Shade && moved.Alive && _glyphs.Any(g => g.Cell == moved.Cell))
        {
            Note("Darkli Moon entre dans un glyphe : elle tombe, et ses totems avec elle.", "good");
            foreach (var gone in _fighters.Where(f => f.Alive && (f == moved || Moon.Totems.ContainsKey(f.Kind?.Id ?? 0))).ToList())
            {
                Fall(gone, moved);
            }
        }

        foreach (var glyph in _glyphs.Where(g => _fighters.All(f => f.Id != g.Totem || !f.Alive)).ToList())
        {
            _glyphs.Remove(glyph);
            Tell("GameActionFightUnmarkCellsMessage", ("actionId", 0L), ("sourceId", (double)glyph.Totem), ("markId", (long)glyph.Id), ("active", false));
        }

        if (MoonHere is not { } boss)
        {
            return;
        }

        foreach (var totem in _fighters.Where(f => Moon.Totems.ContainsKey(f.Kind?.Id ?? 0)))
        {
            var (element, _, effect) = Moon.Totems[totem.Kind!.Id];
            var on = totem.Alive && _glyphs.Any(g => g.Kind == totem.Kind.Id && g.Cell == totem.Cell);
            if (on && !_opened.ContainsKey(totem.Id))
            {
                _opened[totem.Id] = ++_uid;
                boss.Resists[World.Slot(element)] -= 200;
                Tell("GameActionFightDispellableEffectMessage", ("actionId", (long)effect), ("sourceId", (double)totem.Id), ("effect", Obj(("$type", "FightTemporaryBoostEffect"), ("uid", _uid), ("targetId", (double)boss.Id),
                    ("turnDuration", -1000L), ("dispelable", 2L), ("spellId", 0L), ("effectId", (long)effect), ("parentBoostUid", 0L), ("delta", 200L))));
                Note($"{totem.Name} est sur son glyphe : Moon peut être blessé.", "good");
                Show("opened");
            }
            else if (!on && _opened.Remove(totem.Id, out var uid))
            {
                boss.Resists[World.Slot(element)] += 200;
                Tell("GameActionFightDispellEffectMessage", ("actionId", 951L), ("sourceId", (double)totem.Id), ("targetId", (double)boss.Id), ("verboseCast", true), ("boostUID", uid));
                Note($"{totem.Name} n'est plus sur son glyphe : Moon est de nouveau protégé.", "bad");
            }
        }
    }

    private void Fall(Fighter who, Fighter by)
    {
        who.Life = 0;
        Tell("GameActionFightDeathMessage", ("sourceId", (double)by.Id), ("targetId", (double)who.Id));
    }
}
