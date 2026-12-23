using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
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

/// <summary>32-bit games, DirectX 9/10 and OpenGL: detection, ReShade, GITC Uplift, and refusal of everything else.</summary>
[Collection("Services")]
public class LegacyGameTests : IDisposable
{
    private const string Gitc = RenoDxNrComponent.ComponentId, ReShade = ReShadeComponent.ComponentId;
    private readonly Fixture _f = new();
    private readonly Dictionary<string, byte[]> _web = new();
    private readonly HttpService _http;
    private readonly Services _services;

    private sealed class Handler(Dictionary<string, byte[]> web) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel) =>
            Task.FromResult(web.TryGetValue(request.RequestUri!.ToString(), out var body)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    public LegacyGameTests()
    {
        _http = new HttpService(_f.Paths, Diagnostics.Log.Null, new Handler(_web));
        _services = new Services(_f.Paths, new AppSettings(), _f.Store, _f.States, _f.Engine, _http, Diagnostics.Log.Null);
        _web["https://reshade.me/"] = "<a href=\"/downloads/ReShade_Setup_6.8.0_Addon.exe\">"u8.ToArray();
        _web["https://reshade.me/downloads/ReShade_Setup_6.8.0_Addon.exe"] = Setup(true);
    }

    public void Dispose() { _http.Dispose(); _f.Dispose(); }

    private static byte[] Zip(params (string Name, byte[] Data)[] files)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, data) in files) { using var s = zip.CreateEntry(name).Open(); s.Write(data); }
        return ms.ToArray();
    }

    private static byte[] ReShadeDll(bool x86) => FakePe.Build("ReShade", "6.8.0", "ReShadeRegisterAddon LoadFromDllMain", x86);

    private static byte[] Setup(bool with32) =>
        [.. "MZ setup stub"u8, .. Zip([("ReShade64.dll", ReShadeDll(false)), .. with32 ? new[] { ("ReShade32.dll", ReShadeDll(true)) } : []])];

    private GameContext Context(bool x86, params string[] imports)
    {
        var exe = _f.GameFile("Game.exe");
        File.WriteAllBytes(exe, FakePe.Program(x86, imports));
        return new GameContext(new Game { Id = "g1", Name = "Old game", Root = _f.Game, Exe = exe, Store = GameStore.Manual },
            _services, new GpuInfo("RTX 4080", "620.0", 40));
    }

    private async Task<ChangePlan> Install(GameContext ctx, string id = ReShade)
    {
        var plan = await new ComponentService(_services).PlanInstallAsync(ctx, ComponentCatalog.Get(id), new Dictionary<string, string>(), null, default);
        _f.Engine.Apply(plan);
        ctx.Refresh();
        return plan;
    }

    private void GitcRelease()
    {
        const string root = "https://github.com/ghostinthecamera/GITC-Uplift/releases/download/v2.1.0/";
        var zip = Zip(("Addons/gitc-uplift.addon64", FakePe.Build("GITC Uplift", "2.1.0")), ("Addons/gitc-uplift.addon32", FakePe.Build("GITC Uplift", "2.1.0", x86: true)),
            ("Addons/gitc-uplift-helper64.exe", "helper"u8.ToArray()), ("Shaders/Uplift.fx", "fx"u8.ToArray()));
        _web[GitHub.ReleasesUrl(GitcUplift.Repo)] = Encoding.UTF8.GetBytes($$"""
            [{"tag_name":"v2.1.0","name":"GITC Uplift 2.1.0","draft":false,"prerelease":false,"published_at":"2026-11-01T00:00:00Z","assets":[
             {"name":"GITC-Uplift-2.1.0.zip","browser_download_url":"{{root}}GITC-Uplift-2.1.0.zip","size":1000},
             {"name":"SHA256SUMS.txt","browser_download_url":"{{root}}SHA256SUMS.txt","size":100}]}]
            """);
        _web[root + "GITC-Uplift-2.1.0.zip"] = zip;
        _web[root + "SHA256SUMS.txt"] = Encoding.UTF8.GetBytes(Convert.ToHexString(SHA256.HashData(zip)) + " *GITC-Uplift-2.1.0.zip\n");
    }

    // ---- detection

    [Theory]
    [InlineData(new[] { "kernel32.dll", "d3d9.dll" }, GraphicsApi.DX9, true)]
    [InlineData(new[] { "d3d10.dll" }, GraphicsApi.DX10, true)]
    [InlineData(new[] { "d3d10_1.dll" }, GraphicsApi.DX10, true)]
    [InlineData(new[] { "opengl32.dll" }, GraphicsApi.OpenGL, true)]
    [InlineData(new[] { "d3d9.dll", "opengl32.dll" }, GraphicsApi.DX9, false)]
    [InlineData(new[] { "d3d9.dll", "d3d10.dll" }, GraphicsApi.DX10, false)]
    [InlineData(new[] { "d3d9.dll", "d3d11.dll" }, GraphicsApi.DX11, true)]
    [InlineData(new[] { "d3d9.dll", "d3d12.dll" }, GraphicsApi.DX12, true)]
    [InlineData(new[] { "opengl32.dll", "vulkan-1.dll" }, GraphicsApi.Vulkan, true)]
    [InlineData(new[] { "opengl32.dll", "vulkan-1.dll", "d3d11.dll" }, GraphicsApi.Unknown, false)]
    [InlineData(new[] { "kernel32.dll" }, GraphicsApi.Unknown, false)]
    public void Api_from_imports(string[] imports, GraphicsApi expected, bool certain)
    {
        foreach (var x86 in new[] { false, true })
            foreach (var delay in new[] { false, true })
            {
                var exe = _f.GameFile("api.exe");
                File.WriteAllBytes(exe, FakePe.Program(x86, imports, delay));
                Assert.Equal(expected, ExecutableDetector.DetectApi(exe, out var sure));
                // A 64-bit exe that imports only an older API may load DirectX 11/12 at run time: never certain.
                Assert.Equal(certain && (x86 || !expected.IsLegacy()), sure);
            }
    }

    [Fact]
    public void A_unity_player_is_not_guessed_from_its_opengl_import()
    {
        var exe = _f.GameFile("Unity.exe");
        File.WriteAllBytes(exe, FakePe.Program(true, ["opengl32.dll"]));
        Directory.CreateDirectory(_f.GameFile("Unity_Data"));
        Assert.Equal(GraphicsApi.Unknown, ExecutableDetector.DetectApi(exe));
    }

    [Fact]
    public void Bitness_of_native_and_dotnet_programs()
    {
        (bool P64, bool P32, bool Program) Of(byte[] data)
        {
            var file = _f.GameFile("bits.exe");
            File.WriteAllBytes(file, data);
            return (PeFile.IsPe64(file), PeFile.IsPe32(file), PeFile.IsProgram(file));
        }
        Assert.Equal((true, false, true), Of(FakePe.Program(false, [])));
        Assert.Equal((false, true, true), Of(FakePe.Program(true, [])));
        Assert.Equal((false, false, true), Of(FakePe.Program(true, [], clrFlags: 1)));      // AnyCPU: runs as 64-bit
        Assert.Equal((false, true, true), Of(FakePe.Program(true, [], clrFlags: 3)));       // 32BITREQUIRED
        Assert.Equal((false, false, false), Of("MZ-not-really"u8.ToArray()));
    }

    [Fact]
    public void Library_finds_a_32_bit_game_but_prefers_64_bit_executables()
    {
        var library = new GameLibrary(new AppSettings(), Diagnostics.Log.Null);
        Game New() => new() { Id = "500", Name = "Old", Root = _f.Game, Store = GameStore.Steam };
        File.WriteAllBytes(_f.GameFile("old.exe"), [.. FakePe.Program(true, ["d3d9.dll"]), .. new byte[50_000]]);
        var game = New();
        library.Resolve(game);
        Assert.Equal(_f.GameFile("old.exe"), game.Exe);
        Assert.Empty(game.Warnings);
        File.WriteAllBytes(_f.GameFile("new64.exe"), FakePe.Program(false, ["d3d11.dll"]));
        game = New();
        library.Resolve(game);
        Assert.Equal(_f.GameFile("new64.exe"), game.Exe);
        Assert.Equal(_f.GameFile("old.exe"), GameLibrary.Manual(_f.GameFile("old.exe")).Exe);
    }

    [Fact]
    public void A_32_bit_starter_of_a_64_bit_game_is_not_a_32_bit_game()
    {
        var starter = _f.GameFile("Start.exe", "");
        File.WriteAllBytes(starter, FakePe.Program(true, []));
        var bin = _f.GameFile("Proj/Binaries/Win64");
        Directory.CreateDirectory(bin);
        File.WriteAllBytes(Path.Combine(bin, "Proj-Shipping.exe"), FakePe.Program(false, ["d3d12.dll"]));
        var game = new Game { Id = "g1", Name = "G", Root = _f.Game, Exe = starter };
        Assert.True(ExecutableDetector.RunsAs32(game));
        game.ModFolder = bin;
        Assert.False(ExecutableDetector.RunsAs32(game));
    }

    // ---- ReShade

    [Theory]
    [InlineData(true, "d3d9.dll", "d3d9.dll")]
    [InlineData(true, "opengl32.dll", "opengl32.dll")]
    [InlineData(true, "d3d10.dll", "dxgi.dll")]
    [InlineData(true, "d3d11.dll", "dxgi.dll")]
    [InlineData(false, "d3d9.dll", "d3d9.dll")]
    [InlineData(false, "opengl32.dll", "opengl32.dll")]
    [InlineData(false, "d3d10.dll", "dxgi.dll")]
    [InlineData(false, "d3d11.dll", "dxgi.dll")]
    [InlineData(false, "d3d12.dll", "dxgi.dll")]
    public async Task ReShade_uses_the_proxy_and_the_bitness_of_the_game(bool x86, string import, string proxy)
    {
        var ctx = Context(x86, import);
        var plan = await Install(ctx);
        Assert.Equal([proxy], plan.Files.Select(f => f.Path));
        Assert.Equal(ReShadeDll(x86), File.ReadAllBytes(_f.GameFile(proxy)));
        Assert.Equal([proxy], ctx.Scan.ReShadeLoaders);
        Assert.True(ctx.Scan.ReShadeSupportsAddons);
        Assert.Empty(Compatibility.Check(ctx));
        _f.Engine.Apply(_f.Removal(ReShade));
        Assert.Equal(["Game.exe"], Directory.GetFileSystemEntries(_f.Game).Select(Path.GetFileName));
    }

    [Theory]
    [InlineData(true, "32")]
    [InlineData(false, "64")]
    public async Task ReShade_vulkan_layer_matches_the_bitness(bool x86, string bits)
    {
        var ctx = Context(x86, "vulkan-1.dll");
        var plan = await Install(ctx);
        Assert.Equal([$"hdlss-vulkan/ReShade{bits}.dll", $"hdlss-vulkan/ReShade{bits}.json", "ReShade.ini"], plan.Files.Select(f => f.Path));
        using var json = JsonDocument.Parse(_f.Read($"hdlss-vulkan/ReShade{bits}.json"));
        Assert.Equal($".\\ReShade{bits}.dll", json.RootElement.GetProperty("layer").GetProperty("library_path").GetString());
        Assert.True(Vulkan.UsesLayers(ctx));
        Assert.Empty(Compatibility.Check(ctx));
        var entry = VulkanLoaderSettings.Desired(ctx.Game, ctx.State, ctx.Folder)!;
        Assert.EndsWith($@"hdlss-vulkan\ReShade{bits}.json", entry.Layers.Single().Manifest);
        _f.Engine.Apply(_f.Removal(ReShade));
        Assert.Equal(["Game.exe"], Directory.GetFileSystemEntries(_f.Game).Select(Path.GetFileName));
    }

    [Fact]
    public void Vulkan_app_keys_take_only_siblings_of_the_same_bitness()
    {
        var ctx = Context(true, "vulkan-1.dll");
        File.WriteAllBytes(_f.GameFile("Other32.exe"), FakePe.Program(true, ["vulkan-1.dll"]));
        File.WriteAllBytes(_f.GameFile("Other64.exe"), FakePe.Program(false, ["vulkan-1.dll"]));
        var game = new Game { Id = "1", Name = "G", Root = _f.Game, Exe = ctx.Game.Exe, Store = GameStore.Steam };
        Assert.Equal([game.Exe, _f.GameFile("Other32.exe")], VulkanLoaderSettings.AppKeys(game));
    }

    [Fact]
    public async Task A_setup_without_the_32_bit_dll_fails_clearly()
    {
        _web["https://reshade.me/downloads/ReShade_Setup_6.8.0_Addon.exe"] = Setup(false);
        var ex = await Assert.ThrowsAsync<HdlssException>(() => Install(Context(true, "d3d9.dll")));
        Assert.Contains("32", ex.Message);
    }

    [Fact]
    public async Task A_dll_of_another_program_is_not_overwritten()
    {
        _f.GameFile("d3d9.dll", "dgVoodoo or similar");
        await Assert.ThrowsAsync<BlockedException>(() => Install(Context(true, "d3d9.dll")));
        Assert.Equal("dgVoodoo or similar", _f.Read("d3d9.dll"));
    }

    [Fact]
    public async Task Changing_the_api_moves_reshade_to_the_right_proxy()
    {
        await Install(Context(true, "d3d11.dll"));
        _services.Settings.Profile("g1").ApiOverride = GraphicsApi.DX9;
        var ctx = Context(true, "d3d11.dll");
        Assert.True(Compatibility.Check(ctx).Single().Fixable);
        _f.Engine.Apply(Compatibility.PlanFix(ctx)!);
        Assert.True(File.Exists(_f.GameFile("d3d9.dll")));
        Assert.False(File.Exists(_f.GameFile("dxgi.dll")));
        Assert.Empty(Compatibility.Check(Context(true, "d3d11.dll")));
    }

    [Fact]
    public async Task Reshade_of_the_other_bitness_is_reported()
    {
        await Install(Context(false, "d3d9.dll"));
        var issue = Compatibility.Check(Context(true, "d3d9.dll")).Single();
        Assert.False(issue.Fixable);
        Assert.Contains("32", issue.Text);
    }

    // ---- GITC Uplift

    [Fact]
    public async Task Gitc_round_trip_on_a_32_bit_directx_9_game()
    {
        var ctx = Context(true, "d3d9.dll");
        var advice = NrAdvisor.Recommend(ctx);
        Assert.Equal(NrPath.Native, advice.Path);
        Assert.Contains("GITC Uplift", advice.Reason);

        await Install(ctx);
        Assert.Empty(ComponentCatalog.Get(Gitc).Blockers(ctx));
        GitcRelease();
        var plan = await GitcUplift.PlanAsync(ctx, (RenoDxNrComponent)ComponentCatalog.Get(Gitc), _f.PayloadFile("m", "model"), NrModels.Rtx40, null, default);
        _f.Engine.Apply(plan);
        ctx.Refresh();
        Assert.Contains("gitc-uplift.addon32", ctx.Scan.Addons);
        Assert.True(File.Exists(_f.GameFile("gitc-uplift-helper64.exe")));
        Assert.True(File.Exists(_f.GameFile("GITC-Uplift/nvngx_dlssnr.dll")));
        Assert.False(File.Exists(_f.GameFile("nvngx_dlssnr.dll")));
        Assert.Equal("gitc", ctx.State.Get(Gitc)!.Meta["variant"]);
        Assert.Empty(Compatibility.Check(ctx));
        Assert.Empty(ComponentCatalog.Get(Gitc).Blockers(ctx));

        _f.Engine.Apply(_f.Removal(Gitc));
        _f.Engine.Apply(_f.Removal(ReShade));
        Assert.Equal(["Game.exe"], Directory.GetFileSystemEntries(_f.Game).Select(Path.GetFileName));
    }

    [Theory]
    [InlineData(true, "d3d11.dll", null)]
    [InlineData(true, "d3d9.dll", null)]
    [InlineData(false, "opengl32.dll", GraphicsApi.OpenGL)]
    public async Task Other_nr_variants_are_refused(bool x86, string import, GraphicsApi? manual)
    {
        _services.Settings.Profile("g1").ApiOverride = manual;
        var ctx = Context(x86, import);
        foreach (var variant in new[] { "lecram", "shortfuse", "lecram12" })
        {
            var ex = await Assert.ThrowsAsync<BlockedException>(() => ComponentCatalog.Get(Gitc)
                .PlanInstallAsync(ctx, new Dictionary<string, string> { ["variant"] = variant }, null, default));
            Assert.Contains("GITC Uplift", ex.Message);
        }
    }

    [Theory]
    [InlineData("vulkan-1.dll")]
    [InlineData("d3d11.dll")]
    [InlineData("d3d9.dll")]
    public async Task Every_other_component_refuses_a_32_bit_game_with_one_reason(string import)
    {
        var ctx = Context(true, import);
        await Install(ctx);
        foreach (var component in ComponentCatalog.All.Where(c => c.Id is not (ReShade or Gitc)))
        {
            var reason = Assert.Single(component.Blockers(ctx));
            Assert.Contains(component.Name, reason);
            Assert.Contains("32", reason);
            await Assert.ThrowsAsync<BlockedException>(() => new ComponentService(_services)
                .PlanInstallAsync(ctx, component, new Dictionary<string, string>(), null, default));
        }
    }

    [Fact]
    public void Feeder_and_optiscaler_refuse_older_apis_on_64_bit_games()
    {
        _services.Settings.Profile("g1").ApiOverride = GraphicsApi.OpenGL;   // a 64-bit exe is certain only when chosen
        var ctx = Context(false, "opengl32.dll");
        foreach (var id in new[] { FeederComponent.ComponentId, OptiScalerComponent.ComponentId })
            Assert.Contains("OpenGL", Assert.Single(ComponentCatalog.Get(id).Blockers(ctx)));
        Assert.Equal(NrPath.Native, NrAdvisor.Recommend(ctx).Path);
    }

    [Theory]
    [InlineData("d3d9.dll", GraphicsApi.DX9)]
    [InlineData("opengl32.dll", GraphicsApi.OpenGL)]
    public async Task An_older_api_guessed_on_a_64_bit_exe_restricts_and_moves_nothing(string import, GraphicsApi guessed)
    {
        // ReShade went in as dxgi.dll while the game was set to DirectX 11 (it loads it at run time).
        _services.Settings.Profile("g1").ApiOverride = GraphicsApi.DX11;
        await Install(Context(false, import));
        Assert.True(File.Exists(_f.GameFile("dxgi.dll")));
        _services.Settings.Profile("g1").ApiOverride = null;
        var ctx = Context(false, import);
        Assert.Equal(guessed, ctx.Api);
        Assert.False(ctx.ApiCertain);
        Assert.False(ctx.LegacyApi);
        Assert.Empty(Compatibility.Check(ctx));
        Assert.Equal("dxgi.dll", ReShadeComponent.DesiredLoader(ctx, "dxgi.dll"));
        Assert.False(RenoDxNrComponent.OnlyGitc(ctx));
        Assert.True(ComponentCatalog.Get(Gitc).OptionsFor(ctx)[0].Choices.Count() > 1);
        foreach (var id in new[] { FeederComponent.ComponentId, OptiScalerComponent.ComponentId, NrModelComponent.ComponentId })
            Assert.DoesNotContain(ComponentCatalog.Get(id).Blockers(ctx), b => b.Contains(guessed.Label()));
    }

    [Theory]
    [InlineData(true, "d3d9.dll", null)]
    [InlineData(false, "opengl32.dll", GraphicsApi.OpenGL)]
    [InlineData(false, "d3d11.dll", GraphicsApi.DX9)]
    public async Task Nr_model_alone_is_refused_on_older_apis(bool x86, string import, GraphicsApi? manual)
    {
        _services.Settings.Profile("g1").ApiOverride = manual;
        var ctx = Context(x86, import);
        var model = ComponentCatalog.Get(NrModelComponent.ComponentId);
        if (x86) Assert.Contains("32", Assert.Single(model.Blockers(ctx)));
        else
        {
            var old = Tx.Selected;
            try
            {
                foreach (var (lang, word) in new[] { ("it", "sua cartella"), ("en", "its own folder") })
                {
                    Tx.Selected = lang;
                    var reason = Assert.Single(model.Blockers(ctx));
                    Assert.Contains(model.Name, reason);
                    Assert.Contains(ctx.Api.Label(), reason);
                    Assert.Contains(word, reason);
                }
            }
            finally { Tx.Selected = old; }
            await Assert.ThrowsAsync<BlockedException>(() => model.PlanInstallAsync(ctx, new Dictionary<string, string>(), null, default));
        }
    }

    [Fact]
    public async Task Gitc_keeps_reshades_default_shader_folder()
    {
        var ctx = Context(true, "d3d9.dll");
        await Install(ctx);
        var ini = _f.GameFile(ctx.Scan.ReShadeConfig);
        Assert.Null(IniDocument.Load(ini).Get("GENERAL", "EffectSearchPaths"));
        GitcRelease();
        _f.Engine.Apply(await GitcUplift.PlanAsync(ctx, (RenoDxNrComponent)ComponentCatalog.Get(Gitc), _f.PayloadFile("m", "model"), NrModels.Rtx40, null, default));
        Assert.Equal([GitcUplift.DefaultEffectSearchPath, GitcUplift.ShaderSearchPath],
            IniDocument.SplitList(IniDocument.Load(ini).Get("GENERAL", "EffectSearchPaths")));
        ctx.Refresh();
        _f.Engine.Apply(_f.Removal(Gitc));
        Assert.Null(IniDocument.Load(ini).Get("GENERAL", "EffectSearchPaths"));
    }

    [Theory]
    [InlineData("8.5-model (precedente)")]
    [InlineData("versione sconosciuta")]
    [InlineData("RenoDX NR 8.5")]
    public void An_existing_install_with_an_old_label_keeps_its_variant(string label)
    {
        var ctx = Context(false, "d3d11.dll");
        var nr = ComponentCatalog.Get(Gitc);
        Assert.Equal(GitcUplift.Variant, nr.OptionsFor(ctx)[0].Default);   // a fresh DX11 game without DLSS
        var b = ctx.NewPlan(nr, label);
        b.AddFile(RenoDxNrComponent.AddonName, _f.PayloadFile("a", "addon"));
        _f.Engine.Apply(b.Build());
        ctx.Refresh();
        Assert.Equal("lecram", nr.OptionsFor(ctx)[0].Default);
    }

    [Fact]
    public void Wrong_bitness_text_removes_the_addons_first()
    {
        var old = Tx.Selected;
        try
        {
            Tx.Selected = "it";
            var it = Tx.Get("compat.wrongBits", "dxgi.dll", 64, 32);
            Assert.True(it.IndexOf("aggiunte", StringComparison.Ordinal) < it.IndexOf("poi ReShade", StringComparison.Ordinal));
            Tx.Selected = "en";
            var en = Tx.Get("compat.wrongBits", "dxgi.dll", 64, 32);
            Assert.True(en.IndexOf("add-ons", StringComparison.Ordinal) is >= 0 and var a && a < en.IndexOf("then ReShade", StringComparison.Ordinal));
        }
        finally { Tx.Selected = old; }
    }

    [Fact]
    public void Foreign_32_bit_installs_and_conflicts_are_recognised()
    {
        File.WriteAllBytes(_f.GameFile("d3d9.dll"), ReShadeDll(true));
        File.WriteAllBytes(_f.GameFile("gitc-uplift.addon32"), FakePe.Build("GITC Uplift", "2.1.0", x86: true));
        File.WriteAllBytes(_f.GameFile("uplift.addon32"), FakePe.Build("GITC Uplift", "1.0.0", x86: true));
        _f.GameFile("gitc-uplift.addon64", "inert in a 32-bit game");
        var ctx = Context(true, "d3d9.dll");
        var found = ForeignInstalls.Detect(ctx, new HashSet<string>());
        Assert.Equal(["d3d9.dll"], found.Single(f => f.ComponentId == ReShade).Files.Select(f => f.Path));
        Assert.Contains(found.Single(f => f.ComponentId == Gitc).Files, f => f.Path == "gitc-uplift.addon32");
        Assert.True(Compatibility.Check(ctx).Single(i => i.Kind == CompatKind.NrAddons).Fixable);
        _f.Engine.Apply(NrConflicts.PlanFix(ctx)!);
        Assert.False(File.Exists(_f.GameFile("uplift.addon32")));
        Assert.True(File.Exists(_f.GameFile("gitc-uplift.addon32")));
    }

    // ---- INI files HDLSS5 created

    [Fact]
    public void Sections_created_by_two_components_go_with_the_last_one()
    {
        _f.GameFile("ReShade.ini", "[INPUT]\r\nKeyOverlay=36,0,0,0\r\n");
        var original = _f.Read("ReShade.ini");
        foreach (var id in new[] { "a", "b" })
        {
            var b = _f.Builder(id);
            b.IniListAdd("ReShade.ini", "GENERAL", "EffectSearchPaths", ".\\" + id);
            _f.Engine.Apply(b.Build());
        }
        _f.Engine.Apply(_f.Removal("a"));
        Assert.Contains("[GENERAL]", _f.Read("ReShade.ini"));
        _f.Engine.Apply(_f.Removal("b"));
        Assert.Equal(original, _f.Read("ReShade.ini"));
    }

    [Fact]
    public void A_created_ini_with_other_content_and_an_empty_section_of_the_user_stay()
    {
        var b = _f.Builder("a");
        b.IniSet("ReShade.ini", "ADDON", "X", "1");
        _f.Engine.Apply(b.Build());
        File.AppendAllText(_f.GameFile("ReShade.ini"), "\r\n[GENERAL]\r\nPresetPath=p");
        _f.Engine.Apply(_f.Removal("a"));
        Assert.Equal("[GENERAL]\r\nPresetPath=p", _f.Read("ReShade.ini"));

        _f.GameFile("ReShade.ini", "[ADDON]\r\n");
        b = _f.Builder("a");
        b.IniSet("ReShade.ini", "ADDON", "X", "1");
        _f.Engine.Apply(b.Build());
        _f.Engine.Apply(_f.Removal("a"));
        Assert.Contains("[ADDON]", _f.Read("ReShade.ini"));
    }
}
