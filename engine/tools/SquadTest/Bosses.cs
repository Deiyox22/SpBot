#if !BASELINE
using A2B.Protocol;
using A2B.Relay;

/// <summary>
/// Bosses that cannot simply be hit (21 Dec, guides of Dofus pour les Noobs and the game's data): Moon's totems, L'Éternel Conflit's charges,
/// Nileza's deadly neighbours, and a fight that gets nowhere. The server here is made up: it follows what those say.
/// </summary>
internal static class Bosses
{
    private const long Me = 7101, Friend = 7102;

    public static async Task RunAsync(Action<string, bool> check, Func<Func<bool>, double, Task<bool>> until, SchemaDecoder schemas, MapStore maps, string data, string only = "")
    {
        const long farm = 109576705;
        WaveFight.ChooseGround(maps, farm);
        var floor = maps.Walkable(farm, true)!;
        var start = WaveFight.Ground.Mine[0];

        // Cells of a line from the character: the totem at 5, its glyph beside the character.
        var (x, y) = Pathfinder.Coords(start);
        var line = new[] { (1, 1), (1, -1), (-1, 1), (-1, -1) }
            .Select(d => Enumerable.Range(1, 5).Select(n => Pathfinder.CellAt(x + (d.Item1 * n), y + (d.Item2 * n))).ToArray()).First(l => l.All(c => c >= 0 && floor[c]));
        var free = Enumerable.Range(0, 560).Where(c => floor[c] && c != start && !line.Contains(c)).OrderBy(c => Pathfinder.MapDistance(c, start)).ToList();
        int At(int distance, int skip = 0) => free.Where(c => Pathfinder.MapDistance(c, start) == distance).Skip(skip).First();

        // Each fight stands alone: "bosses moon", "bosses conflit"... can run at the same time, each on its own copy of the data.
        foreach (var (name, fight) in new (string, Func<Task>)[] { ("moon", () => MoonAsync(true)), ("stalled", () => MoonAsync(false)), ("conflit", ConflitAsync), ("nileza", NilezaAsync), ("gourlo", GourloAsync), ("rasboul", RasboulAsync), ("obsi", ObsiAsync), ("doll", DollAsync), ("shut", ShutAsync), ("flea", FleaAsync), ("summons", SummonsAsync), ("counted", CountedAsync), ("souls", SoulsAsync), ("double", DoubleAsync) })
        {
            if (only.Length == 0 || only == name)
            {
                await fight();
            }
        }

        async Task MoonAsync(bool glyph)
        {
            var label = glyph ? "Moon, glyph in reach: " : "Moon, no glyph: ";
            var f = new Fight(this_: label, floor, start) { Kinds = { [-1] = 226, [-2] = 2815, [-3] = 2816 }, Cells = { [-1] = At(4), [-2] = line[4], [-3] = At(6) }, Life = { [-1] = 19650, [-2] = 1850, [-3] = 1850 } };
            var (moonHits, vain, totems, pulled) = (0, 0, 0, false);
            f.OnHit = (target, cell) =>
            {
                if (target == -2 && glyph)
                {
                    pulled = true;
                    f.Cells[-2] = line[0];
                    f.Say("GameActionFightSlideMessage", ("actionId", 6L), ("sourceId", (double)Me), ("targetId", -2d), ("startCellId", (long)line[4]), ("endCellId", (long)line[0]));
                    f.Boost(-1, 218, 200, 5);
                }
                else if (target < -1)
                {
                    totems++;
                }
                else if (pulled)
                {
                    moonHits++;
                    f.Hurt(-1, 2000);
                }
                else
                {
                    vain++;
                }
            };
            await f.PlayAsync(schemas, maps, data, until, () =>
            {
                if (glyph)
                {
                    f.Say("GameActionFightMarkCellsMessage", ("actionId", 0L), ("sourceId", -2d), ("mark", Hero.Obj(("markAuthorId", -2d), ("markTeamId", 1L), ("markSpellId", 294L), ("markSpellLevel", 1L), ("markId", 1L), ("markType", 1L), ("markimpactCell", (long)line[0]),
                        ("cells", new List<object?> { Hero.Obj(("cellId", (long)line[0]), ("zoneSize", 0L), ("cellColor", 0L), ("cellsType", 0L)) }), ("active", true))));
                }
            }, glyph ? 3 : 25);
            check(label + "no totem is hit for its life", totems == 0);
            if (glyph)
            {
                check(label + $"the fire totem is drawn onto its glyph, then Moon is hit ({moonHits})", pulled && moonHits > 0 && vain == 0);
            }
            else
            {
                check(label + $"the bot leaves a fight that gets nowhere (round {f.Round}, {vain} hits for nothing)", f.Left && f.Round <= 16);
            }

            f.Done(check, data);
        }

        // A cell with one or two ways out, and what lies beyond them.
        (int Corner, int[] Ways) Corner()
        {
            int[] Next(int c)
            {
                var (cx, cy) = Pathfinder.Coords(c);
                return [.. Pathfinder.FightSteps.Select(s => Pathfinder.CellAt(cx + s.Item1, cy + s.Item2)).Where(n => n >= 0 && floor[n])];
            }

            return Enumerable.Range(0, 560).Where(c => floor[c]).Select(c => (c, Next(c))).Where(c => c.Item2.Length == 2 && c.Item2.All(n => Next(n).Length >= 3)).First();
        }

        async Task ShutAsync()
        {
            // Two monsters no blow hurts close the corner; the one that can be hurt is out of sight and of reach behind them.
            const string label = "Shut in: ";
            var (corner, ways) = Corner();
            var far = Enumerable.Range(0, 560).Where(c => floor[c]).OrderByDescending(c => Pathfinder.MapDistance(c, corner)).First(c => Pathfinder.MapDistance(c, corner) <= 21);
            var f = new Fight(label, floor, corner) { Kinds = { [-1] = 101, [-2] = 101, [-3] = 101 }, Cells = { [-1] = ways[0], [-2] = ways[1], [-3] = far }, Life = { [-1] = 900, [-2] = 900, [-3] = 900 }, More = [12810] };
            var hits = 0;
            f.OnHit = (target, cell) => hits += target == -3 ? 1 : 0;
            await f.PlayAsync(schemas, maps, data, until, () =>
            {
                f.State(-1, -1, 56, 71);
                f.State(-2, -2, 56, 72);
            }, 2);
            check(label + $"throws who closes the corner ({string.Join(" ", f.Thrown)}) and walks out (from {corner} to {f.Mine})", f.Thrown.Count is 1 or 2 && f.Mine != corner);
            f.Done(check, data);
        }

        async Task FleaAsync()
        {
            // 24 Dec, 15:19: Deixa in a corner, a flea and the Pounicheur beside her, the flea to strike beyond them.
            const string label = "Pounicheur: ";
            var (corner, ways) = Corner();
            var (wx, wy) = Pathfinder.Coords(ways[0]);
            var behind = Pathfinder.FightSteps.Select(s => Pathfinder.CellAt(wx + s.Item1, wy + s.Item2)).Where(n => n >= 0 && n != corner && floor[n] && Pathfinder.MapDistance(n, corner) == 2).ToArray();
            var f = new Fight(label, floor, corner) { Kinds = { [-1] = 4278, [-2] = 4279, [-3] = 4280, [-4] = 4281 }, Life = { [-1] = 9000, [-2] = 9000, [-3] = 9000, [-4] = 9000 }, More = [12810],
                Cells = { [-1] = ways[1], [-2] = ways[0], [-3] = behind[0], [-4] = At(9) } };
            int[] now = [0, 1, 0];
            var (blows, open, shared, uid) = (new List<long>(), 0, 0, 300L);
            var worn = new long[3];
            void Wear(int[] to)
            {
                for (var i = 0; i < 3; i++)
                {
                    if (worn[i] > 0)
                    {
                        f.Unstate(-2 - i, worn[i]);
                    }

                    f.State(-1, -2 - i, 334 + to[i], worn[i] = ++uid);
                }

                now = to;
                if (to.Distinct().Count() == 1)
                {
                    f.State(-1, -1, 340, ++uid);
                }
            }

            f.OnHit = (target, cell) =>
            {
                if (target == -1)
                {
                    open += now.Distinct().Count() == 1 ? 1 : 0;
                    shared += now.Distinct().Count() == 1 ? 0 : 1;
                }
                else if (Pathfinder.MapDistance(f.Mine, cell) == 1)
                {
                    blows.Add(target);
                    Wear([.. now.Select((m, i) => (m + (i == -2 - target ? 1 : 2)) % 3)]);
                }
            };
            // The one flea to strike is the second: out of reach from the corner.
            await f.PlayAsync(schemas, maps, data, until, () => Wear([0, 1, 0]), 1);
            check(label + $"makes way ({string.Join(" ", f.Thrown)}), strikes the flea in melee ({string.Join(",", blows)}), then him ({open})", f.Thrown.Count > 0 && blows.SequenceEqual([-3L]) && open > 0 && shared == 0);
            f.Done(check, data);
        }

        async Task DollAsync()
        {
            // Nothing hurts the doll; it eats the summons beside it, and blows up at the turn after the third (four in the game, two characters).
            const string label = "Poupee affamee: ";
            var f = new Fight(label, floor, start) { Kinds = { [-1] = 676 }, Cells = { [-1] = At(5) }, Life = { [-1] = 2200 }, More = [370, 373, 367] };
            var (vain, beside, eaten) = (0, 0, 0);
            f.OnHit = (target, cell) => vain++;
            f.OnFree = (spell, cell, target) =>
            {
                if (spell is not (370 or 373 or 367))
                {
                    return false;
                }

                beside += target == 0 && f.Cells.TryGetValue(-1, out var at) && Pathfinder.MapDistance(at, cell) == 1 ? 1 : 0;
                return true;
            };
            f.AfterTurn = round =>
            {
                if (eaten >= 3)
                {
                    f.Kill(-1);
                }

                eaten = beside;
                return Task.CompletedTask;
            };
            await f.PlayAsync(schemas, maps, data, until, () => { }, 6);
            check(label + $"three summons beside it ({beside}), dead at round {f.Round}, struck in vain {vain} time(s)", !f.Left && beside >= 3 && !f.Cells.ContainsKey(-1) && vain <= 4);
            f.Done(check, data);
        }

        async Task ObsiAsync()
        {
            // Vapor (13826) pushes the character two cells away from its centre: it must meet the boss before the second one.
            const string label = "Obsidiantre: ";
            var f = new Fight(label, floor, start) { Kinds = { [-1] = 2924 }, Cells = { [-1] = line[3] }, Life = { [-1] = 10000 }, More = [13826] };
            var (hits, vain, opened, badly) = (0, 0, 0, 0);
            f.OnHit = (target, cell) =>
            {
                hits += opened > 0 ? 1 : 0;
                vain += opened > 0 ? 0 : 1;
            };
            f.OnFree = (spell, cell, target) =>
            {
                if (spell != 13826 || opened > 0)
                {
                    return false;
                }

                var ((mx, my), (cx, cy), (bx, by)) = (Pathfinder.Coords(f.Mine), Pathfinder.Coords(cell), Pathfinder.Coords(f.Cells[-1]));
                var (sx, sy) = (Math.Sign(mx - cx), Math.Sign(my - cy));
                var far = Pathfinder.MapDistance(f.Mine, f.Cells[-1]);
                var good = Math.Abs(mx - cx) == Math.Abs(my - cy) && Pathfinder.MapDistance(f.Mine, cell) is 1 or 2 && far <= 2 && (bx, by) == (mx + (sx * far), my + (sy * far)) && Pathfinder.MapDistance(cell, f.Cells[-1]) > 2;
                badly += good ? 0 : 1;
                if (good)
                {
                    opened++;
                    f.Unstate(-1, 71);
                }

                return true;
            };
            await f.PlayAsync(schemas, maps, data, until, () => f.State(-1, -1, 56, 71), 3);
            check(label + $"throws itself against him ({opened}, wrongly {badly}), then hits ({hits}, in vain {vain})", opened == 1 && badly == 0 && hits > 0 && vain == 0);
            f.Done(check, data);
        }

        async Task RasboulAsync()
        {
            // Round by round as in the fight the player won: 8 AP, 2 more for 4 turns at each cast that takes AP, Hololole at 14 (once in 5 rounds).
            const string label = "Rasboul: ";
            var f = new Fight(label, floor, start) { Kinds = { [-1] = 1071 }, Cells = { [-1] = line[3] }, Life = { [-1] = 9000 }, More = [32439] };
            List<int> fed = [], spent = [], hurts = [];
            var (fire, outside, life) = (200, 0, 9000);
            f.OnHit = (target, cell) =>
            {
                if (target != -1)
                {
                    return;
                }

                var arrow = f.Casts[^1].Spell == 32439;
                var open = spent.Count > 0 && f.Round - spent[^1] is 1 or 2;
                if (arrow && f.Round >= 2)
                {
                    fed.Add(f.Round);
                }

                if (arrow || !open)
                {
                    outside += arrow ? 0 : 1;
                    fire += open ? 50 : 0;
                    return;
                }

                var loss = Math.Max(0, (100 - fire) * 40);
                hurts.Add(loss);
                fire -= 50;
                f.Boost(-1, 218, 50, 2);
                foreach (var other in (long[])[210, 211, 212])
                {
                    f.Boost(-1, other, 50, 2);
                }

                if (loss > 0)
                {
                    f.Hurt(-1, loss);
                    if ((life -= loss) <= 0)
                    {
                        f.Kill(-1);
                    }
                }
            };
            f.AfterTurn = round =>
            {
                fire = 200;
                if (8 + (2 * fed.Count(r => r > round - 4)) >= 14 && (spent.Count == 0 || round - spent[^1] >= 5))
                {
                    spent.Add(round);
                    f.Say("GameActionFightPointsVariationMessage", ("sourceId", -1d), ("targetId", -1d), ("delta", -14L), ("actionId", 102L));
                }

                return Task.CompletedTask;
            };
            await f.PlayAsync(schemas, maps, data, until, () => { }, 14);
            check(label + $"gives him AP at rounds {string.Join(",", fed)}, opened at {string.Join(",", spent)}", !f.Left && fed.Take(3).SequenceEqual([2, 3, 4]) && spent.FirstOrDefault() == 4);
            check(label + $"then hits in one element ({string.Join(",", hurts)}), never before ({outside})", outside == 0 && hurts.Take(4).SequenceEqual([0, 0, 0, 2000]) && life < 9000);
            f.Done(check, data);
        }

        async Task GourloAsync()
        {
            const string label = "Gourlo: ";
            var f = new Fight(label, floor, start) { Kinds = { [-1] = 1051, [-2] = 1080 }, Cells = { [-1] = At(5), [-2] = At(6) }, Life = { [-1] = 20000, [-2] = 1000 } };
            var (hits, barrel) = (0, 0);
            f.OnHit = (target, cell) =>
            {
                if (target == -1 && f.Round >= 6)
                {
                    hits++;
                    f.Hurt(-1, 1500);
                }
                else if (target == -2)
                {
                    barrel++;
                }
            };
            f.OnTurn = () =>
            {
                if (f.Round == 6)
                {
                    f.Boost(-1, 218, 200, 3);
                }
            };
            await f.PlayAsync(schemas, maps, data, until, () => { }, 7);
            check(label + $"the bot waits for its barrel, spares it ({barrel}), then hits ({hits})", !f.Left && barrel == 0 && hits > 0);
            f.Done(check, data);
        }

        async Task SummonsAsync()
        {
            const string label = "Boss behind its summons: ";
            var f = new Fight(label, floor, start) { Kinds = { [-1] = 226 }, Cells = { [-1] = At(5) }, Life = { [-1] = 19650 } };
            f.OnHit = (target, cell) =>
            {
                if (target < -1)
                {
                    f.Hurt(target, 500);
                    f.Kill(target);
                }
            };
            f.OnTurn = () => f.Summon(-10 - f.Round, 31, At(4), 500);
            await f.PlayAsync(schemas, maps, data, until, () => { }, 25);
            check(label + $"killing summons is no progress: left at round {f.Round} ({f.Hits} hits)", f.Left && f.Round is >= 14 and <= 18 && f.Hits >= 10);
            f.Done(check, data);
        }

        async Task CountedAsync()
        {
            // It is shown with less life than it has: counted dead, it still stands and must be hit until it falls.
            const string label = "Counted dead: ";
            var f = new Fight(label, floor, start) { Kinds = { [-1] = 31 }, Cells = { [-1] = At(5) }, Life = { [-1] = 600 } };
            var hits = 0;
            f.OnHit = (target, cell) =>
            {
                hits++;
                f.Hurt(-1, 700);
                if (hits == 9)
                {
                    f.Kill(-1);
                }
            };
            await f.PlayAsync(schemas, maps, data, until, () => { }, 4);
            check(label + $"hit until it falls ({hits} hits)", hits == 9);
            f.Done(check, data);
        }

        async Task ConflitAsync()
        {
            const string label = "Conflit at its floor: ";
            var f = new Fight(label, floor, start) { Kinds = { [-1] = 6792, [-2] = 6793, [-3] = 6794 }, Cells = { [-1] = At(5), [-2] = At(3), [-3] = At(2) }, Life = { [-1] = 46500, [-2] = 9100, [-3] = 9100 } };
            var (rabbit, imp, wrong, open, bossHits, vain) = (0, 0, 0, false, 0, 0);
            f.OnHit = (target, cell) =>
            {
                var melee = Pathfinder.MapDistance(f.Mine, cell) <= 1;
                if (target == -1)
                {
                    if (open)
                    {
                        bossHits++;
                        f.Hurt(-1, 3000);
                    }
                    else
                    {
                        vain++;
                    }

                    return;
                }

                if ((target == -2 && melee) || (target == -3 && !melee))
                {
                    wrong++;
                    return;
                }

                var count = target == -2 ? ++rabbit : ++imp;
                if (count == 10)
                {
                    f.State(target, -1, target == -2 ? 2618 : 2629, 50 + target);
                }
            };
            f.OnTurn = () =>
            {
                if (!open && rabbit >= 10 && imp >= 10)
                {
                    open = true;
                    f.Unstate(-1, 11);
                    f.Unstate(-1, 12);
                    f.Kill(-2);
                    f.Kill(-3);
                }
            };
            await f.PlayAsync(schemas, maps, data, until, () =>
            {
                f.State(-2, -2, 2608, 1);
                f.State(-3, -3, 2619, 2);
                f.State(-2, -1, 2608, 11);
                f.State(-3, -1, 2619, 12);
                f.Hurt(-1, 37200);
            }, 14);
            check(label + $"ten charges of each, none killed ({rabbit} at range, {imp} in melee, {wrong} wrong, {vain} on the boss for nothing)", rabbit >= 10 && imp >= 10 && wrong == 0 && vain == 0);
            check(label + $"then the boss is hit ({bossHits})", bossHits > 0);
            f.Done(check, data);
        }

        // Reine Amirukam and Roi Imagami, 23 Dec: invulnerable for 5 turns, until the double given to the player kills itself.
        async Task DoubleAsync()
        {
            foreach (var (label, boss, copy, hit, end, other) in new[] { ("Reine Amirukam: ", 6478L, 6490L, 18878L, 29314L, false), ("Roi Imagami, another monster near: ", 6472L, 6496L, 18877L, 29313L, true) })
            {
                var f = new Fight(label, floor, start) { Kinds = { [-1] = boss }, Cells = { [-1] = At(6) }, Life = { [-1] = 900000 } };
                if (other)
                {
                    (f.Kinds[-2], f.Cells[-2], f.Life[-2]) = (31, At(5), 900000);
                }

                var (shut, vain, after, strays) = (true, 0, 0, 0);
                var doubleCasts = new List<(long Spell, int Cell)>();
                var at = -1;
                f.OnHit = (target, _) =>
                {
                    if (target != -1)
                    {
                        f.Hurt(target, 500);
                    }
                    else if (shut)
                    {
                        vain++;
                    }
                    else
                    {
                        after++;
                        f.Hurt(-1, 500);
                    }
                };
                f.OnDouble = (spell, cell) =>
                {
                    doubleCasts.Add((spell, cell));
                    if (spell == end && cell == at)
                    {
                        shut = false;
                        f.Unstate(-1, 71);
                        f.Kill(-60);
                        return true;
                    }

                    return false;
                };
                f.OnStray = () => strays++;
                f.AfterTurn = async round =>
                {
                    if (round == 1)
                    {
                        at = Enumerable.Range(0, 560).First(c => floor[c] && c != f.Mine && !f.Cells.ContainsValue(c) && Pathfinder.MapDistance(c, f.Cells[other ? -2 : -1]) == 2);
                        f.Double(-60, copy, at);
                        await f.DoubleTurnAsync(-60, until, [hit, end, 18956L, 18959L]);
                    }
                };
                await f.PlayAsync(schemas, maps, data, until, () => f.State(-1, -1, 56, 71), 3);
                var told = string.Join(' ', doubleCasts.Select(c => c.Spell));
                check(label + $"the double ends with its own death, on its cell ({told})", doubleCasts.Count > 0 && doubleCasts[^1] == (end, at) && doubleCasts.Count(c => c.Spell == end) == 1);
                check(label + "it hits the other monster first, never the invulnerable boss", doubleCasts.Count(c => c.Spell == hit) is var n && (other ? n is 1 or 2 && doubleCasts[0].Cell == f.Cells[-2] : n == 0));
                check(label + "no turn ended once it is gone", strays == 0);
                check(label + $"then the boss is hit ({after}), and never before ({vain})", after > 0 && vain == 0);
                f.Done(check, data);
            }
        }

        // RetroZia, 22 Dec: the server never says a fight holds a boss; the capture and the chest go by the monsters' kind.
        async Task SoulsAsync()
        {
            foreach (var (label, kind, zia, on, capture, chest) in new[] { ("Zia boss: ", 252L, true, true, 2, 1), ("Zia, no boss: ", 31L, true, true, 0, 0), ("Zia boss, switched off: ", 252L, true, false, 0, 0), ("Alea boss: ", 252L, false, true, 0, 0) })
            {
                var f = new Fight(label, floor, start) { Zia = zia, Kinds = { [-1] = kind }, Cells = { [-1] = At(6) }, Life = { [-1] = 900000 }, More = [413, 7516], Set = s => (s.BossCapture, s.BossChest) = (on, on) };
                f.OnHit = (target, _) => f.Hurt(target, 500);
                await f.PlayAsync(schemas, maps, data, until, () => { }, 8);
                var souls = f.Casts.Where(c => c.Spell == 413).ToList();
                var chests = f.Casts.Where(c => c.Spell == 7516).ToList();
                check(label + $"captures in rounds {string.Join(' ', souls.Select(c => c.Round))}, chests in rounds {string.Join(' ', chests.Select(c => c.Round))}", souls.Count == capture && chests.Count == chest);
                check(label + "both in the first turn", capture == 0 || (souls[0].Round == 1 && chests[0].Round == 1 && chests[0].Cell != start && floor[chests[0].Cell]));
                check(label + $"it is hit all the same ({f.Hits})", f.Hits > 0);
                f.Done(check, data);
            }
        }

        async Task NilezaAsync()
        {
            const string label = "Nileza: ";
            var f = new Fight(label, floor, start) { Kinds = { [-1] = 3397 }, Cells = { [-1] = At(5) }, Life = { [-1] = 60000 }, Ally = At(1) };
            var close = 0;
            f.OnHit = (target, cell) =>
            {
                if (Pathfinder.MapDistance(f.Mine, cell) <= 2 || Pathfinder.MapDistance(f.Mine, f.Ally) <= 2)
                {
                    close++;
                }

                f.Hurt(-1, 1500);
            };
            await f.PlayAsync(schemas, maps, data, until, () => { }, 3);
            check(label + $"no turn ends beside the ally ({string.Join(' ', f.Ends.Select(e => Pathfinder.MapDistance(e, f.Ally)))})", f.Ends.Count == 3 && f.Ends.All(e => Pathfinder.MapDistance(e, f.Ally) > 1));
            check(label + $"it is hit ({f.Hits}), never where its reflection reaches the team ({close})", f.Hits > 0 && close == 0);
            f.Done(check, data);
        }
    }

