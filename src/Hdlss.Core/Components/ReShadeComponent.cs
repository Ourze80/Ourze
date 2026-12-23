using Hdlss.Core.Text;
using System.Text.RegularExpressions;
using Hdlss.Core.Diagnostics;
using Hdlss.Core.Games;
using Hdlss.Core.IO;
using Hdlss.Core.Transactions;

namespace Hdlss.Core.Components;

/// <summary>
/// ReShade with full add-on support, from reshade.me, in the game's bitness. DX10-12: proxy DLL
/// (dxgi.dll, or ReShade64.dll chained through OptiScaler). DX9: d3d9.dll. OpenGL: opengl32.dll (same names as ReShade's own installer). Vulkan: per-game layer, enabled for the game's
/// executables only through the per-user loader settings file (<see cref="VulkanLoaderSettings"/>).
/// </summary>
public sealed partial class ReShadeComponent : ComponentBase
{
    public const string ComponentId = "reshade";
    public override string Id => ComponentId;
    public override string Name => "ReShade (add-on)";
    public override string Description => Tx.Get("rs.desc");
    public override bool Supports32Bit => true;
    public override IReadOnlyList<ComponentOption> Options => [MenuKeys.Option(MenuKeys.ReShadeDefault)];

    [GeneratedRegex(@"ReShade_Setup_(\d+\.\d+\.\d+)_Addon\.exe")] private static partial Regex SetupName();

    protected override ComponentStatus? DetectExternal(GameContext ctx) => ctx.Scan.ReShadeLoaders.Count switch
    {
        0 => null,
        1 => new ComponentStatus(ComponentStatusKind.External,
            Tx.Get(ctx.Scan.ReShadeSupportsAddons ? "rs.status.external" : "rs.status.noAddons", ctx.Scan.ReShadeLoaders[0])),
        _ => new ComponentStatus(ComponentStatusKind.Blocked, Tx.Get("rs.status.many", string.Join(", ", ctx.Scan.ReShadeLoaders))),
    };

    protected override void CheckBlockers(GameContext ctx, List<string> blockers)
    {
        var managed = ctx.State.Get(Id);
        var foreign = ctx.Scan.ReShadeLoaders.Where(l => managed?.FindFile(l) == null).ToList();
        if (foreign.Count > 0) blockers.Add(Tx.Get("rs.block.foreign", string.Join(", ", foreign)));
        if (ctx.Api == GraphicsApi.Unknown) blockers.Add(Tx.Get("rs.block.api"));
    }

    public override async Task<ChangePlan> PlanInstallAsync(GameContext ctx, IReadOnlyDictionary<string, string> options,
        IProgress<OperationProgress>? progress, CancellationToken cancel)
    {
        progress?.Report(new(Tx.Get("rs.progress.check")));
        var version = await StableVersionAsync(ctx, cancel) ?? throw new HdlssException(Tx.Get("rs.err.version"));
        var url = $"https://reshade.me/downloads/ReShade_Setup_{version}_Addon.exe";
        var setup = await ctx.Services.Http.DownloadAsync(url, $"ReShade_Setup_{version}_Addon.exe", null, 100L << 20, progress, cancel);

        var temp = Path.Combine(ctx.Services.Paths.Temp, Guid.NewGuid().ToString("N"));
        try
        {
            // The setup carries both builds: ReShade64.dll and ReShade32.dll.
            var name = ctx.Is32 ? "ReShade32.dll" : "ReShade64.dll";
            using (var zip = Archives.OpenAppendedZip(setup))
                Archives.ExtractZip(zip, temp, n => n == name, 80L << 20, 80L << 20);
            var dll = Path.Combine(temp, name);
            if (!FolderScan.IsReShade(dll, ctx.Is32) || !PeFile.ContainsAscii(dll, "ReShadeRegisterAddon"))
                throw new HdlssException(Tx.Get("rs.err.dll", ctx.Is32 ? 32 : 64));
            return PlanFor(ctx, dll, version, url, Option(options, MenuKeys.OptionKey));
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
        }
    }

    private static async Task<string?> StableVersionAsync(GameContext ctx, CancellationToken cancel)
    {
        var html = await ctx.Services.Http.GetTextAsync("https://reshade.me/", cancel, TimeSpan.FromHours(6));
        var versions = SetupName().Matches(html).Select(m => m.Groups[1].Value).Distinct().ToList();
        return versions.Count == 1 ? versions[0] : null;
    }

    public override Task<string?> LatestVersionAsync(GameContext ctx, IReadOnlyDictionary<string, string> options, CancellationToken cancel) =>
        StableVersionAsync(ctx, cancel);

