using Hdlss.Core.Components;
using Hdlss.Core.Games;
using Hdlss.Core.Hardware;
using Hdlss.Core.IO;
using Hdlss.Core.Net;
using Hdlss.Core.Settings;
using Hdlss.Core.Text;
using Hdlss.Core.Transactions;
using Xunit;

namespace Hdlss.Core.Tests;

[Collection("Services")]
public class ReShadeAddonTests : IDisposable
{
    private readonly Fixture _f = new();
    private readonly HttpService _http;
    private readonly Services _services;
    private readonly ReShadeAddonComponent _comp = (ReShadeAddonComponent)ComponentCatalog.Get(ReShadeAddonComponent.ComponentId);

    public ReShadeAddonTests()
    {
        _http = new HttpService(_f.Paths, Diagnostics.Log.Null);
        var settings = new AppSettings();
        settings.Profile("g1").ApiOverride = GraphicsApi.DX12;
        _services = new Services(_f.Paths, settings, _f.Store, _f.States, _f.Engine, _http, Diagnostics.Log.Null);
    }

    public void Dispose() { _http.Dispose(); _f.Dispose(); }

    private GameContext Context()
    {
        var exe = _f.GameFile("Game.exe", "MZ-not-really");
        var game = new Game { Id = "g1", Name = "Test", Root = _f.Game, Exe = exe, Store = GameStore.Manual };
        return new GameContext(game, _services, new GpuInfo("RTX 4080", "600.0", 40));
    }

    private GameContext Context2(GameContext ctx) => new(ctx.Game, _services, new GpuInfo("RTX 4080", "600.0", 40));

    private void FakeReShade() =>
        File.WriteAllBytes(Path.Combine(_f.Game, "dxgi.dll"), FakePe.Build("ReShade", "6.8.0", "LoadFromDllMain"));

