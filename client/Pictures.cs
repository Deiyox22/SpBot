using System.Text.Json;
using A2B.Relay;

namespace SpBot.Client;

/// <summary>
/// The pictures of the window: the maps, creatures and spells of the game installed on this computer, read there each time by the
/// engine's own readers. None is part of SpBot: without the game, the window falls back on plain shapes.
/// </summary>
internal static class Pictures
{
    private static readonly HttpClient Bot = new() { Timeout = TimeSpan.FromSeconds(2) };
    private static readonly string Faces = Path.Combine(AppContext.BaseDirectory, "portraits");

    public static async Task<byte[]?> FindAsync(string what, long id) => what switch
    {
        "map" => MapPicture.Jpeg(id),
        "monstre" => await MonsterAsync(id),
        "petit" => WebAssets.Creature(WebAssets.MonsterPic(id)),
        "heros" => await HeroAsync(id),
        "sort" => WebAssets.Creature(WebAssets.SpellPic(SheetBook.Spell((int)id).Icon)),
        _ => null,
    };

    /// <summary>A monster as the game draws it. The first one waits for the list of the monsters' looks to be read.</summary>
    private static async Task<byte[]?> MonsterAsync(long kind)
    {
        for (var i = 0; i < 80; i++)
        {
            if (Sprites.MonsterPic(kind) is > 0 and var pic)
            {
                return Sprites.Picture(pic);
            }

            // Known by now that it has none.
            if (i > 15 && Sprites.IsBoss(147))
            {
                return null;
            }

            await Task.Delay(100);
        }

        return null;
    }

    /// <summary>The player's character with its clothes on, as the running bot shows it; the last one seen when the bot is off.</summary>
    private static async Task<byte[]?> HeroAsync(long id)
    {
        var file = Path.Combine(Faces, id + ".webp");
        var name = World.Team.FirstOrDefault(t => t.Id == id)?.Name;
        try
        {
            using var bots = JsonDocument.Parse(await Bot.GetStringAsync("http://localhost:5050/api/bots"));
            if (bots.RootElement.EnumerateArray().FirstOrDefault(b => b.GetProperty("name").GetString() == name) is { ValueKind: JsonValueKind.Object } bot)
            {
                using var map = JsonDocument.Parse(await Bot.GetStringAsync("http://localhost:5050/api/map?bot=" + Uri.EscapeDataString(bot.GetProperty("id").GetString()!)));
                var pic = map.RootElement.GetProperty("actors").EnumerateArray().Where(a => a.GetProperty("kind").GetString() == "me").Select(a => a.GetProperty("pic").GetInt32()).FirstOrDefault();
                if (pic >= Sprites.LookBase)
                {
                    var picture = await Bot.GetByteArrayAsync("http://localhost:5050/icon/" + pic);
                    Directory.CreateDirectory(Faces);
                    await File.WriteAllBytesAsync(file, picture);
                    return picture;
                }
            }
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException or InvalidOperationException or IOException)
        {
        }

        return File.Exists(file) ? await File.ReadAllBytesAsync(file) : null;
    }
}
