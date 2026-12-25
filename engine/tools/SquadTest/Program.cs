using System.Globalization;
using A2B.Protocol;
using A2B.Relay;

var data = Path.GetFullPath(args.Length > 0 ? args[0] : "data-copy");
BotHub.DataDir = data;
var schemas = SchemaDecoder.Load(Path.Combine(data, "alea-schema.json"));
var maps = new MapStore();
const long Farm = 126091545;
var failed = 0;

void Check(string what, bool ok)
{
    Console.WriteLine($"{(ok ? "ok    " : "FAILED")} {what}");
    failed += ok ? 0 : 1;
}

async Task<bool> Until(Func<bool> done, double seconds)
{
    for (var end = DateTime.UtcNow.AddSeconds(seconds); DateTime.UtcNow < end; await Task.Delay(50))
    {
        if (done())
        {
            return true;
        }
    }

    return done();
}

// Alone, then as a mule: what is sent must not change with this feature (compared with the build before it).
async Task<string> Alone(bool mule)
{
    using var stop = new CancellationTokenSource();
    var hero = new Hero(schemas, maps, data, "solo" + mule, 5001, "Solo" + mule) { Server = FightServer(() => []) };
    hero.Slot.Settings.Mode = "farm";
    hero.Slot.Settings.Mule = mule;
    hero.Slot.Settings.Paused = false;
    var run = hero.Bot.RunAsync(stop.Token);
    hero.Login();
    hero.Slot.Settings.Paused = false;
    hero.Arrives(Farm, 281, (-1, 281));
    await Task.Delay(mule ? 1500 : 5000);
    if (mule)
    {
        StartFight(hero, 9, hero.Id, hero);
        await Task.Delay(2500);
        hero.Gets("GameFightTurnStartMessage", ("id", (double)hero.Id), ("waitTime", 300L));
        await Task.Delay(2500);
    }

    stop.Cancel();
    await run;
    BotHub.Close(hero.Slot.Id);
    lock (hero.Sent)
    {
        return string.Join(" ", hero.Sent.Select(s => s.Name));
    }
}

// The fight's opening as the recordings show it: starting, teams, join, placements, then the client's context ready.
void StartFight(Hero hero, int fight, long team, params Hero[] fighters)
{
    hero.Gets("GameFightStartingMessage", ("fightType", 4L), ("fightId", (long)fight), ("attackerId", (double)team), ("defenderId", -1d), ("containsBoss", false), ("monsters", new List<object?>()));
    hero.Gets("GameFightUpdateTeamMessage", ("fightId", (long)fight), ("team", Hero.Obj(("teamId", 0L), ("leaderId", (double)team), ("teamMembers", fighters.Select(f => (object?)Hero.Obj(("id", (double)f.Id))).ToList()))));
    hero.Gets("GameFightJoinMessage", ("isTeamPhase", true), ("canBeCancelled", true), ("canSayReady", false), ("isFightStarted", false), ("timeMaxBeforeFightStart", 450L), ("fightType", 4L));
    hero.Bot.OnClient("GameContextReadyMessage", new byte[8]);
    hero.Gets("GameFightPlacementPossiblePositionsMessage", ("positionsForChallengers", new List<object?> { 200L, 142L, 98L }), ("positionsForDefenders", new List<object?> { 400L }), ("teamNumber", 0L));
    hero.Gets("GameFightShowFighterMessage", ("informations", Hero.Obj(("$type", "GameFightCharacterInformations"), ("contextualId", (double)hero.Id), ("disposition", Hero.Obj(("cellId", 200L))))));
    hero.Gets("GameFightShowFighterMessage", ("informations", Hero.Obj(("$type", "GameFightMonsterInformations"), ("contextualId", -1d), ("creatureGenericId", 31L), ("disposition", Hero.Obj(("cellId", 400L))))));
}

