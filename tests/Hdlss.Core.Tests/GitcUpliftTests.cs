using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Hdlss.Core.Components;
using Hdlss.Core.Games;
using Hdlss.Core.Hardware;
using Hdlss.Core.IO;
using Hdlss.Core.Net;
using Hdlss.Core.Settings;
using Hdlss.Core.Transactions;
using Xunit;

namespace Hdlss.Core.Tests;

[Collection("Services")]
public class GitcUpliftTests : IDisposable
{
    private const string Id = RenoDxNrComponent.ComponentId;
    private const string Root = "https://github.com/ghostinthecamera/GITC-Uplift/releases/download/";
    private const string Search = @".\reshade-shaders\HDLSS-GITC\Shaders\**";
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

    public GitcUpliftTests()
    {
        _http = new HttpService(_f.Paths, Diagnostics.Log.Null, new Handler(_web));
        var settings = new AppSettings();
        settings.Profile("g1").ApiOverride = GraphicsApi.DX11;
        _services = new Services(_f.Paths, settings, _f.Store, _f.States, _f.Engine, _http, Diagnostics.Log.Null);
    }

    public void Dispose() { _http.Dispose(); _f.Dispose(); }

    private GameContext Context(byte[]? exeBytes = null)
    {
        var exe = _f.GameFile("Game.exe");
        File.WriteAllBytes(exe, exeBytes ?? "MZ-not-really"u8.ToArray());
        var game = new Game { Id = "g1", Name = "Test", Root = _f.Game, Exe = exe, Store = GameStore.Manual };
        return new GameContext(game, _services, new GpuInfo("RTX 4080", "600.0", 40));
    }