    private sealed class Fight(string this_, bool[] floor, int start)
    {
        private Hero _hero = null!;
        private long _uid = 1000;
        private bool _over;

        public Dictionary<long, long> Kinds { get; } = [];
        public Dictionary<long, int> Cells { get; } = [];
        public Dictionary<long, long> Life { get; } = [];
        public List<int> Ends { get; } = [];
        public int Ally { get; init; } = -1;
        public Func<long, int, bool> OnDouble { get; set; } = (_, _) => false;
        public Action OnStray { get; set; } = () => { };
        public Func<int, Task> AfterTurn { get; set; } = _ => Task.CompletedTask;
        private long _double;
        public bool Zia { get; init; }
        public int[] More { get; init; } = [];
        public Action<BotHub.SettingsData> Set { get; init; } = _ => { };
        public List<(int Spell, int Cell, int Round)> Casts { get; } = [];
        public int Mine { get; private set; } = start;
        public int Round { get; private set; }
        public int Hits { get; private set; }
        public bool Left { get; private set; }
        public Action<long, int> OnHit { get; set; } = (_, _) => { };
        public Action OnTurn { get; set; } = () => { };
        public Func<long, int, long, bool> OnFree { get; set; } = (_, _, _) => false;
        public List<(long Who, int To)> Thrown { get; } = [];
        private long _lift;