Action<Hero, string, IReadOnlyDictionary<string, object?>> FightServer(Func<Hero[]> others) => (hero, name, _) =>
{
    if (name == "GameRolePlayAttackMonsterRequestMessage")
    {
        StartFight(hero, 5, hero.Id, hero);
    }
    else if (name == "GameFightPlacementPositionRequestMessage")
    {
        hero.Gets("GameEntitiesDispositionMessage", ("dispositions", new List<object?> { Hero.Obj(("id", (double)hero.Id), ("cellId", 142L)) }));
    }
};

var transcripts = new[] { await Alone(false), await Alone(true) };
Console.WriteLine("ALONE " + transcripts[0]);
Console.WriteLine("MULE  " + transcripts[1]);
Check("alone: attacks, then says ready", transcripts[0].Contains("AttackMonster", StringComparison.Ordinal) && transcripts[0].Contains("GameFightReady", StringComparison.Ordinal));
Check("mule alone: ready, then passes its turn", transcripts[1].Contains("GameFightReadyMessage GameFightTurnFinishMessage", StringComparison.Ordinal));

#if !BASELINE
if (args.Contains("creatures"))
{
    // The page's picture of the creature mode (web/creatures.png): one square a creature, its cell at the middle and a quarter above the bottom.
    const int side = 240;
    var all = Creatures.All.ToList();
    using var sheet = SkiaSharp.SKSurface.Create(new SkiaSharp.SKImageInfo(side * 6, side * ((all.Count + 5) / 6)));
    sheet.Canvas.Clear(SkiaSharp.SKColors.Transparent);
    foreach (var (i, bones) in all.Select((b, i) => (i, b)))
    {
        var picture = Sprites.Draw($"{{{bones}|||90}}");
        Console.Write($"{bones}:{picture?.Length} ");
        if (picture is not null)
        {
            using var image = SkiaSharp.SKImage.FromEncodedData(picture);
            Console.Write($"{image.Width}x{image.Height} ");
            sheet.Canvas.DrawImage(image, (i % 6 * side) + (side / 2) - (image.Width / 2), (i / 6 * side) + (side * 3 / 4) - image.Height + 80);
        }
    }

    using var whole = sheet.Snapshot();
    using var bytes = whole.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
    File.WriteAllBytes(Path.Combine(data, "creatures.png"), bytes.ToArray());
    Sprites.MonsterPic(1);
    await Task.Delay(5000);
    Console.WriteLine($"\n{bytes.Size} bytes; bosses: {Enumerable.Range(1, 30000).Count(i => Sprites.IsBoss(i))}; Bouftou Royal {Sprites.IsBoss(147)}, Bouftou {Sprites.IsBoss(101)}");
    return 0;
}

if (args.Contains("sprites"))
{
    // Every monster's picture, and a few looks to the folder given: what cannot be drawn, how long, how heavy.
    Sprites.MonsterPic(1);
    await Task.Delay(4000);
    var looks = Enumerable.Range(1, 30000).Where(i => { Sprites.MonsterPic(i); return true; }).Count();
    await Task.Delay(1000);
    for (var pending = -1; pending != 0; await Task.Delay(1000))
    {
        var done = Enumerable.Range(1, 30000).Count(i => Sprites.MonsterPic(i) > 0);
        pending = done - looks;
        looks = done;
    }

    var sizes = Enumerable.Range(1, 30000).Select(i => Sprites.Picture(Sprites.MonsterBase + i)).OfType<byte[]>().Select(b => b.Length).Order().ToArray();
    Console.WriteLine($"{sizes.Length} monsters drawn, median {sizes[sizes.Length / 2]} bytes, largest {sizes[^1]}");
    foreach (var (tag, look) in args.Skip(2).Select((l, i) => (i, l)))
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var picture = Sprites.Draw(look);
        Console.WriteLine($"{look}: {picture?.Length} bytes in {watch.ElapsedMilliseconds} ms");
        File.WriteAllBytes(Path.Combine(data, $"sprite{tag}.webp"), picture ?? []);
    }

    return 0;
}

