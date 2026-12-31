using System.Net;
using Hdlss.Core.Diagnostics;
using Hdlss.Core.Games;
using Hdlss.Core.Net;
using Xunit;

namespace Hdlss.Core.Tests;

/// <summary>Cover search in Steam, Microsoft Store and GOG, against fake servers.</summary>
public sealed class CoverSourceTests : IDisposable
{
    private static readonly byte[] Jpeg =
        [0xFF, 0xD8, 0xFF, 0xC0, 0x00, 0x0B, 8, 0x00, 0x10, 0x00, 0x20, 1, 1, 0x11, 0, 0xFF, 0xD9];

    private readonly Fixture _f = new();
    public void Dispose() => _f.Dispose();

    private const string SteamNone = """{"items":[]}""";
    private const string MsNone = """{"Results":[]}""";
    private const string GogNone = """{"products":[]}""";
    private const string MsSuggest = """{"Results":[{"Products":[{"Title":"My Game - 500 Coins","ProductId":"COINS"},{"Title":"My Game","ProductId":"9ABC"}]}]}""";
    private const string MsProduct = """
        {"Products":[{"LocalizedProperties":[{"Images":[
          {"ImagePurpose":"BoxArt","Uri":"//img.example/box"},
          {"ImagePurpose":"TitledHeroArt","Uri":"//img.example/titled"},
          {"ImagePurpose":"Poster","Width":1440,"Height":2160,"Uri":"//img.example/poster"},
          {"ImagePurpose":"SuperHeroArt","Uri":"//img.example/super"}]}]}]}
        """;
    private const string GogFound = """{"products":[{"title":"My Game - Remastered","id":"77","coverVertical":"https://img.example/gog.jpg","coverHorizontal":"https://img.example/goh.jpg","galaxyBackgroundImage":"https://img.example/gobg.jpg"}]}""";
    private sealed class Server : HttpMessageHandler
    {
        public string Steam = SteamNone, Ms = MsNone, Gog = GogNone;
        public HttpStatusCode GogStatus = HttpStatusCode.OK;
        public bool NoLargeGog;
        public List<string> Requests { get; } = [];
        /// <summary>The stores asked, in order.</summary>
        public IEnumerable<string> Searched => Requests.Select(u => u.Contains("steampowered") ? "steam" : u.Contains("autosuggest") ? "microsoft"
            : u.Contains("catalog.gog") ? "gog" : "").Where(s => s.Length > 0);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            var url = request.RequestUri!.ToString();
            Requests.Add(url);
            var json = url.Contains("steampowered.com/api") ? Steam : url.Contains("autosuggest") ? Ms : url.Contains("products?bigIds") ? MsProduct
                : url.Contains("catalog.gog") ? Gog : null;
            if (NoLargeGog && url.Contains("_glx_")) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            return Task.FromResult(json == null ? new HttpResponseMessage { Content = new ByteArrayContent(Jpeg) }
                : new HttpResponseMessage(url.Contains("catalog.gog") ? GogStatus : HttpStatusCode.OK) { Content = new StringContent(json) });
        }
    }

    private CoverService Service(HttpService http) => new(_f.Paths, http, Log.Null);

    private Game NewGame(GameStore store = GameStore.Manual, string name = "My Game") =>
        new() { Id = "g", Name = name, Root = Path.Combine(_f.Game, "bin"), Store = store };

    private string Apps() => File.ReadAllText(Path.Combine(_f.Paths.Covers, "apps.json"));

    [Fact]
    public void Each_store_answer_is_read()
    {
        Assert.Equal("9ABC", CoverSources.PickMicrosoftId(MsSuggest, "My Game"));
        var ms = CoverSources.ParseMicrosoftProduct(MsProduct, "9ABC")!;
        Assert.Equal("https://img.example/poster?w=600&h=900&q=90", ms.Covers[0]);
        Assert.StartsWith("https://img.example/super", ms.Hero);
        var gog = CoverSources.ParseGog(GogFound, "My Game")!;
        Assert.Equal(("77", "https://img.example/gog_glx_vertical_cover.jpg", "https://img.example/gobg.jpg"), (gog.Id, gog.Covers[0], gog.Hero));
        Assert.Equal("https://img.example/gog.jpg", gog.Covers[1]);
    }

    [Fact]
    public void Unrelated_results_add_ons_and_currency_are_rejected()
    {
        Assert.Null(CoverSources.ParseGog(GogFound, "Another Title"));
        Assert.Null(CoverSources.PickMicrosoftId("""{"Results":[{"Products":[{"Title":"My Game - 500 Coins","ProductId":"C"},{"Title":"My Game: Season Pass","ProductId":"S"}]}]}""", "My Game"));
    }

    [Theory]
    [InlineData(GameStore.Manual, "steam,microsoft,gog")]
    [InlineData(GameStore.Xbox, "microsoft,steam,gog")]
    [InlineData(GameStore.Gog, "gog,steam,microsoft")]
    [InlineData(GameStore.Epic, "steam,microsoft,gog")]
    public async Task Stores_are_asked_in_order_the_games_own_first(GameStore store, string order)
    {
        var server = new Server();
        using var http = new HttpService(_f.Paths, Log.Null, server);
        Assert.Null(await Service(http).ResolveAsync(NewGame(store), default));
        Assert.Equal(order.Split(','), server.Searched);
    }

    [Theory]
    [InlineData("microsoft", "9ABC")]
    [InlineData("gog", "77")]
    public async Task A_cover_from_another_store_is_downloaded_and_remembered(string source, string id)
    {
        var server = new Server();
        if (source == "microsoft") server.Ms = MsSuggest;
        if (source == "gog") server.Gog = GogFound;
        using var http = new HttpService(_f.Paths, Log.Null, server);
        var covers = Service(http);
        var game = NewGame();

        Assert.NotNull(await covers.ResolveAsync(game, default));
        Assert.NotNull(covers.CurrentHero(game));
        Assert.Contains($"\"{source}\"", Apps());
        Assert.Contains($"\"{id}\"", Apps());

        // The banner alone is fetched again from the remembered address, without searching.
        foreach (var f in Directory.GetFiles(_f.Paths.Covers, "auto-hero-*")) File.Delete(f);
        File.WriteAllText(Path.Combine(_f.Paths.Covers, "apps.json"), Apps().Replace("true", "false"));
        var searches = server.Searched.Count();
        await covers.ResolveAsync(game, default);
        Assert.NotNull(covers.CurrentHero(game));
        Assert.Equal(searches, server.Searched.Count());
    }

    [Fact]
    public async Task A_refusing_store_is_skipped_and_the_miss_is_cached()
    {
        var server = new Server { GogStatus = HttpStatusCode.Forbidden };
        using var http = new HttpService(_f.Paths, Log.Null, server);
        var covers = Service(http);
        var game = NewGame();
        Assert.Null(await covers.ResolveAsync(game, default));
        Assert.True(covers.IsNegativeCached(game, string.Join("|", CoverMatcher.Candidates(game, null)), DateTime.Now));
    }

    [Fact]
    public async Task The_plain_GOG_image_is_used_when_the_large_one_is_missing()
    {
        var server = new Server { Gog = GogFound, NoLargeGog = true };
        using var http = new HttpService(_f.Paths, Log.Null, server);
        Assert.NotNull(await Service(http).ResolveAsync(NewGame(), default));
        Assert.Contains("https://img.example/gog.jpg", server.Requests);
    }

    [Fact]
    public void Old_cached_answers_are_trimmed()
    {
        using var http = new HttpService(_f.Paths, Log.Null, new Server());
        Directory.CreateDirectory(_f.Paths.HttpCache);
        var old = Path.Combine(_f.Paths.HttpCache, "old.json");
        var recent = Path.Combine(_f.Paths.HttpCache, "new.json");
        File.WriteAllText(old, "{}");
        File.WriteAllText(recent, "{}");
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-8));
        http.TrimHttpCache(TimeSpan.FromDays(7));
        Assert.False(File.Exists(old));
        Assert.True(File.Exists(recent));
    }

    [Fact]
    public async Task Restoring_a_name_drops_the_cover_found_with_the_nickname()
    {
        var server = new Server { Gog = GogFound };
        using var http = new HttpService(_f.Paths, Log.Null, server);
        var covers = Service(http);
        var game = NewGame(name: "notepad");
        game.OriginalName = "notepad";
        game.Name = "My Game";
        Assert.NotNull(await covers.ResearchAsync(game, default));

        server.Gog = GogNone;
        game.Name = "notepad";
        Assert.Null(await covers.ResearchAsync(game, default));
        Assert.Null(covers.Current(game));
        Assert.Null(covers.CurrentHero(game));
        Assert.False(covers.NeedsSearch(game));
    }

    [Fact]
    public async Task A_cover_whose_name_the_game_still_has_survives_a_nonsense_rename()
    {
        var server = new Server { Gog = GogFound };
        using var http = new HttpService(_f.Paths, Log.Null, server);
        var covers = Service(http);
        var game = NewGame();
        var first = await covers.ResolveAsync(game, default);

        server.Gog = GogNone;
        game.OriginalName = "My Game";
        game.Name = "zzz qqq";
        Assert.Equal(first, await covers.ResearchAsync(game, default));
    }

    [Fact]
    public async Task A_chosen_cover_leaves_no_pending_search()
    {
        using var http = new HttpService(_f.Paths, Log.Null, new Server());
        var covers = Service(http);
        var game = NewGame();
        var file = Path.Combine(_f.Root, "mine.jpg");
        Directory.CreateDirectory(_f.Root);
        File.WriteAllBytes(file, Jpeg);
        covers.SetCustom(game, file);
        await covers.ResearchAsync(game, default);
        Assert.False(covers.NeedsSearch(game));
    }
}