        public void Say(string name, params (string Key, object? Value)[] fields) => _hero.Gets(name, fields);

        public void Hurt(long target, long loss) => Say("GameActionFightLifePointsLostMessage", ("sourceId", (double)Me), ("targetId", (double)target), ("loss", loss), ("permanentDamages", 0L), ("elementId", 2L));

        public void Kill(long target)
        {
            Cells.Remove(target);
            Say("GameActionFightDeathMessage", ("sourceId", (double)Me), ("targetId", (double)target));
        }

        public void Summon(long id, long kind, int cell, long life)
        {
            Cells[id] = cell;
            Say("GameActionFightSummonMessage", ("actionId", 181L), ("sourceId", -1d), ("summons", new List<object?> { Show(id, kind, cell, life) }));
            Say("GameFightShowFighterMessage", ("informations", Show(id, kind, cell, life)));
        }

        public void State(long source, long target, long state, long uid) => Say("GameActionFightDispellableEffectMessage", ("actionId", 950L), ("sourceId", (double)source), ("effect", Hero.Obj(
            ("$type", "FightTemporaryBoostStateEffect"), ("uid", uid), ("targetId", (double)target), ("turnDuration", -1000L), ("dispelable", 2L), ("spellId", 0L), ("effectId", 950L), ("parentBoostUid", 0L), ("delta", state), ("stateId", state))));