Decisions.Run(Check, schemas);
if (args.Contains("restart"))
{
    await Restart.RunAsync(Check, Until, schemas, maps, data);
    Console.WriteLine(failed == 0 ? "ALL OK" : $"{failed} FAILED");
    return failed;
}

if (args.Contains("blops") || args.Contains("minotot"))
{
    await BlopsTest.RunAsync(schemas, maps, data, Check, Until, args.Contains("minotot"));
    Console.WriteLine(failed == 0 ? "ALL OK" : $"{failed} FAILED");
    return failed;
}

if (args.Contains("halls"))
{
    await HallsTest.RunAsync(schemas, maps, data, Check, Until);
    Console.WriteLine(failed == 0 ? "ALL OK" : $"{failed} FAILED");
    return failed;
}

if (args.Contains("table") || args.Contains("ranks"))
{
    await TableTest.RunAsync(schemas, maps, data, Check, args.Contains("ranks"));
    Console.WriteLine(failed == 0 ? "ALL OK" : $"{failed} FAILED");
    return failed;
}

if (args.Contains("companion"))
{
    await Companion.RunAsync(Check, Until, schemas, maps, data);
    Console.WriteLine(failed == 0 ? "ALL OK" : $"{failed} FAILED");
    return failed;
}

if (args.Contains("together"))
{
    // The last part alone (two accounts together): the whole takes more than two minutes.
    await Together.RunAsync(Check, Until, schemas, maps, data, StartFight, Farm);
    Console.WriteLine(failed == 0 ? "ALL OK" : $"{failed} FAILED");
    return failed;
}

if (args.Contains("restart"))
{
    await Restart.RunAsync(Check, Until, schemas, maps, data);
    Console.WriteLine(failed == 0 ? "ALL OK" : $"{failed} FAILED");
    return failed;
}

if (args.Contains("arena"))
{
    await Arena.RunAsync(Check, Until, schemas, maps, data);
    Console.WriteLine(failed == 0 ? "ALL OK" : $"{failed} FAILED");
    return failed;
}

if (args.Contains("loop"))
{
    await Loop.RunAsync(Check, Until, schemas, maps, data);
    Console.WriteLine(failed == 0 ? "ALL OK" : $"{failed} FAILED");
    return failed;
}

if (args.Contains("bosses"))
{
    await Bosses.RunAsync(Check, Until, schemas, maps, data, args.SkipWhile(a => a != "bosses").Skip(1).FirstOrDefault() ?? "");
    Console.WriteLine(failed == 0 ? "ALL OK" : $"{failed} FAILED");
    return failed;
}

if (args.Contains("waves-alone"))
{
    await Waves.RunAsync(Check, Until, schemas, maps, data, Farm);
    Console.WriteLine(failed == 0 ? "ALL OK" : $"{failed} FAILED");
    return failed;
}

if (args.Contains("puppet"))
{
    await Puppet.RunAsync(Check, Until, schemas, maps, data);
    Console.WriteLine(failed == 0 ? "ALL OK" : $"{failed} FAILED");
    return failed;
}

await Waves.RunAsync(Check, Until, schemas, maps, data, Farm);
await Bosses.RunAsync(Check, Until, schemas, maps, data);
await Puppet.RunAsync(Check, Until, schemas, maps, data);
await Companion.RunAsync(Check, Until, schemas, maps, data);
await Loop.RunAsync(Check, Until, schemas, maps, data);
await Restart.RunAsync(Check, Until, schemas, maps, data);
if (args.Contains("waves"))
{
    // Only these, while working on them.
    Console.WriteLine(failed == 0 ? "ALL OK" : $"{failed} FAILED");
    return failed;
}

await Together.RunAsync(Check, Until, schemas, maps, data, StartFight, Farm);
#endif
Console.WriteLine(failed == 0 ? "ALL OK" : $"{failed.ToString(CultureInfo.InvariantCulture)} FAILED");
return failed;
