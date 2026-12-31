using Hdlss.Core.Games;
using Hdlss.Core.Settings;
using Xunit;

namespace Hdlss.Core.Tests;

/// <summary>
/// The Bloodborne PC port layout (launchers in the root, the game and a larger co-op build in bin): the
/// executable the user picks always wins over the size guess, also after a restart.
/// </summary>
public class ChosenExecutableTests : IDisposable
{
    private readonly Fixture _f = new();
    private readonly AppSettings _settings = new();

    public ChosenExecutableTests()
    {
        Exe("Bloodborne.exe", 5_065_862);
        Exe("Play Bloodborne.exe", 93_184);
        Exe(@"bin\bb-probe.exe", 18_691_584);
        Exe(@"bin\bb-probe-seamless.exe", 24_445_440);
        Exe(@"bin\bb-gpu-capabilities.exe", 167_936);
    }

    public void Dispose() => _f.Dispose();

    private string Full(string rel) => Path.Combine(_f.Game, rel);

    private void Exe(string rel, long size)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Full(rel))!);
        using var file = File.Create(Full(rel));
        file.Write(FakePe.Build("Bloodborne", "1.0.0"));
        file.SetLength(size);
    }

    private GameLibrary Library(params Game[] store) => new(_settings, Diagnostics.Log.Null)
    {
        StoreScanOverride = () => store.Select(g => new Game { Id = g.Id, Name = g.Name, Root = g.Root, Store = g.Store }).ToList(),
    };

    /// <summary>What a fresh start does: settings from disk, rescan, resolve.</summary>
    private Game Restart(string id, params Game[] store)
    {
        _settings.Save(_f.Paths);
        var library = new GameLibrary(AppSettings.Load(_f.Paths), Diagnostics.Log.Null) { StoreScanOverride = Library(store).StoreScanOverride };
        var game = library.Scan().Single(g => g.Id == id);
        library.Resolve(game);
        return game;
    }

    [Fact]
    public void Saving_the_executable_dialog_of_a_manual_game_does_not_swap_in_the_largest_exe()
    {
        var id = GameProfiles.AddManual(_settings, Full("Bloodborne.exe"));
        var library = Library();
        var game = Assert.Single(library.Scan());

        game.Exe = "";   // what the app does after «Eseguibile e API…» → Save, before resolving again
        library.Resolve(game);

        Assert.Equal(("Bloodborne", id, Full("Bloodborne.exe")), (game.Name, game.Id, game.Exe));
        Assert.Empty(game.Warnings);
    }

    [Fact]
    public void The_executable_picked_in_the_dialog_sticks_for_a_manual_game()
    {
        var id = GameProfiles.AddManual(_settings, Full("Bloodborne.exe"));
        var library = Library();
        var game = Assert.Single(library.Scan());

        GameProfiles.ChooseExecutable(_settings, id, @"bin\bb-probe.exe");
        game.Exe = "";
        library.Resolve(game);

        Assert.Equal(Full(@"bin\bb-probe.exe"), game.Exe);
        Assert.Equal(Full(@"bin\bb-probe.exe"), Restart(id).Exe);
    }

    [Fact]
    public void Adding_the_same_exe_again_drops_an_older_choice()
    {
        var id = GameProfiles.AddManual(_settings, Full(@"bin\bb-probe.exe"));
        GameProfiles.ChooseExecutable(_settings, id, @"bin\bb-probe-seamless.exe");

        Assert.Equal(id, GameProfiles.AddManual(_settings, Full(@"bin\bb-probe.exe")));

        Assert.Equal(Full(@"bin\bb-probe.exe"), Restart(id).Exe);
    }

    [Theory]
    [InlineData(@"bin\bb-probe.exe")]
    [InlineData("Bloodborne.exe")]
    public void Adding_an_exe_of_a_hidden_game_shows_it_with_that_exe(string picked)
    {
        var store = new Game { Id = "gog-1", Name = "Bloodborne", Root = _f.Game, Store = GameStore.Gog };
        var shown = Assert.Single(Library(store).Scan());
        Library(store).Resolve(shown);
        Assert.Equal(Full(@"bin\bb-probe-seamless.exe"), shown.Exe);   // the size guess
        GameProfiles.Delete(_settings, shown, modsLeftInGame: false);

        Assert.Equal("gog-1", GameProfiles.AddManual(_settings, Full(picked)));

        var game = Restart("gog-1", store);
        Assert.Equal(Full(picked), game.Exe);
        Assert.Empty(game.Warnings);
    }

    [Fact]
    public void A_picked_helper_tool_is_not_replaced_either()
    {
        Exe(@"bin\7za.exe", 100_000);
        var store = new Game { Id = "gog-1", Name = "Bloodborne", Root = _f.Game, Store = GameStore.Gog };
        GameProfiles.ChooseExecutable(_settings, "gog-1", @"bin\7za.exe");

        Assert.Equal(Full(@"bin\7za.exe"), Restart("gog-1", store).Exe);
    }
}