        /// <summary>A creature given to the character, as the server gives it: summoned by the character, and never shown apart (24 Dec, 10:53).</summary>
        public void Double(long id, long kind, int cell)
        {
            var shown = Show(id, kind, cell, 3100);
            ((Dictionary<string, object?>)shown["spawnInfo"]!)["teamId"] = 0L;
            Say("GameActionFightSummonMessage", ("actionId", 0L), ("sourceId", (double)Me), ("summons", new List<object?> { shown }));
        }

        public async Task DoubleTurnAsync(long id, Func<Func<bool>, double, Task<bool>> until, long[] spells)
        {
            _double = id;
            Say("GameFightTurnStartMessage", ("id", (double)id), ("waitTime", 300L));
            Say("SlaveSwitchContextMessage", ("masterId", (double)Me), ("slaveId", (double)id), ("slaveTurn", 1L), ("slaveSpells", spells.Select(s => (object?)Hero.Obj(("spellId", s), ("spellLevel", 1L))).ToList()));
            await until(() => _double == 0, 15);
            await Task.Delay(400);
        }

        public void Unstate(long target, long uid) => Say("GameActionFightDispellEffectMessage", ("actionId", 951L), ("sourceId", (double)target), ("targetId", (double)target), ("verboseCast", true), ("boostUID", uid));

