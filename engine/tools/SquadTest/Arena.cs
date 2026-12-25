#if !BASELINE
using A2B.Protocol;
using A2B.Relay;

/// <summary>The "arena" mode: the stones used one after the other, and every reason to stop. The server is a simulation of the player's fights of 21 Dec.</summary>
internal static class Arena
{
    private const long Map = 219678981;

    public static async Task RunAsync(Action<string, bool> check, Func<Func<bool>, double, Task<bool>> until, SchemaDecoder schemas, MapStore maps, string data)
    {
        var id = 8001;
        await Task.WhenAll(
            Play("alone", false, w => (w.Bag[1], w.Bag[2], w.Bag[900]) = (1, 2, 5), async w =>
            {
                check("alone: stops when the stones are out", await Paused(w, 60));
                check("alone: every guardian stone, the largest pile first, never the arch-monsters' " + string.Join(' ', w.Used), w.Used.SequenceEqual([2, 2, 1]));
                check("alone: no spell of capture", !w.Main.Sent.Any(s => s.Name == "GameActionFightCastRequestMessage" && Convert.ToInt32(s.Fields["spellId"]) == 413));
                check("alone: the monsters of the stone are named", Said(w, "Nileza"));
                check("alone: the reason is said", w.Main.Slot.StopReason.Contains("plus de pierre", StringComparison.Ordinal));
            }),
            Play("duo", true, w => w.Bag[1] = 2, async w =>
                check("duo: both stones, then stops", await Paused(w, 60) && w.Used.Count == 2)),
            Play("chosen", false, w => { (w.Bag[1], w.Bag[2]) = (1, 9); w.Main.Slot.Settings.ArenaStone = 1; }, async w =>
                check("chosen: only the pile chosen", await Paused(w, 40) && w.Used.SequenceEqual([1]))),
            Play("defeats", false, w => { w.Bag[1] = 9; w.Wins = false; }, async w =>
                check("defeats: stops after 3", await Paused(w, 60) && w.Used.Count == 3 && w.Main.Slot.StopReason.Contains("3 défaites", StringComparison.Ordinal))),
            Play("thrown out", false, w => { w.Bag[1] = 9; w.Wins = false; }, async w =>
            {
                await until(() => w.Busy, 20);
                w.Home = DungeonWorld.Outside;
                check("thrown out: stops, no stone used elsewhere", await Paused(w, 40) && w.Used.Count == 1);
            }),
            Play("elsewhere", false, w => { w.Bag[1] = 9; w.Home = DungeonWorld.Outside; }, async w =>
                check("elsewhere: stops and says where to go", await Paused(w, 20) && w.Used.Count == 0 && w.Main.Slot.StopReason.Contains("Cuirasse", StringComparison.Ordinal))),
            Play("one refusal", false, w => { w.Bag[1] = 1; w.Refuses = 1; }, async w =>
                check("one refusal: tried again, then fought", await Paused(w, 70) && w.Used.Count == 2 && w.Fights == 1)),
            Play("refused", false, w => { w.Bag[1] = 5; w.Refuses = 99; }, async w =>
                check("refused: stops after 3 tries", await Paused(w, 90) && w.Used.Count == 3 && w.Fights == 0)),
            Play("after this fight", false, w => w.Bag[1] = 5, async w =>
            {
                await until(() => w.Busy, 20);
                w.Main.Slot.Settings.StopAfterFight = true;
                check("after this fight: one stone only", await Paused(w, 30) && w.Used.Count == 1);
            }));

        Task<bool> Paused(StubbornWorld w, double seconds) => until(() => w.Main.Slot.Settings.Paused && !w.Busy, seconds);

        static bool Said(StubbornWorld w, string text)
        {
            lock (w.Main.Lines)
            {
                return w.Main.Lines.Any(l => l.Contains("ARENA using", StringComparison.Ordinal) && l.Contains(text, StringComparison.Ordinal));
            }
        }

        async Task Play(string tag, bool duo, Action<StubbornWorld> set, Func<StubbornWorld, Task> look)
        {
            var main = new Hero(schemas, maps, data, "arena " + tag, Interlocked.Increment(ref id), "Arene " + tag);
            var partner = duo ? new Hero(schemas, maps, data, "arena " + tag + "-duo", Interlocked.Increment(ref id), "Second " + tag, null, main.Up, main.Slot) : null;
            foreach (var settings in new[] { main.Slot.Settings, partner?.Slot.Settings }.OfType<BotHub.SettingsData>())
            {
                (settings.Mode, settings.HumanPace, settings.ArenaStone, settings.BankPods) = (settings == main.Slot.Settings ? "arena" : "auto", false, 0, 0);
            }

            var world = new StubbornWorld(main, partner) { Wins = true, Home = Map };
            set(world);
            world.SendBag();
            using var stop = new CancellationTokenSource();
            main.Slot.SetPaused(true);
            var heroes = new[] { main, partner }.OfType<Hero>().ToArray();
            var runs = heroes.Select(h => h.Bot.RunAsync(stop.Token)).ToArray();
            await until(() => heroes.All(h => h.Slot.Name == h.Name), 3);
            if (partner is not null)
            {
                partner.Slot.Settings.Paused = false;
            }

            main.Slot.SetPaused(false);
            world.Outside();
            await look(world);
            stop.Cancel();
            await Task.WhenAll(runs);
            check($"{tag}: no error", !heroes.SelectMany(h => h.Lines).Any(l => l.Contains("error", StringComparison.Ordinal)));
            foreach (var hero in heroes)
            {
                BotHub.Close(hero.Slot.Id);
                File.WriteAllLines(Path.Combine(data, string.Concat(hero.Slot.Id.Where(char.IsLetterOrDigit)) + ".log"), hero.Lines);
            }
        }
    }
}
#endif
