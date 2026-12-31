using Hdlss.Core.Components;
using Hdlss.Core.Games;
using Hdlss.Core.Hardware;
using Hdlss.Core.Net;
using Hdlss.Core.Settings;
using Hdlss.Core.Storage;
using Xunit;

namespace Hdlss.Core.Tests;

/// <summary>«Rinomina»: the display name only, keyed by game id.</summary>
[Collection("Services")]
public class RenameTests : IDisposable
{
    private readonly Fixture _f = new();
    private readonly AppSettings _settings = new();

    public void Dispose() => _f.Dispose();

    private string Exe()
    {
        var path = _f.GameFile("bin/tequila.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, FakePe.Build("Game", "1.0.0"));
        return path;
    }

    private GameLibrary Library(AppSettings settings, bool store = false) => new(settings, Diagnostics.Log.Null)
    {
        StoreScanOverride = () => store ? [new Game { Id = "42", Name = "Store Game", Root = _f.Game, Store = GameStore.Steam }] : [],
    };

    private void Save() => _settings.Save(_f.Paths);

    [Fact]
    public void A_manual_game_is_renamed_without_touching_its_id_entry_or_files()
    {
        var exe = Exe();
        var id = GameProfiles.AddManual(_settings, exe);
        var game = Assert.Single(Library(_settings).Scan());

        Assert.Null(GameProfiles.Rename(_settings, game, "Tequila Sunset", Save));

        Assert.Equal("Tequila Sunset", game.Name);
        var again = Assert.Single(Library(AppSettings.Load(_f.Paths)).Scan());
        Assert.Equal((id, "Tequila Sunset", "tequila"), (again.Id, again.Name, again.OriginalName));
        Assert.Equal("tequila", Assert.Single(_settings.ManualGames).Name);
        Assert.True(File.Exists(exe));
    }

    [Fact]
    public void A_store_game_keeps_the_custom_name_across_rescans()
    {
        var game = Assert.Single(Library(_settings, store: true).Scan());
        Assert.Null(GameProfiles.Rename(_settings, game, "Mine", Save));

        Assert.Equal("Mine", Assert.Single(Library(_settings, store: true).Scan()).Name);
        Assert.Equal("Mine", Assert.Single(Library(AppSettings.Load(_f.Paths), store: true).Scan()).Name);
    }

    [Theory]
    [InlineData(false, "")]
    [InlineData(false, "   ")]
    [InlineData(true, "")]
    [InlineData(true, null)]
    public void Empty_input_restores_the_original_name(bool store, string? input)
    {
        if (!store) GameProfiles.AddManual(_settings, Exe());
        var original = store ? "Store Game" : "tequila";
        var game = Assert.Single(Library(_settings, store).Scan());
        GameProfiles.Rename(_settings, game, "Other", Save);
        game = Assert.Single(Library(_settings, store).Scan());

        Assert.Null(GameProfiles.Rename(_settings, game, input, Save));

        Assert.Equal(original, game.Name);
        Assert.Empty(_settings.CustomNames);
        Assert.Equal(original, Assert.Single(Library(AppSettings.Load(_f.Paths), store).Scan()).Name);
    }

    [Fact]
    public void The_name_is_trimmed_capped_and_an_unchanged_one_is_not_saved()
    {
        var game = Assert.Single(Library(_settings, store: true).Scan());
        var saves = 0;
        GameProfiles.Rename(_settings, game, "  Store Game  ", () => saves++);
        GameProfiles.Rename(_settings, game, "", () => saves++);
        Assert.Equal(0, saves);
        Assert.Empty(_settings.CustomNames);

        GameProfiles.Rename(_settings, game, "  New  ", () => saves++);
        Assert.Equal("New", game.Name);
        GameProfiles.Rename(_settings, game, new string('a', 100), () => saves++);
        Assert.Equal(new string('a', GameProfiles.MaxNameLength), game.Name);
        GameProfiles.Rename(_settings, game, new string('b', 79) + "\U0001F600", () => saves++);
        Assert.Equal(new string('b', 79), game.Name);
        Assert.Equal(3, saves);
    }

    [Fact]
    public void A_failed_save_keeps_the_old_name()
    {
        var game = Assert.Single(Library(_settings, store: true).Scan());
        GameProfiles.Rename(_settings, game, "First", Save);

        var error = GameProfiles.Rename(_settings, game, "Second", () => throw new IOException("disk full"));

        Assert.IsType<IOException>(error);
        Assert.Equal("First", game.Name);
        Assert.Equal("First", _settings.CustomNames["42"]);
    }

    [Theory]
    [InlineData("""{ "language": "en" }""")]
    [InlineData("""{ "customNames": null }""")]
    [InlineData("""{ "customNames": { "42": null, "43": "  " } }""")]
    public void Old_or_hand_edited_settings_load(string json)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_f.Paths.SettingsFile)!);
        File.WriteAllText(_f.Paths.SettingsFile, json);
        var settings = AppSettings.Load(_f.Paths);
        Assert.Empty(settings.CustomNames);
        Assert.Equal("Store Game", Assert.Single(Library(settings, store: true).Scan()).Name);
    }

    [Fact]
    public void Cover_search_and_the_library_search_still_use_the_original_name()
    {
        var game = new Game { Id = "42", Name = "Wallpaper Engine", Root = @"C:\x\bin", Store = GameStore.Steam };
        GameProfiles.Rename(_settings, game, "Zeta Sfondi", Save);

        Assert.Equal(["Zeta Sfondi", "Wallpaper64", "Wallpaper Engine"], CoverMatcher.Candidates(game, "Wallpaper64"));
        Assert.True(game.MatchesSearch("wallpaper"));
        Assert.True(game.MatchesSearch("zeta"));
        Assert.False(game.MatchesSearch("tequila"));
    }

    private sealed class Handler(Func<string, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            Calls++;
            return Task.FromResult(respond(request.RequestUri!.ToString()));
        }
    }

    private static readonly byte[] Jpeg =
        [0xFF, 0xD8, 0xFF, 0xC0, 0x00, 0x0B, 8, 0x00, 0x10, 0x00, 0x20, 1, 1, 0x11, 0, 0xFF, 0xD9];

    /// <summary>A Steam search that knows "First Title" (app 1) and "Second Title" (app 2).</summary>
    private static HttpResponseMessage Steam(string url) => new()
    {
        Content = !url.Contains("storesearch") ? new ByteArrayContent([.. Jpeg])
            : new StringContent(url.Contains("First") ? """{"items":[{"type":"app","name":"First Title","id":1}]}"""
                : url.Contains("Second") ? """{"items":[{"type":"app","name":"Second Title","id":2}]}""" : """{"items":[]}"""),
    };

    private Game Cover(string name) => new() { Id = "c1", Name = name, Root = Path.Combine(_f.Root, "x"), Store = GameStore.Manual };

    private CoverService Covers(Handler handler, HttpService http) => new(_f.Paths, http, Diagnostics.Log.Null);

    [Fact]
    public async Task A_new_name_searches_again_even_after_a_miss_or_an_earlier_match()
    {
        var handler = new Handler(Steam);
        using var http = new HttpService(_f.Paths, Diagnostics.Log.Null, handler);
        var covers = Covers(handler, http);
        var game = Cover("tequila");
        Assert.Null(await covers.ResolveAsync(game, default));          // cached "not found"

        GameProfiles.Rename(_settings, game, "First Title", Save);
        Assert.NotNull(await covers.ResearchAsync(game, default));
        GameProfiles.Rename(_settings, game, "Second Title", Save);
        Assert.NotNull(await covers.ResearchAsync(game, default));      // replaces the automatic one
        Assert.False(covers.NeedsSearch(game));
        Assert.NotNull(covers.CurrentHero(game));
        Assert.Contains("\"appId\": 2", File.ReadAllText(Path.Combine(_f.Paths.Covers, "apps.json")).Replace("AppId", "appId"));

        GameProfiles.Rename(_settings, game, "Nothing Known", Save);
        // Nothing found and "Second Title" is no name of this game any more: the exe icon again.
        Assert.Null(await covers.ResearchAsync(game, default));
        Assert.Null(covers.Current(game));
        Assert.False(covers.NeedsSearch(game));
    }

    [Fact]
    public async Task Offline_keeps_the_old_cover_and_searches_at_the_next_start()
    {
        var online = true;
        var handler = new Handler(url => online ? Steam(url) : new HttpResponseMessage(System.Net.HttpStatusCode.InternalServerError));
        using var http = new HttpService(_f.Paths, Diagnostics.Log.Null, handler);
        var covers = Covers(handler, http);
        var game = Cover("First Title");
        var first = await covers.ResolveAsync(game, default);
        Assert.NotNull(first);

        online = false;
        GameProfiles.Rename(_settings, game, "Second Title", Save);
        await covers.ResearchAsync(game, default);
        Assert.Equal(first, covers.Current(game));
        Assert.True(Covers(handler, http).NeedsSearch(game));

        online = true;
        Assert.NotNull(await Covers(handler, http).ResolveAsync(game, default));
        Assert.False(covers.NeedsSearch(game));
    }

    [Fact]
    public async Task A_cover_chosen_by_hand_is_kept()
    {
        var handler = new Handler(Steam);
        using var http = new HttpService(_f.Paths, Diagnostics.Log.Null, handler);
        var covers = Covers(handler, http);
        var game = Cover("tequila");
        var file = Path.Combine(_f.Root, "mine.jpg");
        Directory.CreateDirectory(_f.Root);
        File.WriteAllBytes(file, Jpeg);
        var mine = covers.SetCustom(game, file);

        GameProfiles.Rename(_settings, game, "First Title", Save);

        Assert.Equal(mine, await covers.ResearchAsync(game, default));
        Assert.Equal(mine, covers.Current(game));
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task A_renamed_game_is_still_found_in_the_RenoDX_catalog()
    {
        const string md = """
            | Game | Author | Download | Notes |
            |---|---|---|---|
            | Store Game | someone | [x64](https://github.com/clshortfuse/renodx/releases/download/snapshot/renodx-store.addon64) | |
            """;
        var handler = new Handler(_ => new() { Content = new StringContent(md) });
        using var http = new HttpService(_f.Paths, Diagnostics.Log.Null, handler);
        var services = new Services(_f.Paths, _settings, _f.Store, _f.States, _f.Engine, http, Diagnostics.Log.Null);
        var exe = _f.GameFile("Game.exe", "MZ-not-really");
        var game = new Game { Id = "g1", Name = "Store Game", Root = _f.Game, Exe = exe, Store = GameStore.Steam };
        GameProfiles.Rename(_settings, game, "Zeta", Save);

        var hdr = ComponentCatalog.Get("renodx-hdr");
        Assert.Null(await hdr.UnavailableReasonAsync(new GameContext(game, services, new GpuInfo("RTX 4080", "600.0", 40)), default));
    }

    [Fact]
    public void Deleting_a_manual_profile_forgets_the_custom_name_a_store_game_keeps_it()
    {
        GameProfiles.AddManual(_settings, Exe());
        var manual = Assert.Single(Library(_settings).Scan());
        var store = new Game { Id = "42", Name = "Store Game", Root = _f.Game, Store = GameStore.Steam };
        GameProfiles.Rename(_settings, manual, "A", Save);
        GameProfiles.Rename(_settings, store, "B", Save);

        GameProfiles.Delete(_settings, manual, modsLeftInGame: false);
        GameProfiles.Delete(_settings, store, modsLeftInGame: false);

        Assert.Equal("42", Assert.Single(_settings.CustomNames).Key);
        Assert.Equal("B", Assert.Single(GameProfiles.Hidden(_settings)).Name);
    }
}