        public void Boost(long target, long effect, long delta, long turns) => Say("GameActionFightDispellableEffectMessage", ("actionId", effect), ("sourceId", (double)target), ("effect", Hero.Obj(
            ("$type", "FightTemporaryBoostEffect"), ("uid", ++_uid), ("targetId", (double)target), ("turnDuration", turns), ("dispelable", 2L), ("spellId", 0L), ("effectId", effect), ("parentBoostUid", 0L), ("delta", delta))));

        private static Dictionary<string, object?> Stat(int id, long value) => Hero.Obj(("$type", "CharacterUsableCharacteristicDetailed"), ("characteristicId", (long)id), ("base", value), ("additional", 0L), ("objectsAndMountBonus", 0L), ("alignGiftBonus", 0L), ("contextModif", 0L), ("used", 0L));

        private Dictionary<string, object?> Show(long id, long kind, int cell, long life)
        {
            var shown = Hero.Obj(("$type", id > 0 ? "GameFightCharacterInformations" : "GameFightMonsterInformations"), ("contextualId", (double)id),
                ("disposition", Hero.Obj(("cellId", (long)cell), ("direction", 1L))), ("spawnInfo", Hero.Obj(("teamId", id > 0 ? 0L : 1L), ("alive", true))),
                ("stats", Hero.Obj(("summoned", false), ("summoner", 0d), ("characteristics", Hero.Obj(("characteristics", new List<object?> { Stat(0, life), Stat(1, 12), Stat(23, 6), Stat(15, id > 0 ? 900 : 0) }))))));
            if (id < 0)
            {
                shown["creatureGenericId"] = kind;
            }

            return shown;
        }