    /// <summary>
    /// Moves the managed ReShade to the loader that fits the folder right now (no download):
    /// ReShade64.dll loaded by OptiScaler when OptiScaler is present, otherwise dxgi.dll.
    /// </summary>
    public ChangePlan PlanRelocate(GameContext ctx)
    {
        var record = ctx.State.Get(Id) ?? throw new HdlssException(Tx.Get("rs.err.notManaged"));
        var loader = record.Files.FirstOrDefault(f => f.Path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                     ?? throw new HdlssException(Tx.Get("rs.err.noDll"));
        if (WrongBitness(ctx) is { } wrong) throw new BlockedException(wrong);
        var dll = ctx.Services.Store.Open(loader.After);
        return PlanFor(ctx, dll, record.Version, record.Meta.GetValueOrDefault("source", ""), record.Meta.GetValueOrDefault(MenuKeys.OptionKey, MenuKeys.Default));
    }

    /// <summary>The managed ReShade has the other bitness (the user chose another executable): it cannot load. Null when fine.</summary>
    public static string? WrongBitness(GameContext ctx)
    {
        var loader = ctx.State.Get(ComponentId)?.Files.Select(f => f.Path).FirstOrDefault(p => p.EndsWith(".dll", StringComparison.OrdinalIgnoreCase));
        if (loader == null) return null;
        var file = PathGuard.Resolve(ctx.Folder, loader);
        return (ctx.Is32 ? PeFile.IsPe64(file) : PeFile.IsPe32(file)) ? Tx.Get("compat.wrongBits", loader, ctx.Is32 ? 64 : 32, ctx.Is32 ? 32 : 64) : null;
    }

    /// <summary>ReShade is loaded by OptiScaler here. OptiScaler is 64-bit and DirectX 11/12 only.</summary>
    public static bool ViaOptiScaler(GameContext ctx) =>
        ctx.Scan.OptiScalerProxy != null && ctx.Api != GraphicsApi.Vulkan && !ctx.Is32 && !ctx.LegacyApi;

    /// <summary>The loader file ReShade should use in this folder.</summary>
    public static string DesiredLoader(GameContext ctx, string? currentManaged) =>
        ctx.Api == GraphicsApi.Vulkan ? Vulkan.ReShadeDllFor(ctx.Is32)
        // API not recognized (override lost, game updated): never turn a working Vulkan layer into a DirectX proxy.
        : ctx.Api == GraphicsApi.Unknown && Vulkan.IsReShadeDll(currentManaged) ? currentManaged!
        : ViaOptiScaler(ctx) ? "ReShade64.dll"
        : ProxyFor(ctx, currentManaged);

    /// <summary>
    /// Proxy name for the API; a managed one that also works there is kept. When the API is only a guess
    /// (64-bit exe importing d3d9/opengl32), any managed proxy is kept: it may be the one that works.
    /// </summary>
    private static string ProxyFor(GameContext ctx, string? current)
    {
        if (ctx.LegacyApiGuessed && current != null && FolderScan.ProxyNames.Contains(current, StringComparer.OrdinalIgnoreCase)) return current;
        var api = ctx.Api;
        string[] own = api switch { GraphicsApi.DX9 => ["d3d9.dll"], GraphicsApi.OpenGL => ["opengl32.dll"], _ => ["dxgi.dll"] };
        // dxgi.dll and d3d12.dll are never loaded by DirectX 9 / OpenGL games.
        var usable = api is GraphicsApi.DX9 or GraphicsApi.OpenGL ? own.Concat(FolderScan.ProxyNames.Except(["dxgi.dll", "d3d12.dll"])) : FolderScan.ProxyNames;
        return current != null && usable.Contains(current, StringComparer.OrdinalIgnoreCase) ? current : own[0];
    }

    /// <summary>How the Vulkan layer will be loaded: from any launcher, or only with HDLSS5's «Avvia».</summary>
    /// <remarks>Steam games restart themselves through steam.exe, so «Avvia» is never offered as the way out for them.</remarks>
    internal static string VulkanNote(GameContext ctx)
    {
        var steam = GameLauncher.RelaunchedByStore(ctx.Game);
        return ctx.Services.VulkanLoader is not { } loader ? Tx.Get(steam ? "rs.note.vulkanUnavailableSteam" : "rs.note.vulkanHdlss")
            : loader.ForeignFile() is { } foreign ? Tx.Get(steam ? "rs.note.vulkanForeignSteam" : "rs.note.vulkanForeign", foreign)
            : Tx.Get("rs.note.vulkan");
    }

    private ChangePlan PlanFor(GameContext ctx, string dll, string version, string url, string menuKey)
    {
        {
            var viaOpti = ViaOptiScaler(ctx);
            if (viaOpti && ctx.Scan.OptiScalerProxies.Count > 1)
                throw new BlockedException(Tx.Get("rs.err.manyOpti"));
            var key = MenuKeys.Parse(menuKey) ?? MenuKeys.ReShadeKey(ctx);
            if (viaOpti && key == MenuKeys.OptiScalerKey(ctx))
                throw new BlockedException(MenuKeys.ConflictMessage(key));
            var plan = ctx.NewPlan(this, version);
            if (url.Length > 0) plan.Meta("source", url);
            plan.Meta(MenuKeys.OptionKey, menuKey);
            MenuKeys.Apply(plan, ctx.State.Get(Id), ctx.Scan.ReShadeConfig, "INPUT", "KeyOverlay", menuKey, MenuKeys.ReShadeDefault, MenuKeys.ReShadeFormat);
            if (ctx.Api == GraphicsApi.Vulkan)
            {
                var layer = Vulkan.ReShadeDllFor(ctx.Is32);
                plan.AddFile(layer, dll);
                plan.AddBytes(Vulkan.ReShadeJsonFor(ctx.Is32), Vulkan.LayerManifest(Vulkan.ReShadeLayer, Path.GetFileName(layer), reshade: true));
                plan.IniSetIfMissing("ReShade.ini", "ADDON", "AddonPath", ".\\");
                plan.Note(VulkanNote(ctx));
            }
            else if (viaOpti)
            {
                plan.AddFile("ReShade64.dll", dll);
                plan.IniSet("OptiScaler.ini", "Plugins", "LoadReshade", "true");
                plan.Note(Tx.Get("rs.note.opti", ctx.Scan.OptiScalerProxy!));
            }
            else
            {
                var target = ProxyFor(ctx, ctx.State.Get(Id)?.Files.Select(f => f.Path).FirstOrDefault(p => p.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)));
                var full = plan.Full(target);
                if (File.Exists(full) && !FolderScan.IsReShade(full)) throw new BlockedException(Tx.Get("rs.err.otherOwner", target));
                plan.AddFile(target, dll);
            }
            return plan.Build();
        }
    }
}
