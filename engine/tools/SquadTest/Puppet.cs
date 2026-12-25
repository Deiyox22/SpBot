#if !BASELINE
using System.Buffers.Binary;
using A2B.Protocol;
using A2B.Relay;

/// <summary>
/// Dramak (18 Dec): invulnerable until its Pantin, beaten and then played by the character, opens it. The messages follow the recorded fight up
/// to the Pantin's turn; what comes after (the effect 952, the Pantin's death) follows the game's data, it was never recorded.
/// </summary>
internal static class Puppet
{
    private const long Me = 7001, Boss = -3, Doll = -4, Dead = -1;

    public static async Task RunAsync(Action<string, bool> check, Func<Func<bool>, double, Task<bool>> until, SchemaDecoder schemas, MapStore maps, string data)
    {
        const long farm = 109576705;
        WaveFight.ChooseGround(maps, farm);
        await PlayAsync("puppet at 2 cells", 2, true);
        await PlayAsync("puppet at 4 cells", 4, true);
        await PlayAsync("puppet, effect not announced", 2, false);

        async Task PlayAsync(string label, int far, bool announced)
        {
            label += ": ";
            using var stop = new CancellationTokenSource();
            var hero = new Hero(schemas, maps, data, label, Me, "Dompteur", SpellBook.Load(Path.Combine(data, "alea-spells.json")));
            var floor = maps.Walkable(farm, true)!;
            var bossCell = WaveFight.Ground.Enemies[0];
            var mine = WaveFight.Ground.Mine[0];
            var doll = Enumerable.Range(0, 560).First(c => floor[c] && c != mine && Pathfinder.MapDistance(c, bossCell) == far && Pathfinder.MapDistance(c, mine) > 2
                && Pathfinder.Find(floor, new HashSet<int> { mine, bossCell }, c, bossCell, true) is null or { Count: > 0 });
            var (turn, finished, opened, strays, wasted, hits, dollHit) = (0L, 0, false, 0, 0, 0, false);
            uint revision = 1;

            void Say(string name, params (string Key, object? Value)[] fields) => hero.Gets(name, fields);
            void Begin(long id)
            {
                var body = new byte[21];
                BinaryPrimitives.WriteInt64BigEndian(body, id);
                BinaryPrimitives.WriteInt64BigEndian(body.AsSpan(8), id == Doll ? Me : id > 0 ? id : 0);
                BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(16), ++revision);
                hero.Up.SetDuo(DuoState.ReadActive(body)!);
                turn = id;
                Say("GameFightTurnStartMessage", ("id", (double)id), ("waitTime", 300L));
            }

            void State(long source, long target, long uid, long effect, long state, long turns) => Say("GameActionFightDispellableEffectMessage", ("actionId", effect), ("sourceId", (double)source), ("effect", Hero.Obj(
                ("$type", "FightTemporaryBoostStateEffect"), ("uid", uid), ("targetId", (double)target), ("turnDuration", turns), ("dispelable", 2L), ("spellId", 0L), ("effectId", effect), ("parentBoostUid", 0L), ("delta", state), ("stateId", state))));

            Dictionary<string, object?> Show(long id, long kind, int cell, bool alive) => Hero.Obj(("$type", id > 0 ? "GameFightCharacterInformations" : "GameFightMonsterInformations"), ("contextualId", (double)id),
                ("creatureGenericId", kind), ("disposition", Hero.Obj(("cellId", (long)cell), ("direction", 1L))), ("spawnInfo", Hero.Obj(("teamId", id > 0 ? 0L : 1L), ("alive", alive))));

            hero.Server = (_, name, fields) =>
            {
                switch (name)
                {
                    case "GameMapMovementRequestMessage":
                        var keys = (List<object?>)fields["keyMovements"]!;
                        if (turn == Doll)
                        {
                            doll = (int)(Convert.ToInt64(keys[^1]) & 4095);
                        }
                        else
                        {
                            mine = (int)(Convert.ToInt64(keys[^1]) & 4095);
                        }

                        Say("GameMapMovementMessage", ("keyMovements", keys), ("actorId", (double)turn));
                        Say("SequenceEndMessage", ("actionId", 1L), ("authorId", (double)turn), ("sequenceType", 5L));
                        break;
                    case "GameActionFightCastRequestMessage":
                        var (spell, cell) = (Convert.ToInt64(fields["spellId"]), Convert.ToInt32(fields["cellId"]));
                        if (turn == Doll && (spell != 30669 || cell != bossCell || Pathfinder.MapDistance(doll, cell) > 2))
                        {
                            Say("GameActionFightNoSpellCastMessage", ("spellLevelId", 1L));
                            break;
                        }

                        Say("SequenceStartMessage", ("sequenceType", 1L), ("authorId", (double)turn));
                        Say("GameActionFightSpellCastMessage", ("sourceId", (double)turn), ("targetId", 0d), ("destinationCellId", (long)cell), ("critical", 1L), ("spellId", spell), ("spellLevel", 1L));
                        if (turn == Doll)
                        {
                            opened = true;
                            if (announced)
                            {
                                State(Doll, Boss, 9, 952, 56, 2);
                            }

                            Say("GameActionFightDeathMessage", ("sourceId", (double)Doll), ("targetId", (double)Doll));
                            Say("SequenceEndMessage", ("actionId", 1L), ("authorId", (double)Doll), ("sequenceType", 1L));
                            turn = 0;
                            Say("GameFightTurnEndMessage", ("id", (double)Doll));
                            break;
                        }

                        Say("GameActionFightPointsVariationMessage", ("sourceId", (double)Me), ("targetId", (double)Me), ("delta", -3L), ("actionId", 102L));
                        if (cell == mine)
                        {
                            // A boost on itself.
                        }
                        else if (!dollHit && Pathfinder.MapDistance(cell, doll) <= 1)
                        {
                            // Beaten: it stays, invulnerable, and is ours for 2 turns.
                            dollHit = true;
                            Say("GameActionFightLifePointsLostMessage", ("sourceId", (double)Me), ("targetId", (double)Doll), ("loss", 60L), ("permanentDamages", 0L), ("elementId", 1L));
                            State(Me, Doll, 1, 950, 2130, 2);
                            Say("GameActionFightDispellableEffectMessage", ("actionId", 2027L), ("sourceId", (double)Me), ("effect", Hero.Obj(("$type", "FightTemporaryBoostEffect"), ("uid", 5L), ("targetId", (double)Doll), ("turnDuration", 2L), ("dispelable", 2L), ("spellId", 30668L), ("effectId", 2027L), ("parentBoostUid", 0L), ("delta", 0L))));
                            State(Doll, Doll, 6, 950, 56, 2);
                        }
                        else if (opened)
                        {
                            hits++;
                            Say("GameActionFightLifePointsLostMessage", ("sourceId", (double)Me), ("targetId", (double)Boss), ("loss", 60L), ("permanentDamages", 0L), ("elementId", 1L));
                        }
                        else
                        {
                            wasted++;
                        }

                        Say("SequenceEndMessage", ("actionId", 1L), ("authorId", (double)Me), ("sequenceType", 1L));
                        break;
                    case "GameFightTurnFinishMessage":
                        if (turn == 0)
                        {
                            strays++;
                            break;
                        }

                        finished++;
                        (var who, turn) = (turn, 0);
                        Say("GameFightTurnEndMessage", ("id", (double)who));
                        break;
                }
            };

            var run = hero.Bot.RunAsync(stop.Token);
            hero.Login();
            await until(() => hero.Slot.Name == "Dompteur", 3);
            hero.Slot.Settings.HumanPace = false;
            hero.Slot.Settings.Mode = "farm";
            Say("CurrentMapMessage", ("mapId", farm));
            Say("SpellListMessage", ("spellPrevisualization", false), ("spells", new List<object?> { Hero.Obj(("spellId", 3386L), ("spellLevel", 1L)) }));
            hero.Slot.Settings.Paused = false;
            Say("GameFightStartingMessage", ("fightType", 4L), ("fightId", 5L), ("attackerId", (double)Me), ("defenderId", -1d), ("containsBoss", true), ("monsters", new List<object?>()));
            Say("GameFightShowFighterMessage", ("informations", Show(Me, 0, mine, true)));
            Say("GameFightShowFighterMessage", ("informations", Show(Boss, 3482, bossCell, true)));
            Say("GameFightShowFighterMessage", ("informations", Show(Doll, 3483, doll, true)));
            Say("GameFightShowFighterMessage", ("informations", Show(Dead, 31, WaveFight.Ground.Enemies[1], false)));
            Say("GameFightStartMessage", ("idols", new List<object?>()));
            Say("GameFightNewRoundMessage", ("roundNumber", 1L));
            State(Boss, Boss, 2, 950, 56, -1000);

            Begin(Me);
            check(label + "the character beats the puppet, then ends its turn", await until(() => finished == 1, 20) && dollHit && wasted == 0);
            check(label + "a dead monster shown again is no enemy", !hero.Lines.Any(l => l.Contains("-1@", StringComparison.Ordinal)));
            for (var round = 2; round <= 3 && !opened; round++)
            {
                var before = finished;
                Begin(Doll);
                Say("SlaveSwitchContextMessage", ("masterId", (double)Me), ("slaveId", (double)Doll), ("slaveTurn", (long)round), ("slaveSpells", new List<object?> { Hero.Obj(("spellId", 3854L), ("spellLevel", 1L)), Hero.Obj(("spellId", 30669L), ("spellLevel", 1L)) }));
                await until(() => opened || finished > before, 15);
                await Task.Delay(500);
            }

            check(label + "the puppet opens the boss", opened);
            List<(string Name, long Character, long Fighter)> sent;
            lock (hero.Envelopes)
            {
                sent = [.. hero.Envelopes];
            }

            check(label + "its messages name the character, then the puppet", sent.Any(e => e is { Character: Me, Fighter: Doll }) && sent.All(e => e.Character == Me && e.Fighter is Me or Doll)
                && sent.Where(e => e.Name == "GameActionFightCastRequestMessage").Last().Fighter == Doll);
            check(label + "no turn ended once the puppet is gone", strays == 0);
            Say("GameFightNewRoundMessage", ("roundNumber", 3L));
            var turns = finished;
            Begin(Me);
            await until(() => finished > turns, 20);
            check(label + $"the boss is hit while it is open ({hits})", hits > 0 && wasted == 0);
            check(label + "the character's own messages name it twice", hero.Envelopes[^1] is { Character: Me, Fighter: Me });
            check(label + "no error", !hero.Lines.Any(l => l.Contains("error", StringComparison.Ordinal)));
            stop.Cancel();
            await run;
            BotHub.Close(hero.Slot.Id);
            File.WriteAllLines(Path.Combine(data, "puppet-" + string.Concat(label.Where(char.IsLetterOrDigit)) + ".log"), hero.Lines);
        }
    }
}
#endif