        public async Task PlayAsync(SchemaDecoder schemas, MapStore maps, string data, Func<Func<bool>, double, Task<bool>> until, Action opening, int rounds)
        {
            using var stop = new CancellationTokenSource();
            _hero = new Hero(schemas, maps, data, this_, Me, "Chasseur", SpellBook.Load(Path.Combine(data, "alea-spells.json")), zia: Zia);
            var playing = false;
            _hero.Server = (_, name, fields) =>
            {
                switch (name)
                {
                    case "GameActionFightCastRequestMessage" when _double != 0:
                        var (own, on, id) = (Convert.ToInt64(fields["spellId"]), Convert.ToInt32(fields["cellId"]), _double);
                        Say("SequenceStartMessage", ("sequenceType", 1L), ("authorId", (double)id));
                        Say("GameActionFightSpellCastMessage", ("sourceId", (double)id), ("targetId", 0d), ("destinationCellId", (long)on), ("critical", 1L), ("spellId", own), ("spellLevel", 1L));
                        var died = OnDouble(own, on);
                        Say("SequenceEndMessage", ("actionId", 1L), ("authorId", (double)id), ("sequenceType", 1L));
                        if (died)
                        {
                            _double = 0;
                            Say("GameFightTurnEndMessage", ("id", (double)id));
                        }

                        break;
                    case "GameFightTurnFinishMessage" when _double != 0:
                        Say("GameFightTurnEndMessage", ("id", (double)_double));
                        _double = 0;
                        break;
                    case "GameFightTurnFinishMessage" when !playing:
                        OnStray();
                        break;
                    case "GameMapMovementRequestMessage":
                        var keys = (List<object?>)fields["keyMovements"]!;
                        var steps = Pathfinder.MapDistance(Mine, (int)(Convert.ToInt64(keys[^1]) & 4095));
                        Mine = (int)(Convert.ToInt64(keys[^1]) & 4095);
                        Say("GameMapMovementMessage", ("keyMovements", keys), ("actorId", (double)Me));
                        Say("GameActionFightPointsVariationMessage", ("sourceId", (double)Me), ("targetId", (double)Me), ("delta", (long)-steps), ("actionId", 129L));
                        Say("SequenceEndMessage", ("actionId", 1L), ("authorId", (double)Me), ("sequenceType", 5L));
                        break;
                    case "GameActionFightCastRequestMessage":
                        var (spell, cell) = (Convert.ToInt64(fields["spellId"]), Convert.ToInt32(fields["cellId"]));
                        var target = Cells.FirstOrDefault(c => c.Value == cell).Key;
                        Say("SequenceStartMessage", ("sequenceType", 1L), ("authorId", (double)Me));
                        Say("GameActionFightSpellCastMessage", ("sourceId", (double)Me), ("targetId", (double)target), ("destinationCellId", (long)cell), ("critical", 1L), ("spellId", spell), ("spellLevel", 1L));
                        Say("GameActionFightPointsVariationMessage", ("sourceId", (double)Me), ("targetId", (double)Me), ("delta", -3L), ("actionId", 102L));
                        Casts.Add(((int)spell, cell, Round));
                        if (spell == 7516)
                        {
                            var chest = Show(-50, 285, cell, 800);
                            ((Dictionary<string, object?>)chest["spawnInfo"]!)["teamId"] = 0L;
                            Say("GameActionFightSummonMessage", ("actionId", 181L), ("sourceId", (double)Me), ("summons", new List<object?> { chest }));
                            Say("GameFightShowFighterMessage", ("informations", chest));
                        }

                        if (spell == 12810)
                        {
                            // Carried, then thrown.
                            var load = _lift != 0 ? _lift : target;
                            Say(_lift != 0 ? "GameActionFightThrowCharacterMessage" : "GameActionFightCarryCharacterMessage", ("actionId", _lift != 0 ? 51L : 50L), ("sourceId", (double)Me), ("targetId", (double)load), ("cellId", (long)(_lift != 0 ? cell : Mine)));
                            Cells[load] = _lift != 0 ? cell : Mine;
                            if (_lift != 0)
                            {
                                Thrown.Add((load, cell));
                            }

                            _lift = _lift != 0 ? 0 : load;
                        }
                        else if (OnFree(spell, cell, target))
                        {
                        }
                        else if (target != 0)
                        {
                            Hits++;
                            OnHit(target, cell);
                        }

                        Say("SequenceEndMessage", ("actionId", 1L), ("authorId", (double)Me), ("sequenceType", 1L));
                        break;
                    case "GameContextQuitMessage":
                        Left = _over = true;
                        break;
                    case "GameFightTurnFinishMessage" when playing:
                        playing = false;
                        Ends.Add(Mine);
                        Say("GameFightTurnEndMessage", ("id", (double)Me));
                        break;
                }
            };

            var run = _hero.Bot.RunAsync(stop.Token);
            _hero.Login();
            await until(() => _hero.Slot.Name == "Chasseur", 3);
            _hero.Slot.Settings.HumanPace = false;
            _hero.Slot.Settings.Mode = "farm";
            Say("CurrentMapMessage", ("mapId", 109576705L));
            Say("SpellListMessage", ("spellPrevisualization", false), ("spells", new List<object?> { Hero.Obj(("spellId", 14393L), ("spellLevel", 1L)), Hero.Obj(("spellId", 3386L), ("spellLevel", 1L)) }.Concat(More.Select(m => (object?)Hero.Obj(("spellId", (long)m), ("spellLevel", 1L)))).ToList()));
            Set(_hero.Slot.Settings);
            _hero.Slot.Settings.Paused = false;
            Say("GameFightStartingMessage", ("fightType", 4L), ("fightId", 6L), ("attackerId", (double)Me), ("defenderId", -1d), ("containsBoss", false), ("monsters", new List<object?>()));
            Say("GameFightShowFighterMessage", ("informations", Show(Me, 0, Mine, 5000)));
            if (Ally >= 0)
            {
                Say("GameFightShowFighterMessage", ("informations", Show(Friend, 0, Ally, 5000)));
            }

            foreach (var (id, kind) in Kinds)
            {
                Say("GameFightShowFighterMessage", ("informations", Show(id, kind, Cells[id], Life[id])));
            }

            Say("GameFightStartMessage", ("idols", new List<object?>()));
            for (Round = 1; Round <= rounds && !_over; Round++)
            {
                Say("GameFightNewRoundMessage", ("roundNumber", (long)Round));
                if (Round == 1)
                {
                    opening();
                }

                OnTurn();
                // A new turn gives the points back: the server sends the character's figures again.
                Say("RefreshCharacterStatsMessage", ("fighterId", (double)Me), ("stats", ((IReadOnlyDictionary<string, object?>)Show(Me, 0, Mine, 5000))["stats"]));
                playing = true;
                Say("GameFightTurnStartMessage", ("id", (double)Me), ("waitTime", 300L));
                if (!await until(() => !playing || _over, 25) || _over)
                {
                    break;
                }

                await AfterTurn(Round);
            }

            stop.Cancel();
            await run;
            BotHub.Close(_hero.Slot.Id);
        }

        public void Done(Action<string, bool> check, string data)
        {
            _ = floor;
            check(this_ + "no error", !_hero.Lines.Any(l => l.Contains("error", StringComparison.OrdinalIgnoreCase) || l.Contains("failed", StringComparison.Ordinal)));
            File.WriteAllLines(Path.Combine(data, "boss-" + string.Concat(this_.Where(char.IsLetterOrDigit)) + ".log"), _hero.Lines);
        }
    }
}
#endif
