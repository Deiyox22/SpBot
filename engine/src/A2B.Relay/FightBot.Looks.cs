namespace A2B.Relay;

/// <summary>What the players around look like, as the server tells it, for the pictures of the live map.</summary>
internal sealed partial class FightBot
{
    private readonly Dictionary<long, string> _looks = [];

    private void TrackLooks(string name, IReadOnlyDictionary<string, object?> fields)
    {
        switch (name)
        {
            case "MapComplementaryInformationsDataMessage" when fields.GetValueOrDefault("actors") is List<object?> actors:
                foreach (var old in _looks.Keys.Where(k => k != _me).ToList())
                {
                    _looks.Remove(old);
                }

                foreach (var actor in actors.OfType<IReadOnlyDictionary<string, object?>>())
                {
                    Note(actor.GetValueOrDefault("contextualId"), actor.GetValueOrDefault("look"));
                }

                break;
            case "GameFightShowFighterMessage" or "GameRolePlayShowActorMessage" when fields.GetValueOrDefault("informations") is IReadOnlyDictionary<string, object?> shown:
                Note(shown.GetValueOrDefault("contextualId"), shown.GetValueOrDefault("look"));
                break;
            case "GameContextRefreshEntityLookMessage":
                Note(fields.GetValueOrDefault("id"), fields.GetValueOrDefault("look"));
                break;
            default:
                break;
        }

        void Note(object? id, object? look)
        {
            // The monsters (below 0) are known by their kind.
            if (id is not null && ToLong(id) is > 0 and var actor && look is IReadOnlyDictionary<string, object?> told)
            {
                _looks[actor] = Sprites.Write(told);
            }
        }
    }

    private int LookPic(long actor) => Sprites.LookPic(_looks.GetValueOrDefault(actor, string.Empty));
}
