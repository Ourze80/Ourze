using System.Text.Json;

namespace Hdlss.Core.Games;

/// <summary>A title found in a store: portrait image addresses (first that works wins) and the wide one, if any.</summary>
internal sealed record CoverMatch(string Source, string Id, string[] Covers, string? Hero, string Name = "");

/// <summary>
/// The stores searched for a cover, by title only. All are anonymous public endpoints; a store that refuses or
/// changes its answers is simply skipped. Titles are matched with <see cref="CoverMatcher.Pick"/> (strict: some
/// stores return unrelated games, add-ons or currency packs when the game is absent).
/// </summary>
internal static class CoverSources
{
    public const string Steam = "steam", Microsoft = "microsoft", Gog = "gog";

    private static readonly TimeSpan MaxAge = TimeSpan.FromDays(1);

    /// <summary>
    /// Steam, Microsoft Store, GOG; the game's own store first. The Epic store is not searched: it turns away
    /// anything that is not a browser.
    /// </summary>
    public static IEnumerable<string> Order(GameStore store)
    {
        var own = store switch { GameStore.Xbox => Microsoft, GameStore.Gog => Gog, _ => Steam };
        return new[] { own, Steam, Microsoft, Gog }.Distinct();
    }

    public static string SteamHero(int appId) => SteamAsset(appId.ToString(), "library_hero.jpg");

    private static string SteamAsset(string appId, string file) =>
        $"https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/{appId}/{file}";

    /// <summary>The matching title with a portrait image, or null. Network errors and unexpected JSON throw.</summary>
    public static async Task<CoverMatch?> FindAsync(Net.HttpService http, string source, string name, CancellationToken cancel)
    {
        var match = source switch
        {
            Steam => ParseSteam(await http.GetTextAsync(
                "https://store.steampowered.com/api/storesearch/?term=" + Uri.EscapeDataString(name) + "&l=english&cc=US", cancel, MaxAge), name),
            Microsoft => await FindMicrosoftAsync(http, name, cancel),
            _ => ParseGog(await http.GetTextAsync(
                "https://catalog.gog.com/v1/catalog?query=like:" + Uri.EscapeDataString(name) + "&limit=5&productType=in:game,pack", cancel, MaxAge), name),
        };
        return match == null ? null : match with { Name = name };
    }

    private static CoverMatch? ParseSteam(string json, string name) =>
        CoverMatcher.PickApp(json, name) is { } appId
            ? new(Steam, appId.ToString(), [SteamAsset(appId.ToString(), "library_600x900.jpg"), SteamAsset(appId.ToString(), "header.jpg")], SteamHero(appId))
            : null;

    private static async Task<CoverMatch?> FindMicrosoftAsync(Net.HttpService http, string name, CancellationToken cancel)
    {
        const string api = "https://displaycatalog.mp.microsoft.com/v7.0/";
        var id = PickMicrosoftId(await http.GetTextAsync(api + "productFamilies/autosuggest?market=US&languages=en-US&query="
            + Uri.EscapeDataString(name) + "&productFamilyNames=Games&topProducts=5", cancel, MaxAge), name);
        return id == null ? null : ParseMicrosoftProduct(await http.GetTextAsync(
            api + "products?bigIds=" + Uri.EscapeDataString(id) + "&market=US&languages=en-US", cancel, MaxAge), id);
    }

    internal static string? PickMicrosoftId(string json, string name)
    {
        using var doc = JsonDocument.Parse(json);
        return CoverMatcher.Pick(Array(doc.RootElement, "Results").SelectMany(r => Array(r, "Products"))
            .Select(p => (Text(p, "Title") ?? "", Text(p, "ProductId") ?? "")).Where(p => p.Item2.Length > 0), name);
    }

    internal static CoverMatch? ParseMicrosoftProduct(string json, string id)
    {
        using var doc = JsonDocument.Parse(json);
        var images = Array(doc.RootElement, "Products").SelectMany(p => Array(p, "LocalizedProperties").Take(1))
            .SelectMany(l => Array(l, "Images")).ToList();
        string? Image(string purpose, string size) =>
            images.Where(i => Text(i, "ImagePurpose") == purpose).Select(i => Text(i, "Uri")).FirstOrDefault(u => !string.IsNullOrEmpty(u)) is { } uri
                ? (uri.StartsWith("//", StringComparison.Ordinal) ? "https:" + uri : uri) + size : null;
        if (Image("Poster", "?w=600&h=900&q=90") is not { } poster) return null;
        return new(Microsoft, id, [poster], Image("SuperHeroArt", "?w=1920&q=90") ?? Image("TitledHeroArt", "?w=1920&q=90"));
    }

    internal static CoverMatch? ParseGog(string json, string name)
    {
        using var doc = JsonDocument.Parse(json);
        return CoverMatcher.Pick(Array(doc.RootElement, "products")
            .Where(p => Text(p, "coverVertical") != null && Text(p, "id") != null)
            .Select(p => (Text(p, "title") ?? "", new CoverMatch(Gog, Text(p, "id")!, GogPortraits(Text(p, "coverVertical")!),
                Text(p, "galaxyBackgroundImage") ?? Text(p, "coverHorizontal")))), name);
    }

    /// <summary>The catalog's <c>coverVertical</c> is 171×241; the same image with this suffix is 342×482.</summary>
    private static string[] GogPortraits(string cover) =>
        cover.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ? [cover[..^4] + "_glx_vertical_cover.jpg", cover] : [cover];

    private static IEnumerable<JsonElement> Array(JsonElement e, string property) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(property, out var a) && a.ValueKind == JsonValueKind.Array
            ? a.EnumerateArray() : [];

    /// <summary>A text or number property, else null.</summary>
    private static string? Text(JsonElement e, string property) =>
        e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(property, out var v) ? null
            : v.ValueKind == JsonValueKind.String ? v.GetString()
            : v.ValueKind == JsonValueKind.Number ? v.GetRawText() : null;
}
