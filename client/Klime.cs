namespace SpBot.Client;

/// <summary>
/// Klime (Salons privés), from the game's data and the fights recorded on 23 and 24 Dec: invulnerable until somebody is thrown against him, which
/// does nothing before he has begun three turns; from his fourth on everybody is Pacifiste, but for who ended its turn on his glyph. What is
/// guessed: the damage of a push that is stopped. He strikes once more each turn up to his usual number, as measured on 24 Dec (200, 616, 907, 1232).
/// </summary>
internal static class Klime
{
    public const int Boss = 3384, Glyph = 3486;
}

internal sealed partial class Game
{
    /// <summary>By how many cells the characters' spells push, on this fight's fighters.</summary>
    private static readonly Dictionary<int, int> Shoves = new() { [32429] = 3, [32459] = 3, [12904] = 3, [18651] = 4, [13826] = 2, [31122] = 2, [30515] = 2, [32531] = 2, [32428] = 2, [12756] = 2 };

    private readonly List<(int Id, int Cell, int Left)> _pelts = [];
    private int _klimeTurns;

    private void KlimePassives()
    {
        _pelts.Clear();
        _klimeTurns = 0;
        if (Here(Klime.Boss) is { } boss)
        {
            Put(boss, boss, 56, -1000);
        }
    }

    private void KlimeActs(Fighter boss)
    {
        _klimeTurns++;
        Put(boss, boss, 56, -1000);
        foreach (var old in _pelts.Where(p => p.Left <= 1).ToList())
        {
            Unmark(boss, old.Id);
        }

        _pelts.RemoveAll(p => p.Left <= 1);
        for (var i = 0; i < _pelts.Count; i++)
        {
            _pelts[i] = _pelts[i] with { Left = _pelts[i].Left - 1 };
        }

        _pelts.Add((++_glyphId, boss.Cell, 2));
        Mark(boss, _glyphId, Klime.Glyph, [boss.Cell]);
        foreach (var hero in Heroes.ToList())
        {
            Take(hero, 218);
            if (_klimeTurns >= 4 && !Has(hero, 152))
            {
                Put(boss, hero, 218, 1);
                _states[(hero.Id, 218)] = _states[(hero.Id, 218)] with { Turns = 2 };
                Note($"{hero.Name} devient Pacifiste.", "bad");
            }
        }

        foreach (var hero in Heroes.Where(h => Lines(h.Cell, boss.Cell) && World.Far(h.Cell, boss.Cell) is > 1 and <= 7).OrderBy(_ => _dice.Next()).Take(2).ToList())
        {
            Drag(boss, hero, 6);
        }
    }

    private void KlimeEnds(long who)
    {
        if (Here(Klime.Boss) is { } boss && Heroes.FirstOrDefault(h => h.Id == who) is { } hero && _pelts.Any(p => p.Cell == hero.Cell))
        {
            Put(boss, hero, 152, 1);
            Note($"{hero.Name} finit sur le glyphe de Klime : Peau lisse.", "good");
        }
    }

    /// <summary>A push in this fight: stopped before its end, it hurts who is pushed and whom it is thrown against.</summary>
    private void Shoved(Fighter hero, Fighter hit, int by)
    {
        var from = hit.Cell;
        var ((ax, ay), (bx, by2)) = (World.Point(hero.Cell), World.Point(from));
        if (ax != bx && ay != by2)
        {
            return;
        }

        Pushed(hero, hit, by);
        var left = by - World.Far(from, hit.Cell);
        var (ex, ey) = World.Point(hit.Cell);
        if (left <= 0 || !hit.Alive)
        {
            return;
        }

        Hurt(hero, hit, 60 * left, "poussée arrêtée");
        if (World.CellAt(ex + Math.Sign(bx - ax), ey + Math.Sign(by2 - ay)) is >= 0 and var next && On(next) is { } wall && wall.Kind?.Id == Klime.Boss)
        {
            if (_klimeTurns >= 3 && Has(wall, 56))
            {
                Take(wall, 56);
                Note($"{hit.Name} est jeté contre Klime : il peut être blessé.", "good");
            }
            else
            {
                Note($"{hit.Name} est jeté contre Klime : trop tôt, rien ne change.", "bad");
            }
        }
    }
}