    /// <summary>A downloaded add-on: "&lt;name&gt;.addon64" plus, optionally, its sibling folder.</summary>
    private string Download(string name, params (string Rel, string Content)[] folder)
    {
        var dir = Path.Combine(_f.Root, "downloads", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var addon = Path.Combine(dir, name);
        File.WriteAllBytes(addon, FakePe.Build("Some Add-on", "1.0.0"));
        var baseName = Path.GetFileNameWithoutExtension(name);
        foreach (var (rel, content) in folder)
        {
            var path = Path.Combine(dir, baseName, rel.Replace('/', '\\'));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }
        return addon;
    }

    private ChangePlan Plan(string file) => _comp.PlanImportAsync(Context(), file, null, default).GetAwaiter().GetResult();

    private Dictionary<string, string> Snapshot() =>
        Directory.EnumerateFileSystemEntries(_f.Game, "*", SearchOption.AllDirectories)
            .ToDictionary(p => Path.GetRelativePath(_f.Game, p), p => File.Exists(p) ? FileHash.OfFile(p) : "<dir>", StringComparer.OrdinalIgnoreCase);

    [Fact]
    public async Task The_hdr_import_button_sends_other_addons_to_this_card()
    {
        FakeReShade();
        var service = new ComponentService(_services);
        var hdr = ComponentCatalog.Get(RenoDxHdrComponent.ComponentId);
        var ctx = Context();
        File.WriteAllBytes(ctx.Game.Exe, FakePe.Build("Game", "1.0.0"));
        var plan = await service.PlanImportAsync(Context2(ctx), hdr, Download("larp-hdr.addon64"), null, default);
        Assert.Equal(ReShadeAddonComponent.ComponentId, plan.ComponentId);
        Assert.Contains("larp-hdr.addon64", plan.Files.Select(f => f.Path));
        Assert.Contains(_comp.Name, plan.Notes[0]);
    }

    [Fact]
    public void Import_copies_the_addon_and_its_folder_and_removal_restores_the_game()
    {
        FakeReShade();
        _f.GameFile("poe2-enhanced.addon64", "old copy placed by hand");
        Context();   // creates Game.exe before the snapshot
        var before = Snapshot();

        var file = Download("poe2-enhanced.addon64",
            ("poe2-enhanced-core.dll", "core"), ("poe2-enhanced.manifest", "manifest"), ("shaders/PassUi_Draw.hlsl", "hlsl"));
        var plan = Plan(file);
        var paths = plan.Files.Select(f => f.Path).ToList();
        Assert.Contains("poe2-enhanced.addon64", paths);
        Assert.Contains("poe2-enhanced/poe2-enhanced-core.dll", paths);
        Assert.Contains("poe2-enhanced/poe2-enhanced.manifest", paths);
        Assert.Contains("poe2-enhanced/shaders/PassUi_Draw.hlsl", paths);
        Assert.Equal(4, paths.Count);
        _f.Engine.Apply(plan);

        Assert.Equal("hlsl", _f.Read("poe2-enhanced/shaders/PassUi_Draw.hlsl"));
        Assert.True(PeFile.IsPe64(_f.GameFile("poe2-enhanced.addon64")));
        var record = _f.State().Get(ReShadeAddonComponent.ComponentId)!;
        Assert.Equal(["poe2-enhanced.addon64"], ReShadeAddonComponent.Installed(record));
        Assert.Contains("poe2-enhanced.addon64", _comp.Detect(Context()).Detail);

        _f.Engine.Apply(_f.Removal(ReShadeAddonComponent.ComponentId));
        Assert.Equal(before, Snapshot());
        Assert.Equal("old copy placed by hand", _f.Read("poe2-enhanced.addon64"));
        Assert.Null(_f.State().Get(ReShadeAddonComponent.ComponentId));
    }

    [Fact]
    public void Addon_goes_to_the_ReShade_AddonPath()
    {
        FakeReShade();
        _f.GameFile("ReShade.ini", "[ADDON]\nAddonPath=.\\addons\n");
        _f.Engine.Apply(Plan(Download("cool.addon64", ("data.bin", "x"))));
        Assert.True(File.Exists(_f.GameFile("addons/cool.addon64")));
        Assert.Equal("x", _f.Read("addons/cool/data.bin"));
    }

    [Theory]
    [InlineData("renodx-poe2.addon64", "RenoDX HDR")]
    [InlineData("RenoDX-dlss5.addon64", "RenoDX HDR")]
    [InlineData("dlss5-nr.addon64", "DLSS5 NR")]
    [InlineData("dlss5-nr-custom.addon64", "DLSS5 NR")]
    public void Addons_of_other_cards_are_refused_with_the_card_to_use(string name, string card)
    {
        FakeReShade();
        var ex = Assert.Throws<HdlssException>(() => Plan(Download(name)));
        Assert.Contains(name, ex.Message);
        Assert.Contains(card, ex.Message);
    }

    [Fact]
    public void A_renamed_DLSS5_NR_addon_is_recognised_by_content()
    {
        FakeReShade();
        var file = Download("my-mod.addon64");
        File.WriteAllBytes(file, FakePe.Build("DLSS5 NR", "12.9.9"));
        var ex = Assert.Throws<HdlssException>(() => Plan(file));
        Assert.Contains("DLSS5 NR", ex.Message);
    }

    [Fact]
    public void Non_x64_files_and_other_extensions_are_refused()
    {
        FakeReShade();
        var text = Path.Combine(_f.Payload, "fake.addon64");
        File.WriteAllText(text, "not a dll");
        var ex = Assert.Throws<HdlssException>(() => Plan(text));
        Assert.Equal(Tx.Get("rsa.err.notX64", "fake.addon64"), ex.Message);

        var dll = Path.Combine(_f.Payload, "other.dll");
        File.WriteAllBytes(dll, FakePe.Build("Some Add-on", "1.0.0"));
        Assert.Equal(Tx.Get("rsa.err.pick"), Assert.Throws<HdlssException>(() => Plan(dll)).Message);

        // a 64-bit ".addon" is accepted
        var plain = Download("plain.addon");
        Assert.Contains("plain.addon", Plan(plain).Files.Select(f => f.Path));
    }

    [Fact]
    public void Needs_one_ReShade_with_addon_support()
    {
        Assert.Contains(Tx.Get("addon.noReshade"), _comp.Blockers(Context()));
        FakeReShade();
        Assert.Empty(_comp.Blockers(Context()));
    }

    [Fact]
    public async Task Import_only_no_download()
    {
        Assert.True(((ILocalImport)_comp).ImportOnly);
        Assert.True(_comp.NeedsReShade);
        await Assert.ThrowsAsync<HdlssException>(() => _comp.PlanInstallAsync(Context(), new Dictionary<string, string>(), null, default));
    }

    [Fact]
    public void A_second_addon_keeps_the_first_and_a_reimport_updates_only_itself()
    {
        FakeReShade();
        Context();
        var before = Snapshot();
        _f.Engine.Apply(Plan(Download("alpha.addon64", ("a1.dll", "a1"), ("a2.dll", "a2"))));

        var second = Plan(Download("beta.addon64", ("b.dll", "b")));
        Assert.DoesNotContain(second.Files, f => f.Release || f.IsDelete);
        Assert.Contains(second.Notes, n => n.Contains("alpha.addon64"));
        _f.Engine.Apply(second);

        var record = _f.State().Get(ReShadeAddonComponent.ComponentId)!;
        Assert.Equal(["alpha.addon64", "beta.addon64"], ReShadeAddonComponent.Installed(record));
        Assert.Equal("alpha.addon64, beta.addon64", record.Version);
        foreach (var p in new[] { "alpha.addon64", "alpha/a1.dll", "alpha/a2.dll", "beta.addon64", "beta/b.dll" })
            Assert.NotNull(record.FindFile(p));

        // alpha again, a newer build without a2.dll: a2.dll goes, beta stays untouched
        var update = Plan(Download("alpha.addon64", ("a1.dll", "a1-new")));
        Assert.Single(update.Files, f => f.Path == "alpha/a2.dll" && f.Release);
        Assert.DoesNotContain(update.Files, f => f.Path.StartsWith("beta", StringComparison.OrdinalIgnoreCase));
        _f.Engine.Apply(update);
        record = _f.State().Get(ReShadeAddonComponent.ComponentId)!;
        Assert.Equal(["beta.addon64", "alpha.addon64"], ReShadeAddonComponent.Installed(record));
        Assert.Equal("a1-new", _f.Read("alpha/a1.dll"));
        Assert.False(File.Exists(_f.GameFile("alpha/a2.dll")));
        Assert.Equal("b", _f.Read("beta/b.dll"));

        // removing the card takes every add-on away
        _f.Engine.Apply(_f.Removal(ReShadeAddonComponent.ComponentId));
        Assert.Equal(before, Snapshot());
    }

    [Fact]
    public void A_file_owned_by_another_component_is_not_overwritten()
    {
        FakeReShade();
        var b = _f.Builder("other");
        b.AddFile("shared.addon64", _f.PayloadFile("x", "owned"));
        _f.Engine.Apply(b.Build());
        Assert.Throws<BlockedException>(() => Plan(Download("shared.addon64")));
    }

    [Fact]
    public void Files_already_in_the_game_identical_and_unmanaged_get_a_note_and_stay_after_removal()
    {
        FakeReShade();
        var file = Download("poe2-enhanced.addon64", ("core.dll", "core"), ("shaders/a.hlsl", "hlsl"));
        // The user had copied the add-on and one file of its folder by hand already.
        File.Copy(file, _f.GameFile("poe2-enhanced.addon64"));
        _f.GameFile("poe2-enhanced/core.dll", "core");

        var plan = Plan(file);
        Assert.Contains(Tx.Get("rsa.note.already", "poe2-enhanced.addon64, " + Tx.Get("rsa.note.alreadyFolder", 1, "poe2-enhanced")), plan.Notes);
        _f.Engine.Apply(plan);
        _f.Engine.Apply(_f.Removal(ReShadeAddonComponent.ComponentId));

        Assert.True(File.Exists(_f.GameFile("poe2-enhanced.addon64")));
        Assert.Equal("core", _f.Read("poe2-enhanced/core.dll"));
        Assert.False(File.Exists(_f.GameFile("poe2-enhanced/shaders/a.hlsl")));
    }

    [Fact]
    public void No_already_note_for_a_fresh_or_different_file()
    {
        FakeReShade();
        _f.GameFile("poe2-enhanced.addon64", "older build");
        var plan = Plan(Download("poe2-enhanced.addon64", ("core.dll", "core")));
        var marker = Tx.Get("rsa.note.already", "\u0001");
        var prefix = marker[..marker.IndexOf('\u0001')];
        Assert.DoesNotContain(plan.Notes, n => n.StartsWith(prefix));
    }

    [Fact]
    public void A_sibling_folder_that_is_a_junction_is_refused()
    {
        FakeReShade();
        var file = Download("linked.addon64");
        var target = Path.Combine(_f.Root, "elsewhere");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "core.dll"), "core");
        var link = Path.Combine(Path.GetDirectoryName(file)!, "linked");
        var mklink = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })!;
        mklink.WaitForExit();
        try
        {
            Assert.True(new DirectoryInfo(link).Attributes.HasFlag(FileAttributes.ReparsePoint), "junction not created");
            var ex = Assert.Throws<HdlssException>(() => Plan(file));
            Assert.Equal(Tx.Get("rsa.err.junction", "linked"), ex.Message);
        }
        finally { if (Directory.Exists(link)) Directory.Delete(link); }   // removes the link only, before the fixture cleanup
    }

    [Fact]
    public void A_junction_inside_the_addon_folder_is_refused_and_named()
    {
        FakeReShade();
        var file = Download("nested.addon64", ("core.dll", "core"));
        var target = Path.Combine(_f.Root, "elsewhere2");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "a.hlsl"), "hlsl");
        var link = Path.Combine(Path.GetDirectoryName(file)!, "nested", "shaders");
        var mklink = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })!;
        mklink.WaitForExit();
        try
        {
            Assert.True(new DirectoryInfo(link).Attributes.HasFlag(FileAttributes.ReparsePoint), "junction not created");
            var ex = Assert.Throws<HdlssException>(() => Plan(file));
            Assert.Equal(Tx.Get("rsa.err.nestedLinks", "nested", "shaders"), ex.Message);
        }
        finally { if (Directory.Exists(link)) Directory.Delete(link); }
    }
}
