namespace A2B.Relay;

/// <summary>
/// One action at a time, on the player's click in the app, where the bot does not play by itself yet (the Zia servers): a few steps, or the
/// map on one side.
/// </summary>
internal sealed partial class FightBot
{
    private static readonly Dictionary<string, string> SideNames = new() { ["top"] = "du haut", ["bottom"] = "du bas", ["left"] = "de gauche", ["right"] = "de droite" };

    /// <summary>Where each other actor of the map stands: the Zia client's walks go round them.</summary>
    private readonly Dictionary<long, int> _crowd = [];

    private void TrackCrowd(string name, IReadOnlyDictionary<string, object?> fields)
    {
        if (!upstream.ClientConfirms)
        {
            return;
        }

        void Note(object? actor)
        {
            // The collectors, prisms and portals can be walked through.
            if (actor is IReadOnlyDictionary<string, object?> a && a.GetValueOrDefault("contextualId") is { } id
                && a.GetValueOrDefault("$type") is string type && type is not ("GameRolePlayTaxCollectorInformations" or "GameRolePlayPrismInformations" or "GameRolePlayPortalInformations")
                && a.GetValueOrDefault("disposition") is IReadOnlyDictionary<string, object?> where && where.GetValueOrDefault("cellId") is { } cell)
            {
                _crowd[ToLong(id)] = (int)ToLong(cell);
            }
        }

        switch (name)
        {
            case "CurrentMapMessage" or "GameContextDestroyMessage":
                _crowd.Clear();
                break;
            case "MapComplementaryInformationsDataMessage" when fields.GetValueOrDefault("actors") is List<object?> actors:
                _crowd.Clear();
                actors.ForEach(Note);
                break;
            case "GameRolePlayShowActorMessage":
                Note(fields.GetValueOrDefault("informations"));
                break;
            case "GameContextRemoveElementMessage" when fields.GetValueOrDefault("id") is { } gone:
                _crowd.Remove(ToLong(gone));
                break;
            case "GameMapMovementMessage" when fields.GetValueOrDefault("keyMovements") is List<object?> { Count: > 0 } keys && _crowd.ContainsKey(ToLong(fields["actorId"])):
                _crowd[ToLong(fields["actorId"])] = (int)ToLong(keys[^1]) & 4095;
                break;
        }

        _crowd.Remove(_me);
    }

    /// <summary>The life in the character's sheet (its own points, its vitality, what is missing): Zia's server says it nowhere else before a fight.</summary>
    private void ReadLife(IReadOnlyDictionary<string, object?> stats)
    {
        if (!upstream.ClientConfirms || stats.GetValueOrDefault("characteristics") is not List<object?> all)
        {
            return;
        }

        long Total(int id) => all.OfType<IReadOnlyDictionary<string, object?>>().Where(c => ToLong(c["characteristicId"]) == id)
            .Sum(c => new[] { "base", "additional", "objectsAndMountBonus", "alignGiftBonus", "contextModif", "total" }.Sum(k => c.GetValueOrDefault(k) is { } v ? ToLong(v) : 0));
        if (Total(0) > 0)
        {
            _lifeMax = Total(0) + Total(11);
            _life = Math.Clamp(_lifeMax + Total(97), 0, _lifeMax);
        }
    }

    private async Task OrderAsync()
    {
        if (!slot.Orders || slot.Order is not { Length: > 0 } order)
        {
            return;
        }

        slot.Order = string.Empty;
        if (!Paused)
        {
            slot.OrderNote = "Le bot joue déjà : arrête-le d'abord.";
            return;
        }

        if (_inFight)
        {
            slot.OrderNote = "Pas pendant un combat.";
            return;
        }

        if (!_mapReady || _myCell < 0 || maps.Info(_mapId) is not { } info)
        {
            slot.OrderNote = "La carte n'est pas encore connue : change de carte dans le jeu, puis réessaie.";
            return;
        }

        try
        {
            log($"ORDER {order}, from cell {_myCell} of map {_mapId}");
            slot.OrderNote = order == "step" ? await StepAsync(info) : await SideAsync(info, order);
        }
        catch (InvalidOperationException e)
        {
            slot.OrderNote = "Non envoyé : " + (e.Message.Contains("anti-bot", StringComparison.Ordinal) ? "le jeu te pose la question anti-bot, réponds-y d'abord." : "le moment n'était pas bon, réessaie.");
            log("ORDER not sent: " + e.Message);
        }
        finally
        {
            slot.Path = [];
            ReportState();
            Publish();
        }

        log("ORDER result: " + slot.OrderNote);
    }

    private async Task<string> StepAsync(MapInfo info)
    {
        if (WalkableNow() is not { } floor)
        {
            return "Le sol de cette carte n'est pas connu.";
        }

        var taken = _groups.Values.Concat(RefusedCells()).ToHashSet();
        var from = _myCell;
        var path = Enumerable.Range(0, floor.Length).Where(c => c != from && floor[c] && !taken.Contains(c) && Distance(from, c) is >= 2 and <= 4)
            .OrderByDescending(c => Distance(from, c)).Select(c => ClientPath.Find(info, floor, taken, from, c, _crowd.Values)).FirstOrDefault(p => p is { Count: >= 2 and <= 5 });
        if (path is null)
        {
            return "Aucune case libre à côté.";
        }

        return await TryMoveAsync(path) ? $"Réussi : case {from} → case {_myCell}." : $"Le serveur a refusé d'aller de la case {from} à la case {path[^1]}.";
    }

    private async Task<string> SideAsync(MapInfo info, string side)
    {
        var next = side switch { "top" => info.Top, "bottom" => info.Bottom, "left" => info.Left, "right" => info.Right, _ => 0 };
        if (next <= 0 || !SideNames.TryGetValue(side, out var said) || ExitCells(info, side).Count == 0)
        {
            return $"Pas de sortie {SideNames.GetValueOrDefault(side, side)} sur cette carte.";
        }

        var map = _mapId;
        if (await ChangeMapAsync(next, side, [.. _groups.Keys]))
        {
            return $"Réussi : {BotHub.MapName(map)} → {BotHub.MapName(_mapId)}.";
        }

        return _inFight ? "Un combat a commencé en route." : $"Pas réussi à prendre la sortie {said}.";
    }
}
