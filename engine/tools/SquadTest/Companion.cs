#if !BASELINE
using System.Buffers.Binary;
using A2B.Protocol;
using A2B.Relay;

/// <summary>
/// The companion before a Songe (18 Dec, 17:35): the server says nothing of companion mode for the first half minute of a connection, and takes
/// no companion once a Songe is under way. The answers are those recorded at 17:18 (accepted) and 17:36 (refused, reason 11).
/// </summary>
internal static class Companion
{
    public static async Task RunAsync(Action<string, bool> check, Func<Func<bool>, double, Task<bool>> until, SchemaDecoder schemas, MapStore maps, string data)
    {
        const long well = 195559424;
        await Task.WhenAll(PlayAsync("no Songe yet", 8101, false, true), PlayAsync("a Songe already begun", 8201, true, true), PlayAsync("no companion wanted", 8301, false, false), PlayAsync("mule", 8401, false, true, true));

        async Task PlayAsync(string label, long me, bool begun, bool wanted, bool mule = false)
        {
            label = "companion, " + label + ": ";
            var other = me + 1;
            using var stop = new CancellationTokenSource();
            var hero = new Hero(schemas, maps, data, label, me, "Meneur" + me);
            var partner = new Hero(schemas, maps, data, label + "-duo", other, "Compagnon" + me, null, hero.Up, hero.Slot);
            var duo = new DuoLink(hero.Up, hero.Bot, _ => (partner.Bot, () => { }));
            var (active, here, starts, alone, launchedAlone) = (begun, false, 0, 0, false);

            void Status(int reason)
            {
                var body = new byte[38];
                (body[0], body[1], body[2], body[35], body[36]) = (1, 1, 1, 1, (byte)reason);
                BinaryPrimitives.WriteInt64BigEndian(body.AsSpan(11), me);
                BinaryPrimitives.WriteInt64BigEndian(body.AsSpan(19), here ? other : 0);
                BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(31), here ? 6u : 1u);
                duo.OnControl(DuoState.Status, body);
            }

            void Run() => hero.Gets("SongeRunStateMessage", ("json", active
                ? "{\"active\":true,\"canControl\":true,\"dreamer\":\"Test\",\"current\":1,\"fightMap\":0,\"fightDone\":true,\"points\":0,\"sandglass\":0,\"salles\":[{\"id\":1,\"d\":1,\"k\":1,\"done\":false}],\"wells\":[]}"
                : "{\"active\":false}"));

            hero.Whose = _ => hero;
            hero.Server = (_, name, fields) =>
            {
                switch (name)
                {
                    case "?12200" or "Alea12200":
                        if (hero.Up.Duo is null)
                        {
                            var begin = new byte[21];
                            (begin[0], begin[20]) = (DuoState.Map, 1);
                            BinaryPrimitives.WriteInt64BigEndian(begin.AsSpan(1), me);
                            BinaryPrimitives.WriteInt64BigEndian(begin.AsSpan(9), me);
                            duo.OnControl(DuoState.Begin, begin);
                            hero.Gets("CurrentMapMessage", ("mapId", well));
                            hero.Arrives(well, 370);
                            hero.Up.SetDuo(hero.Up.Duo! with { Ready = true });
                            duo.OnAccepted();
                        }

                        hero.Gets("Alea12201", ("characterIds", new List<object?> { me, other }), ("eligibilityReasons", new List<object?> { 7L, active ? 11L : 0L }));
                        Status(0);
                        break;
                    case "Alea12202":
                        here = true;
                        Status(0);
                        break;
                    case "SongeActionMessage":
                        Run();
                        break;
                    case "ChatClientMultiMessage" when fields["content"] is string text && text.StartsWith(".sistart", StringComparison.Ordinal):
                        starts++;
                        alone += here ? 0 : 1;
                        active = true;
                        Run();
                        break;
                    case "ChatClientMultiMessage" when fields["content"] is string text && text.StartsWith(".silaunch", StringComparison.Ordinal):
                        launchedAlone |= !here;
                        break;
                }
            };

            var run = hero.Bot.RunAsync(stop.Token);
            hero.Login();
            await until(() => hero.Slot.Name == "Meneur" + me, 3);
            var settings = hero.Slot.Settings;
            (settings.Mode, settings.HumanPace, settings.DreamProfile, settings.CompanionId) = ("dreams", false, "reve1", wanted ? other : -1);
            (settings.DreamRuns, settings.DreamDepth, settings.Mule) = (0, 0, mule);
            hero.Slot.Settings.Paused = false;
            Run();
            hero.Arrives(well, 370);
            if (begun)
            {
                check(label + "the Songe goes on without it", await until(() => launchedAlone, 40) && !here);
                active = false;
                await Task.Delay(300);
                Run();
            }

            check(label + "a Songe is begun", await until(() => starts > 0, 45));
            check(label + (wanted ? "never alone" : "at once, nothing asked"), wanted ? here && alone == 0 : alone == starts && hero.Count("?12200") + hero.Count("Alea12200") == 0);
            check(label + "no error", !hero.Lines.Any(l => l.Contains("error", StringComparison.Ordinal)));
            stop.Cancel();
            await run;
            BotHub.Close(hero.Slot.Id);
            BotHub.Close(partner.Slot.Id);
            File.WriteAllLines(Path.Combine(data, "companion-" + me + ".log"), hero.Lines);
        }
    }
}
#endif
