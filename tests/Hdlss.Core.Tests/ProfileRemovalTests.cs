using Hdlss.Core.Components;
using Hdlss.Core.Games;
using Hdlss.Core.Hardware;
using Hdlss.Core.IO;
using Hdlss.Core.Net;
using Hdlss.Core.Settings;
using Hdlss.Core.Transactions;
using Xunit;

namespace Hdlss.Core.Tests;

/// <summary>«Elimina profilo»: list edits (manual / store / hidden) and the "remove the mods first" flow.</summary>
[Collection("Services")]
public class ProfileRemovalTests : IDisposable
{
    private readonly Fixture _f = new();
    private readonly HttpService _http;
    private readonly AppSettings _settings = new();
    private readonly Services _services;
    private readonly ComponentService _service;

    public ProfileRemovalTests()
    {
        _http = new HttpService(_f.Paths, Diagnostics.Log.Null);
        _settings.Profile("g1").ApiOverride = GraphicsApi.DX12;
        _services = new Services(_f.Paths, _settings, _f.Store, _f.States, _f.Engine, _http, Diagnostics.Log.Null);
        _service = new ComponentService(_services);
    }

    public void Dispose() { _http.Dispose(); _f.Dispose(); }

    private string Exe(string rel)
    {
        var path = _f.GameFile(rel);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, FakePe.Build("Game", "1.0.0"));
        return path;
    }

    private Game StoreGame(string id = "g1") => new() { Id = id, Name = "Store Game", Root = _f.Game, Exe = Exe("Game.exe"), Store = GameStore.Steam };

    private GameLibrary Library(params Game[] store) =>
        new(_settings, Diagnostics.Log.Null) { StoreScanOverride = () => store.Select(g => new Game { Id = g.Id, Name = g.Name, Root = g.Root, Store = g.Store }).ToList() };

    // ── List edits ──

    [Fact]
    public void A_manual_game_is_removed_from_the_list_and_can_be_added_again()
    {
        var exe = Exe("bin/Manual.exe");
        var id = GameProfiles.AddManual(_settings, exe);
        var game = Assert.Single(Library().Scan());
        Assert.Equal(id, game.Id);
        _settings.Profile(id).AllowAntiCheat = true;

        GameProfiles.Delete(_settings, game, modsLeftInGame: false);
        Assert.Empty(_settings.ManualGames);
        Assert.Empty(_settings.HiddenGames);
        Assert.False(_settings.Profiles.ContainsKey(id));   // anti-cheat unlock goes with the profile
        Assert.Empty(Library().Scan());

        Assert.Equal(id, GameProfiles.AddManual(_settings, exe));
        Assert.Equal(id, Assert.Single(Library().Scan()).Id);
        Assert.False(ComponentService.Unlocked(_settings, id));
    }

    [Fact]
    public void A_store_game_is_hidden_and_stays_away_after_a_rescan_until_shown_again()
    {
        var game = StoreGame();
        Assert.Single(Library(game).Scan());
        _settings.Profile(game.Id).AllowAntiCheat = true;

        GameProfiles.Delete(_settings, game, modsLeftInGame: false);
        Assert.Empty(Library(game).Scan());
        Assert.Empty(Library(game).Scan());
        var hidden = Assert.Single(GameProfiles.Hidden(_settings));
        Assert.Equal(("g1", "Store Game", _f.Game), (hidden.Id, hidden.Name, hidden.Root));
        Assert.False(ComponentService.Unlocked(_settings, game.Id));

        Assert.True(GameProfiles.Unhide(_settings, game.Id));
        Assert.Empty(GameProfiles.Hidden(_settings));
        Assert.Equal("g1", Assert.Single(Library(game).Scan()).Id);
    }

    [Fact]
    public void Adding_an_exe_of_a_hidden_store_game_shows_that_game_instead_of_a_duplicate()
    {
        var game = StoreGame();
        GameProfiles.Delete(_settings, game, modsLeftInGame: false);

        var id = GameProfiles.AddManual(_settings, Exe("Binaries/Win64/Game-Win64-Shipping.exe"));
        Assert.Equal("g1", id);
        Assert.Empty(_settings.ManualGames);
        Assert.Empty(_settings.HiddenGames);
        Assert.Equal("g1", Assert.Single(Library(game).Scan()).Id);
    }

    [Fact]
    public void Last_game_is_cleared_and_leaving_the_mods_keeps_the_game_choices()
    {
        var game = StoreGame();
        _settings.LastGameId = "g1";
        _settings.Profile("g1").Target = "Game.exe";
        _settings.Profile("g1").AllowAntiCheat = true;
        GameProfiles.Delete(_settings, game, modsLeftInGame: true);
        Assert.Null(_settings.LastGameId);
        Assert.Equal("Game.exe", _settings.Profile("g1").Target);
        Assert.True(ComponentService.Unlocked(_settings, "g1"));

        _settings.LastGameId = "other";
        GameProfiles.Delete(_settings, game, false);
        Assert.Equal("other", _settings.LastGameId);
    }

    [Fact]
    public void A_library_folder_that_was_hidden_does_not_capture_other_games()
    {
        // A store "game" whose root holds other games (bad manifest): only its own layout un-hides it.
        var library = StoreGame();
        GameProfiles.Delete(_settings, library, false);
        _settings.HiddenGameInfo[0].Exe = "";

        var other = GameProfiles.AddManual(_settings, Exe("OtherGame/OtherGame.exe"));
        Assert.StartsWith("manual-", other);
        Assert.Contains("g1", _settings.HiddenGames);

        var deep = GameProfiles.AddManual(_settings, Exe("OtherGame/bin/Tool.exe"));
        Assert.StartsWith("manual-", deep);
        Assert.Contains("g1", _settings.HiddenGames);
    }

    [Fact]
    public void A_closer_known_game_root_keeps_the_exe_for_that_game()
    {
        var game = StoreGame();
        GameProfiles.Delete(_settings, game, false);
        _settings.HiddenGameInfo[0].Exe = "";
        var exe = Exe("bin/Other.exe");   // bin folder of the hidden game… but a listed game lives right there
        var id = GameProfiles.AddManual(_settings, exe, [Path.Combine(_f.Game, "bin")]);
        Assert.StartsWith("manual-", id);
        Assert.Contains("g1", _settings.HiddenGames);
    }

    [Theory]
    [InlineData("Root.exe")]
    [InlineData("bin/Game64.exe")]
    [InlineData("Project/Binaries/Win64/Project-Win64-Shipping.exe")]
    public void The_hidden_games_own_layout_un_hides_it(string rel)
    {
        var game = StoreGame();
        GameProfiles.Delete(_settings, game, false);
        _settings.HiddenGameInfo[0].Exe = "";
        Assert.Equal("g1", GameProfiles.AddManual(_settings, Exe(rel)));
        Assert.Empty(_settings.HiddenGames);
    }

    [Fact]
    public void The_hidden_games_own_exe_un_hides_it_wherever_it_is()
    {
        var game = StoreGame();
        game.Exe = Exe("deep/inside/Launcher/RealGame.exe");
        GameProfiles.Delete(_settings, game, false);
        Assert.Equal("g1", GameProfiles.AddManual(_settings, game.Exe));
    }

    [Fact]
    public void A_manual_game_whose_exe_is_gone_is_still_listed_and_can_be_deleted()
    {
        var exe = Exe("gone/Gone.exe");
        var id = GameProfiles.AddManual(_settings, exe);
        _settings.ManualGames[0].Name = "Gone Game";
        Directory.Delete(Path.GetDirectoryName(exe)!, true);
        _settings.ManualGames.Add(new ManualGameEntry { Exe = @"Q:\no\such\drive\Game.exe", Name = "Unplugged" });

        var library = Library();
        var games = library.Scan();
        Assert.Equal(2, games.Count);
        var gone = games.Single(g => g.Id == id);
        Assert.Equal("Gone Game", gone.Name);
        Assert.NotNull(gone.MissingReason);
        Assert.False(gone.HasExe);
        foreach (var g in games)
        {
            library.Resolve(g);   // no crash, nothing resolved
            Assert.Equal("", g.Exe);
            Assert.Equal(GameBadge.NoExe, GameSummary.Compute(g, _services).Badge);
            Assert.Throws<BlockedException>(() => Context(g));
        }

        GameProfiles.Delete(_settings, gone, false);
        Assert.Equal("Unplugged", Assert.Single(Library().Scan()).Name);
    }

    [Fact]
    public async Task Without_a_readable_game_folder_the_profile_is_still_deleted()
    {
        var game = StoreGame();
        var left = await ProfileRemoval.DeleteProfileAsync(_settings, _service, game, null, removeMods: true,
            (_, _, _) => throw new InvalidOperationException("nothing to remove"), null, default);
        Assert.False(left);
        Assert.Contains("g1", _settings.HiddenGames);
    }

    [Fact]
    public void A_failed_save_puts_the_settings_back()
    {
        var game = StoreGame();
        _settings.LastGameId = "g1";
        var before = _settings.Clone();
        GameProfiles.Delete(_settings, game, false);

        var error = GameProfiles.Commit(_settings, before, () => throw new IOException("disk full"));
        Assert.IsType<IOException>(error);
        Assert.Empty(_settings.HiddenGames);
        Assert.Equal("g1", _settings.LastGameId);
        Assert.Equal(GraphicsApi.DX12, _settings.Profile("g1").ApiOverride);

        GameProfiles.Delete(_settings, game, false);
        Assert.Null(GameProfiles.Commit(_settings, _settings.Clone(), () => _settings.Save(_f.Paths)));
        Assert.Contains("g1", AppSettings.Load(_f.Paths).HiddenGames);
    }

    [Fact]
    public void Null_lists_in_a_hand_edited_settings_file_become_empty()
    {
        File.WriteAllText(_f.Paths.SettingsFile, """
            { "language": null, "extraSteamLibraries": null, "extraXboxLibraries": null, "manualGames": [null, { "exe": null, "name": "x" }],
              "hiddenGames": null, "hiddenGameInfo": [null, { "id": "a", "name": null }], "profiles": null }
            """);
        var s = AppSettings.Load(_f.Paths);
        Assert.Empty(s.ExtraSteamLibraries);
        Assert.Empty(s.ExtraXboxLibraries);
        Assert.Empty(s.ManualGames);
        Assert.Empty(s.HiddenGames);
        Assert.Equal("", Assert.Single(s.HiddenGameInfo).Name);
        Assert.Empty(s.Profiles);
        Assert.Equal("it", s.Language);
        Assert.Empty(GameProfiles.Hidden(s));
        Assert.Empty(new GameLibrary(s, Diagnostics.Log.Null) { StoreScanOverride = () => [] }.Scan());
        GameProfiles.Delete(s, StoreGame("z"), false);
        Assert.Equal("z", Assert.Single(GameProfiles.Hidden(s)).Id);
    }

    // ── Remove the mods first ──

    private GameContext Context(Game game) => new(game, _services, new GpuInfo("RTX 4080", "600.0", 40));

    private void Install(string component, params (string Rel, string Content)[] files)
    {
        var b = _f.Builder(component);
        foreach (var (rel, content) in files) b.AddFile(rel, _f.PayloadFile(Guid.NewGuid().ToString("N"), content));
        _f.Engine.Apply(b.Build());
    }

    /// <summary>ReShade (over the game's own dxgi.dll) plus a downloaded add-on that needs it.</summary>
    private Game GameWithMods()
    {
        var game = StoreGame();
        _f.GameFile("dxgi.dll", "the game's own dxgi");
        _f.GameFile("readme.txt", "game file");
        return game;
    }

    private void InstallMods()
    {
        Install(ReShadeComponent.ComponentId, ("dxgi.dll", "reshade loader"), ("ReShade.ini", "[GENERAL]"));
        Install(ReShadeAddonComponent.ComponentId, ("my-addon.addon64", "addon"));
    }

    private Dictionary<string, string> Snapshot() =>
        Directory.EnumerateFileSystemEntries(_f.Game, "*", SearchOption.AllDirectories)
            .ToDictionary(p => Path.GetRelativePath(_f.Game, p), p => File.Exists(p) ? FileHash.OfFile(p) : "<dir>", StringComparer.OrdinalIgnoreCase);

    [Fact]
    public async Task Removing_the_mods_first_restores_the_folder_and_then_deletes_the_profile()
    {
        var game = GameWithMods();
        var before = Snapshot();
        InstallMods();
        var ctx = Context(game);
        Assert.Equal(2, ProfileRemoval.InstalledCount(ctx));
        Assert.Equal(ReShadeAddonComponent.ComponentId, ProfileRemoval.Next(ctx));   // the add-on before ReShade

        var order = new List<string>();
        var plain = ProfileRemoval.Plain(_service);
        var left = await ProfileRemoval.DeleteProfileAsync(_settings, _service, game, ctx, removeMods: true,
            (c, id, t) => { order.Add(id); return plain(c, id, t); }, null, default);

        Assert.False(left);
        Assert.Equal([ReShadeAddonComponent.ComponentId, ReShadeComponent.ComponentId], order);
        Assert.Equal(before, Snapshot());
        Assert.Equal(0, ProfileRemoval.InstalledCount(ctx));
        Assert.Contains("g1", _settings.HiddenGames);
        Assert.False(_settings.Profiles.ContainsKey("g1"));
    }

    [Fact]
    public async Task A_failed_removal_keeps_the_profile()
    {
        var game = GameWithMods();
        InstallMods();
        File.WriteAllText(_f.GameFile("dxgi.dll"), "changed by another program");   // ReShade's removal refuses this
        var ctx = Context(game);

        await Assert.ThrowsAnyAsync<HdlssException>(() =>
            ProfileRemoval.DeleteProfileAsync(_settings, _service, game, ctx, true, ProfileRemoval.Plain(_service), null, default));

        Assert.Empty(_settings.HiddenGames);
        Assert.True(_settings.Profiles.ContainsKey("g1"));
        Assert.True(ctx.Installed(ReShadeComponent.ComponentId));
        Assert.False(ctx.Installed(ReShadeAddonComponent.ComponentId));   // removed before the failure, atomically
        Assert.False(File.Exists(_f.GameFile("my-addon.addon64")));
    }

    [Fact]
    public async Task A_cancelled_removal_keeps_the_profile()
    {
        var game = GameWithMods();
        InstallMods();
        var ctx = Context(game);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ProfileRemoval.DeleteProfileAsync(_settings, _service, game, ctx, true, (_, _, _) => throw new OperationCanceledException(), null, default));
        Assert.Empty(_settings.HiddenGames);
        Assert.Equal(2, ProfileRemoval.InstalledCount(ctx));
    }

    [Fact]
    public async Task Leaving_the_mods_keeps_files_and_state()
    {
        var game = GameWithMods();
        InstallMods();
        var withMods = Snapshot();
        var ctx = Context(game);

        var left = await ProfileRemoval.DeleteProfileAsync(_settings, _service, game, ctx, removeMods: false,
            (_, _, _) => throw new InvalidOperationException("nothing is removed"), null, default);

        Assert.True(left);
        Assert.Equal(withMods, Snapshot());
        Assert.Equal(2, _f.States.Load("g1", _f.Game).Components.Count);
        Assert.Contains("g1", _settings.HiddenGames);
        Assert.True(_settings.Profiles.ContainsKey("g1"));
    }
}