    private static byte[] Zip(bool shaders = true, bool model = false)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Add(string name, byte[] data) { using var s = zip.CreateEntry(name).Open(); s.Write(data); }
            Add("Addons/gitc-uplift.addon64", FakePe.Build("GITC Uplift", "2.1.0"));
            Add("Addons/gitc-uplift.addon32", FakePe.Build("GITC Uplift", "2.1.0", x86: true));
            Add("Addons/gitc-uplift-helper64.exe", "helper"u8.ToArray());
            Add("Addons/GITC-Uplift/Put nvngx_dlssnr.dll here.txt", "here"u8.ToArray());
            Add("README.md", "readme"u8.ToArray());
            if (model) Add("Addons/GITC-Uplift/NVNGX_dlssnr.dll", "their model"u8.ToArray());
            if (shaders)
            {
                Add("Shaders/Uplift.fx", "uplift"u8.ToArray());
                Add("Shaders/UpliftMask.fx", "mask"u8.ToArray());
            }
        }
        return ms.ToArray();
    }

    private static string Sha(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    private static string Release(string tag, string name, bool draft = false, bool prerelease = false, int day = 1) =>
        $$"""
        {"tag_name":"{{tag}}","name":"{{name}}","draft":{{(draft ? "true" : "false")}},"prerelease":{{(prerelease ? "true" : "false")}},
         "published_at":"2026-11-{{day:00}}T00:00:00Z","assets":[
          {"name":"GITC-Uplift-{{tag[1..]}}.zip","browser_download_url":"{{Root}}{{tag}}/GITC-Uplift-{{tag[1..]}}.zip","size":1000},
          {"name":"SHA256SUMS.txt","browser_download_url":"{{Root}}{{tag}}/SHA256SUMS.txt","size":100}]}
        """;

    private void Web(byte[] zip, string? sum = null, string tag = "v2.1.0", params string[] others)
    {
        _web[GitHub.ReleasesUrl(GitcUplift.Repo)] = Encoding.UTF8.GetBytes("[" + string.Join(",", others.Append(Release(tag, "GITC Uplift " + tag[1..]))) + "]");
        _web[$"{Root}{tag}/GITC-Uplift-{tag[1..]}.zip"] = zip;
        _web[$"{Root}{tag}/SHA256SUMS.txt"] = Encoding.UTF8.GetBytes(
            $"{Sha("x"u8.ToArray())} *Shaders/Uplift.fx\n{sum ?? Sha(zip)} *GITC-Uplift-{tag[1..]}.zip\n");
    }

    private Task<ChangePlan> Plan(GameContext ctx) => GitcUplift.PlanAsync(ctx, (RenoDxNrComponent)ComponentCatalog.Get(Id),
        _f.PayloadFile("nvngx_dlssnr.dll", "model-bytes"), NrModels.Rtx40, null, default);

    private string FakeReShade(string name, string version)
    {
        var path = _f.GameFile(name);
        File.WriteAllBytes(path, FakePe.Build("ReShade", version, "LoadFromDllMain"));
        return path;
    }

    /// <summary>A Lecram 10.8 install as the app records it: add-on, model beside the exe, early load.</summary>
    private void InstallLecram()
    {
        var b = _f.Builder(Id, "Lecram 10.8 · model");
        b.AddFile(RenoDxNrComponent.AddonName, _f.PayloadFile("reno", "reno-bytes"));
        b.AddFile("nvngx_dlssnr.dll", _f.PayloadFile("m10", "model-bytes"));
        b.IniListAdd("ReShade.ini", "ADDON", "LoadFromDllMain", RenoDxNrComponent.AddonName);
        _f.Engine.Apply(b.Build());
    }

    private string Ini() => File.Exists(_f.GameFile("ReShade.ini")) ? _f.Read("ReShade.ini") : "";

    [Theory]
    [InlineData("NR feature created 3440x1440 (D3D12, FP16)", VerifyLevel.Working)]
    [InlineData("NR ran on the game's frame", VerifyLevel.Working)]
    [InlineData("NR runtime failed to load: nvngx_dlssnr.dll", VerifyLevel.Failed)]
    [InlineData("NR feature creation failed: 0xBAD00001", VerifyLevel.Failed)]
    [InlineData("nothing else", VerifyLevel.Partial)]
    public async Task Verifier_reads_what_gitc_writes_to_the_reshade_log(string line, VerifyLevel expected)
    {
        Web(Zip());
        _f.Engine.Apply(await Plan(Context()));
        File.WriteAllText(_f.GameFile("ReShade.log"), "Registered add-on \"GITC Uplift\" v2.1.0.\r\n" + line + "\r\n");
        Assert.Equal(expected, Verifier.Check(Context()).Level);
    }

    [Fact]
    public async Task Plan_puts_addons_model_and_shaders_in_place_and_removal_undoes_it()
    {
        _f.GameFile("ReShade.ini", "[GENERAL]\r\nPresetPath=.\\p.ini\r\n");
        var original = Ini();
        Web(Zip());
        var plan = await Plan(Context());
        _f.Engine.Apply(plan);

        foreach (var file in new[]
        {
            "gitc-uplift.addon64", "gitc-uplift.addon32", "gitc-uplift-helper64.exe", "GITC-Uplift/nvngx_dlssnr.dll",
            "reshade-shaders/HDLSS-GITC/Shaders/Uplift.fx", "reshade-shaders/HDLSS-GITC/Shaders/UpliftMask.fx",
        })
            Assert.True(File.Exists(_f.GameFile(file)), file);
        Assert.False(File.Exists(_f.GameFile("nvngx_dlssnr.dll")));
        Assert.False(File.Exists(_f.GameFile("README.md")));
        Assert.Contains(Search, Ini());
        Assert.DoesNotContain("LoadFromDllMain", Ini());
        Assert.StartsWith("GITC Uplift 2.1.0 · ", _f.State().Get(Id)!.Version);

        _f.Engine.Apply(_f.Removal(Id));
        Assert.False(File.Exists(_f.GameFile("gitc-uplift.addon64")));
        Assert.False(File.Exists(_f.GameFile("GITC-Uplift/nvngx_dlssnr.dll")));
        Assert.False(File.Exists(_f.GameFile("reshade-shaders/HDLSS-GITC/Shaders/Uplift.fx")));
        Assert.Equal(original, Ini());
    }

    [Fact]
    public async Task Files_go_into_the_reshade_addon_folder()
    {
        _f.GameFile("ReShade.ini", "[ADDON]\r\nAddonPath=.\\addons\r\n");
        Web(Zip());
        var paths = (await Plan(Context())).Files.Select(f => f.Path).ToList();
        Assert.Contains("addons/gitc-uplift.addon64", paths);
        Assert.Contains("addons/GITC-Uplift/nvngx_dlssnr.dll", paths);
    }

    [Fact]
    public async Task Withdrawn_drafts_and_prereleases_are_skipped()
    {
        Web(Zip(), tag: "v1.8.0", others:
        [
            Release("v2.0.0", "GITC Uplift 2.0.0 DO NOT USE", day: 20),
            Release("v3.0.0", "GITC Uplift 3.0.0", draft: true, day: 21),
            Release("v3.1.0", "GITC Uplift 3.1.0", prerelease: true, day: 22),
        ]);
        Assert.Equal("v1.8.0", (await GitcUplift.FindReleaseAsync(Context(), default)).Release.Tag);
        var latest = await ComponentCatalog.Get(Id).LatestVersionAsync(Context(),
            new Dictionary<string, string> { ["variant"] = "gitc" }, default);
        Assert.StartsWith("GITC Uplift 1.8.0 · ", latest);
    }

    [Fact]
    public async Task Hash_mismatch_is_refused()
    {
        Web(Zip(), sum: Sha("something else"u8.ToArray()));
        await Assert.ThrowsAnyAsync<HdlssException>(() => Plan(Context()));
        Assert.False(File.Exists(_f.GameFile("gitc-uplift.addon64")));
    }

    [Fact]
    public async Task Missing_shaders_folder_fails_clearly()
    {
        Web(Zip(shaders: false));
        var ex = await Assert.ThrowsAsync<HdlssException>(() => Plan(Context()));
        Assert.Contains("Shaders", ex.Message);
    }

    [Fact]
    public async Task Switching_from_lecram_leaves_nothing_behind()
    {
        _f.GameFile("ReShade.ini", "[GENERAL]\r\nPresetPath=.\\p.ini\r\n");
        InstallLecram();
        Web(Zip());
        _f.Engine.Apply(await Plan(Context()));

        Assert.False(File.Exists(_f.GameFile(RenoDxNrComponent.AddonName)));
        Assert.False(File.Exists(_f.GameFile("nvngx_dlssnr.dll")));
        Assert.DoesNotContain("renodx", Ini(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("LoadFromDllMain", Ini());

        _f.Engine.Apply(_f.Removal(Id));
        Assert.False(File.Exists(_f.GameFile("gitc-uplift.addon64")));
        Assert.DoesNotContain("HDLSS-GITC", Ini());
        Assert.DoesNotContain("renodx", Ini(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Switching_to_lecram_leaves_nothing_behind()
    {
        _f.GameFile("ReShade.ini", "[GENERAL]\r\nPresetPath=.\\p.ini\r\n");
        Web(Zip());
        _f.Engine.Apply(await Plan(Context()));

        var pkg = Path.Combine(_f.Root, "pkg");
        Directory.CreateDirectory(Path.Combine(pkg, "dlss5-nr-host"));
        File.WriteAllBytes(Path.Combine(pkg, "dlss5-nr.addon64"), FakePe.Build("DLSS5 NR", "12.9.9"));
        foreach (var name in NrAddonPackage.HostFiles) File.WriteAllBytes(Path.Combine(pkg, "dlss5-nr-host", name), FakePe.Build("DLSS5 NR", "12.9.9"));
        _services.NrAddons.Import(pkg);
        var model = _f.PayloadFile("m12", "model-bytes");
        _f.Engine.Apply(((RenoDxNrComponent)ComponentCatalog.Get(Id)).Plan12(Context(), model, NrModels.Rtx40));

        Assert.True(File.Exists(_f.GameFile("dlss5-nr.addon64")));
        foreach (var gone in new[] { "gitc-uplift.addon64", "gitc-uplift.addon32", "gitc-uplift-helper64.exe", "GITC-Uplift/nvngx_dlssnr.dll", "reshade-shaders/HDLSS-GITC/Shaders/Uplift.fx" })
            Assert.False(File.Exists(_f.GameFile(gone)), gone);
        Assert.DoesNotContain("EffectSearchPaths", Ini());

        _f.Engine.Apply(_f.Removal(Id));
        Assert.DoesNotContain("dlss5-nr", Ini());
        Assert.DoesNotContain("HDLSS-GITC", Ini());
    }

    [Fact]
    public async Task A_modified_addon_of_the_other_variant_stops_the_switch()
    {
        InstallLecram();
        _f.GameFile(RenoDxNrComponent.AddonName, "changed by another program");
        Web(Zip());
        await Assert.ThrowsAsync<BlockedException>(() => Plan(Context()));
    }

    [Fact]
    public async Task Old_uplift_names_are_cleaned_when_owned_and_block_when_foreign()
    {
        var b = _f.Builder(Id, "GITC Uplift (importato)");
        foreach (var name in GitcUplift.OldNames) b.AddFile(name, _f.PayloadFile(name, "old " + name));
        _f.Engine.Apply(b.Build());
        Web(Zip());
        _f.Engine.Apply(await Plan(Context()));
        foreach (var name in GitcUplift.OldNames) Assert.False(File.Exists(_f.GameFile(name)), name);

        _f.GameFile("uplift.addon64", "foreign");
        var blockers = new List<string>();
        NrRules.CheckSingleInjector(Context(), Id, blockers);
        Assert.Single(blockers);
        _f.Engine.Apply(NrConflicts.PlanFix(Context())!);
        Assert.False(File.Exists(_f.GameFile("uplift.addon64")));
        Assert.True(File.Exists(_f.GameFile("gitc-uplift.addon64")));
    }

    [Fact]
    public void A_hand_installed_copy_is_recognised_and_imported_as_gitc()
    {
        _f.GameFile("gitc-uplift.addon64", "a");
        _f.GameFile("gitc-uplift.addon32", "b");
        _f.GameFile("GITC-Uplift/nvngx_dlssnr.dll", "m");
        _f.GameFile("nvngx_dlssnr.dll", "the game's own");
        var ctx = Context();
        var found = Assert.Single(ForeignInstalls.Detect(ctx, new HashSet<string>()), i => i.ComponentId == Id);
        Assert.Equal(3, found.Files.Count);
        Assert.Equal("gitc", ForeignInstalls.PlanImport(ctx, found).Adopt!.Meta["variant"]);
        Assert.Contains("GITC Uplift", ComponentCatalog.Get(Id).Detect(ctx).Detail);
    }

    [Fact]
    public async Task A_model_inside_the_release_never_collides_with_ours()
    {
        Web(Zip(model: true));
        _f.Engine.Apply(await Plan(Context()));
        Assert.Equal("model-bytes", _f.Read("GITC-Uplift/nvngx_dlssnr.dll"));
    }

    [Fact]
    public async Task A_release_without_any_published_hash_is_refused()
    {
        Web(Zip());
        var url = GitHub.ReleasesUrl(GitcUplift.Repo);
        _web[url] = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(_web[url]).Replace("\"SHA256SUMS.txt\"", "\"notes.txt\""));
        var ex = await Assert.ThrowsAsync<HdlssException>(() => Plan(Context()));
        Assert.Contains("SHA-256", ex.Message);
    }

    [Fact]
    public async Task Without_a_previous_ini_removal_leaves_no_ini()
    {
        Web(Zip());
        _f.Engine.Apply(await Plan(Context()));
        Assert.True(File.Exists(_f.GameFile("ReShade.ini")));
        _f.Engine.Apply(_f.Removal(Id));
        Assert.False(File.Exists(_f.GameFile("ReShade.ini")));
    }

    [Fact]
    public async Task Leaving_gitc_names_the_files_the_user_changed()
    {
        Web(Zip());
        _f.Engine.Apply(await Plan(Context()));
        _f.GameFile("reshade-shaders/HDLSS-GITC/Shaders/Uplift.fx", "mine");
        var b = _f.Builder(Id, "Lecram 10.8 · model");
        b.AddFile(RenoDxNrComponent.AddonName, _f.PayloadFile("reno", "reno-bytes"));
        var note = Assert.Single(b.Build().Notes);
        Assert.Contains("HDLSS-GITC/Shaders/Uplift.fx", note);
    }

    [Fact]
    public async Task Entering_gitc_names_the_model_the_user_changed()
    {
        InstallLecram();
        _f.GameFile("nvngx_dlssnr.dll", "mine");
        Web(Zip());
        Assert.Contains((await Plan(Context())).Notes, n => n.Contains("nvngx_dlssnr.dll"));
    }

    [Fact]
    public async Task Existing_effects_are_updated_in_place_and_come_back()
    {
        _f.GameFile("ReShade.ini", "[GENERAL]\r\nEffectSearchPaths=.\\reshade-shaders\\Shaders\\**\r\n");
        var ini = Ini();
        _f.GameFile("reshade-shaders/Shaders/gitc/Uplift.fx", "old effect");
        Web(Zip());
        var plan = await Plan(Context());
        Assert.Contains(plan.Notes, n => n.Contains("reshade-shaders/Shaders/gitc/Uplift.fx"));
        _f.Engine.Apply(plan);
        Assert.Equal("uplift", _f.Read("reshade-shaders/Shaders/gitc/Uplift.fx"));
        Assert.False(Directory.Exists(_f.GameFile("reshade-shaders/HDLSS-GITC")));
        Assert.Equal(ini, Ini());
        _f.Engine.Apply(_f.Removal(Id));
        Assert.Equal("old effect", _f.Read("reshade-shaders/Shaders/gitc/Uplift.fx"));
        Assert.False(File.Exists(_f.GameFile("reshade-shaders/Shaders/gitc/UpliftMask.fx")));
    }

    [Fact]
    public async Task Importing_a_hand_installed_copy_takes_its_effects_and_updating_adds_no_second_copy()
    {
        _f.GameFile("gitc-uplift.addon64", "a");
        _f.GameFile("reshade-shaders/Shaders/Uplift.fx", "old");
        _f.GameFile("reshade-shaders/Shaders/UpliftMask.fx", "old mask");
        var ctx = Context();
        var found = Assert.Single(ForeignInstalls.Detect(ctx, new HashSet<string>()), i => i.ComponentId == Id);
        _f.Engine.Apply(ForeignInstalls.PlanImport(ctx, found));
        Web(Zip());
        _f.Engine.Apply(await Plan(Context()));
        Assert.Single(Directory.GetFiles(_f.Game, "Uplift.fx", SearchOption.AllDirectories));
        _f.Engine.Apply(_f.Removal(Id));
        Assert.Empty(Directory.GetFiles(_f.Game, "Uplift*.fx", SearchOption.AllDirectories));
    }

    [Fact]
    public void The_default_variant_works_on_the_game()
    {
        var component = ComponentCatalog.Get(Id);
        string Default() => component.OptionsFor(Context()).Single().Default;
        var api = _services.Settings.Profile("g1");
        Assert.Equal("gitc", Default());                    // DX11, nothing imported
        api.ApiOverride = GraphicsApi.DX12;
        Assert.Equal("gitc", Default());                    // DX12 without the game's DLSS
        _f.GameFile("nvngx_dlss.dll", "dlss");
        Assert.Equal("lecram", Default());
        api.ApiOverride = GraphicsApi.Vulkan;
        Assert.Equal("lecram", Default());
        api.ApiOverride = GraphicsApi.OpenGL;
        Assert.Equal("gitc", Default());
        Assert.Equal(["gitc"], component.OptionsFor(Context()).Single().Choices.Select(c => c.Value));
    }

    [Fact]
    public async Task Vulkan_needs_reshade_68()
    {
        _services.Settings.Profile("g1").ApiOverride = GraphicsApi.Vulkan;
        FakeReShade("opengl32.dll", "6.7.0");
        Web(Zip());
        var ex = await Assert.ThrowsAsync<BlockedException>(() => Plan(Context()));
        Assert.Contains("6.8", ex.Message);
    }

    [Fact]
    public void Gitc_is_a_variant_and_other_products_are_not_downgrades()
    {
        var choices = ComponentCatalog.Get(Id).Options.Single().Choices.Select(c => c.Value);
        Assert.Contains("gitc", choices);
        Assert.False(VersionCompare.IsDowngrade("Lecram 10.8 · m", "GITC Uplift 2.1.0 · m"));
        Assert.Equal(VersionVerdict.Newer, VersionCompare.Compare("Lecram 12.9.9 · m", "GITC Uplift 2.1.0 · m"));
        Assert.Equal(VersionVerdict.Newer, VersionCompare.Compare("GITC Uplift 1.8.0 · m", "GITC Uplift 2.1.0 · m"));
        Assert.Equal(VersionVerdict.UpToDate, VersionCompare.Compare("GITC Uplift 2.1.0 · m", "GITC Uplift 2.1.0 · m"));
    }
}
