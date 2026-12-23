using System.Text.RegularExpressions;
using Hdlss.Core.Diagnostics;
using Hdlss.Core.IO;
using Hdlss.Core.Net;
using Hdlss.Core.Text;
using Hdlss.Core.Transactions;

namespace Hdlss.Core.Components;

/// <summary>
/// GITC Uplift by ghostinthecamera (MIT): a ReShade add-on for Neural Rendering, the "gitc" variant of
/// RenoDX NR. Nothing of it is bundled: the release zip is downloaded from GitHub and checked against the
/// release's SHA256SUMS.txt. Layout: Addons\ (add-ons, helper, GITC-Uplift\ with the NR model) and Shaders\.
/// </summary>
public static partial class GitcUplift
{
    public const string Variant = "gitc";
    public const string Repo = "ghostinthecamera/GITC-Uplift";
    public const string Addon64 = "gitc-uplift.addon64";
    public const string Addon32 = "gitc-uplift.addon32";
    public const string Helper = "gitc-uplift-helper64.exe";
    public const string EffectFile = "Uplift.fx";
    public static readonly string[] EffectFiles = [EffectFile, "UpliftMask.fx"];
    public const string DataDir = "GITC-Uplift";
    public const string ShaderPrefix = "reshade-shaders/HDLSS-GITC";
    public const string Product = "GITC Uplift";
    /// <summary>File names of releases before the rename, to be cleaned away.</summary>
    public static readonly string[] OldNames = ["uplift.addon64", "uplift.addon32", "uplift-helper64.exe"];
    /// <summary>Lowest ReShade version for Vulkan and OpenGL games.</summary>
    public static readonly Version MinReShadeVkGl = new(6, 8);
    private const string SumsAsset = "SHA256SUMS.txt";
    private const long MaxZip = 64L << 20;

    [GeneratedRegex(@"^GITC-Uplift-v?[0-9]+(\.[0-9]+)*\.zip$", RegexOptions.IgnoreCase)] private static partial Regex ZipName();
    [GeneratedRegex(@"DO[\s_-]*NOT[\s_-]*USE", RegexOptions.IgnoreCase)] private static partial Regex Withdrawn();
    [GeneratedRegex(@"^(gitc-)?uplift\.addon(64|32)$", RegexOptions.IgnoreCase)] private static partial Regex AddonName();

    /// <summary>True for the GITC add-on, current or old name (file name or relative path).</summary>
    public static bool IsAddon(string path) => AddonName().IsMatch(Path.GetFileName(path));

    /// <summary>Where ReShade looks for effects when ReShade.ini has no EffectSearchPaths.</summary>
    public const string DefaultEffectSearchPath = @".\reshade-shaders\Shaders\**";

    public static string ShaderSearchPath =>$".\\{ShaderPrefix.Replace('/', '\\')}\\Shaders\\**";

    public static string Label(string tag) => $"{Product} {tag.TrimStart('v', 'V')}";

    /// <summary>Vulkan and OpenGL games need ReShade 6.8+.</summary>
    public static IEnumerable<string> ReShadeBlockers(GameContext ctx)
    {
        if (ctx.Scan.ReShadeLoaders.Count != 1) yield break;
        var loader = ctx.Scan.ReShadeLoaders[0];
        if (ctx.Api is not (Games.GraphicsApi.Vulkan or Games.GraphicsApi.OpenGL) && !loader.Equals("opengl32.dll", StringComparison.OrdinalIgnoreCase)) yield break;
        if (PeFile.FileVersion(PathGuard.Resolve(ctx.Folder, loader)) is { Major: > 0 } v && v < MinReShadeVkGl)
            yield return Tx.Get("gitc.block.reshade", NrAddonInfo.Format(v), NrAddonInfo.Format(MinReShadeVkGl));
    }

    /// <summary>The newest release that is not a draft, a prerelease or withdrawn by its author.</summary>
    public static async Task<(GitHubRelease Release, ReleaseAsset Zip)> FindReleaseAsync(GameContext ctx, CancellationToken cancel)
    {
        using var json = await ctx.Services.Http.GetJsonAsync(GitHub.ReleasesUrl(Repo), cancel, TimeSpan.FromMinutes(30));
        foreach (var release in GitHubRelease.ParseList(json.RootElement)
                     .Where(r => !r.Draft && !r.Prerelease && !Withdrawn().IsMatch(r.Name))
                     .OrderByDescending(r => r.Published))
        {
            var zips = release.Assets.Where(a => ZipName().IsMatch(a.Name)).ToList();
            if (zips.Count == 1) return (release, zips[0]);
        }
        throw new HdlssException(Tx.Get("rel.noStable", Repo));
    }

    private static async Task<string> DownloadAsync(GameContext ctx, GitHubRelease release, ReleaseAsset zip,
        IProgress<OperationProgress>? progress, CancellationToken cancel)
    {
        var sums = release.Assets.FirstOrDefault(a => a.Name.Equals(SumsAsset, StringComparison.OrdinalIgnoreCase));
        foreach (var asset in new[] { zip, sums })
            if (asset != null && !GitHubRelease.FromRepo(asset, Repo, release.Tag)) throw new HdlssException(Tx.Get("rel.badOrigin", Repo));
        if (zip.Size > MaxZip) throw new HdlssException(Tx.Get("rel.tooBig", zip.Name));

        var sha = zip.Sha256;
        if (sums != null)
        {
            var file = await ctx.Services.Http.DownloadAsync(sums.Url, zip.Name + ".sha256sums", sums.Sha256, 64 * 1024, progress, cancel);
            var listed = SumFor(File.ReadAllLines(file), zip.Name)
                         ?? throw new HdlssException(Tx.Get("gitc.err.noSum", SumsAsset, zip.Name));
            if (sha != null && !FileHash.Equal(sha, listed)) throw new HdlssException(Tx.Get("gitc.err.sumMismatch", zip.Name));
            sha = listed;
        }
        if (sha == null) throw new HdlssException(Tx.Get("rel.noDigest", zip.Name));
        return await ctx.Services.Http.DownloadAsync(zip.Url, zip.Name, sha, MaxZip, progress, cancel);
    }

    /// <summary>Hash of <paramref name="name"/> in a "sha256sum" listing ("hash *name").</summary>
    internal static string? SumFor(IEnumerable<string> lines, string name)
    {
        foreach (var line in lines)
        {
            var parts = line.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 2 && parts[1].TrimStart(' ', '*').Equals(name, StringComparison.OrdinalIgnoreCase) && FileHash.IsSha256(parts[0]))
                return parts[0].ToLowerInvariant();
        }
        return null;
    }

    /// <param name="Folder">Folder inside the game ("" = the game folder) that already holds Uplift.fx, or null.</param>
    /// <param name="Outside">Uplift.fx found outside the game folder, where HDLSS5 never writes, or null.</param>
    /// <param name="Others">Further copies in the searched folders.</param>
    internal sealed record ShaderPlace(string? Folder, string? Outside, IReadOnlyList<string> Others);

    /// <summary>
    /// Where the user's own copy of Uplift.fx is, among the folders ReShade searches (EffectSearchPaths; "\**" =
    /// subfolders too). A second copy elsewhere would show the same effect twice.
    /// </summary>
    internal static ShaderPlace FindShaders(GameContext ctx)
    {
        var paths = IniDocument.SplitList(IniDocument.Load(PathGuard.Resolve(ctx.Folder, ctx.Scan.ReShadeConfig)).Get("GENERAL", "EffectSearchPaths"));
        if (paths.Count == 0) paths = [".\\", ".\\reshade-shaders\\Shaders\\**"];
        var inside = new List<string>();
        string? outside = null;
        foreach (var path in paths)
        {
            var recursive = path.EndsWith("**", StringComparison.Ordinal);
            IEnumerable<string> hits;
            try
            {
                var dir = Path.GetFullPath(Path.Combine(ctx.Folder, path.TrimEnd('*')));
                if (!Directory.Exists(dir)) continue;
                hits = Directory.EnumerateFiles(dir, EffectFile, new EnumerationOptions { RecurseSubdirectories = recursive, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint }).ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { continue; }
            foreach (var hit in hits)
            {
                try
                {
                    var relative = PathGuard.RelativeTo(ctx.Folder, hit);
                    PathGuard.Resolve(ctx.Folder, relative);
                    if (!relative.StartsWith(ShaderPrefix + "/", StringComparison.OrdinalIgnoreCase) && !inside.Contains(relative, StringComparer.OrdinalIgnoreCase)) inside.Add(relative);
                }
                catch (UnsafePathException) { outside ??= hit; }
            }
        }
        return new(inside.Count == 0 ? null : inside[0][..Math.Max(0, inside[0].LastIndexOf('/'))], outside, inside.Skip(1).ToList());
    }

    /// <summary>Adds the release's add-ons, the NR model and the shaders to the plan.</summary>
    internal static async Task<ChangePlan> PlanAsync(GameContext ctx, RenoDxNrComponent component, string model, NrModel nr,
        IProgress<OperationProgress>? progress, CancellationToken cancel)
    {
        var blockers = ReShadeBlockers(ctx).ToList();
        if (blockers.Count > 0) throw new BlockedException(string.Join("\n", blockers));
        progress?.Report(new(Tx.Get("rel.searching", Repo)));
        var (release, asset) = await FindReleaseAsync(ctx, cancel);
        var zip = await DownloadAsync(ctx, release, asset, progress, cancel);

        var temp = Releases.TempDir(ctx);
        try
        {
            Archives.Extract(zip, temp, null, 32L << 20, 128L << 20);
            // Both add-ons are installed, as the author asks; the game loads the one of its bitness, so that one must be there.
            var addon = ctx.Is32 ? Addon32 : Addon64;
            var addons = FolderWith(temp, "Addons", addon) ?? throw new HdlssException(Tx.Get("gitc.err.layout", "Addons\\" + addon));
            var shaders = FolderWith(temp, "Shaders", "Uplift.fx") ?? throw new HdlssException(Tx.Get("gitc.err.layout", "Shaders\\Uplift.fx"));
            var loaded = Path.Combine(addons, addon);
            if (!(ctx.Is32 ? PeFile.IsPe32(loaded) : PeFile.IsPe64(loaded))) throw new HdlssException(Tx.Get("gitc.err.layout", "Addons\\" + addon));
            if (ctx.Is32 && !File.Exists(Path.Combine(addons, Helper))) throw new HdlssException(Tx.Get("gitc.err.layout", "Addons\\" + Helper));

            var plan = ctx.NewPlan(component, $"{Label(release.Tag)} · {nr.Label}");
            plan.Meta("source", asset.Url);
            plan.Meta("variant", Variant);
            const string modelPath = DataDir + "/nvngx_dlssnr.dll";
            // A model shipped in the zip would be the same path twice: ours, chosen for this GPU, wins.
            foreach (var (relative, file) in FilesIn(addons).Where(f => !f.Relative.Equals(modelPath, StringComparison.OrdinalIgnoreCase)))
                plan.AddFile(NrRules.AddonPath(ctx, relative), file);
            plan.AddFile(NrRules.AddonPath(ctx, modelPath), model);
            AddShaders(ctx, plan, shaders);
            RenoDxNrComponent.RefuseModified(plan, ctx, n => n.StartsWith("renodx-dlss", StringComparison.OrdinalIgnoreCase)
                                                           || n.StartsWith("dlss5-nr", StringComparison.OrdinalIgnoreCase));
            RenoDxNrComponent.DropListed(plan, ctx, RenoDxNrComponent.AddonName);
            RenoDxNrComponent.DropListed(plan, ctx, NrAddonPackage.Addon64);
            plan.Note(Tx.Get("gitc.note"));
            return plan.Build();
        }
        finally
        {
            Releases.Cleanup(temp);
        }
    }

    /// <summary>
    /// Into HDLSS5's own shader folder; or, when the user already has Uplift.fx where ReShade looks, over that copy
    /// (the original is saved and comes back on removal), so the effect is never listed twice.
    /// </summary>
    private static void AddShaders(GameContext ctx, PlanBuilder plan, string shaders)
    {
        var place = FindShaders(ctx);
        if (place.Folder == null && place.Outside == null)
        {
            foreach (var (relative, file) in FilesIn(shaders))
                plan.AddFile($"{ShaderPrefix}/Shaders/{relative}", file);
            // Without the key ReShade searches its default folder; a list holding only ours would hide it.
            if (plan.Ini(ctx.Scan.ReShadeConfig).Get("GENERAL", "EffectSearchPaths") == null)
                plan.IniListAdd(ctx.Scan.ReShadeConfig, "GENERAL", "EffectSearchPaths", DefaultEffectSearchPath);
            plan.IniListAdd(ctx.Scan.ReShadeConfig, "GENERAL", "EffectSearchPaths", ShaderSearchPath);
            return;
        }
        DropSearchPaths(plan, ctx);
        if (place.Folder is { } folder)
        {
            foreach (var (relative, file) in FilesIn(shaders))
                plan.AddFile(folder.Length == 0 ? relative : folder + "/" + relative, file);
            plan.Note(Tx.Get("gitc.note.shaderInPlace", folder.Length == 0 ? EffectFile : folder + "/" + EffectFile));
        }
        else plan.Note(Tx.Get("gitc.note.shaderOutside", place.Outside!));
        if (place.Others.Count > 0) plan.Note(Tx.Get("gitc.note.shaderTwice", string.Join(", ", place.Others)));
    }

    /// <summary>
    /// HDLSS5's shader folder is no longer used: its search path goes, and so does ReShade's default one when it
    /// was written only to keep it (the key did not exist before).
    /// </summary>
    internal static void DropSearchPaths(PlanBuilder plan, GameContext ctx)
    {
        if (plan.Existing?.Files.Any(f => f.Path.StartsWith(ShaderPrefix + "/", StringComparison.OrdinalIgnoreCase)) != true) return;
        plan.IniListDrop(ctx.Scan.ReShadeConfig, "GENERAL", "EffectSearchPaths", ShaderSearchPath);
        if (plan.Existing.IniEdits.Any(e => e.Kind == IniEditKind.ListAdd && e.Previous == null && e.Applied
                && e.Key.Equals("EffectSearchPaths", StringComparison.OrdinalIgnoreCase) && e.Value == DefaultEffectSearchPath))
            plan.IniListDrop(ctx.Scan.ReShadeConfig, "GENERAL", "EffectSearchPaths", DefaultEffectSearchPath);
    }

    private static string? FolderWith(string root, string folder, string file) =>
        Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories)
            .Where(d => Path.GetFileName(d).Equals(folder, StringComparison.OrdinalIgnoreCase) && File.Exists(Path.Combine(d, file)))
            .OrderBy(d => d.Length).FirstOrDefault();

    private static IEnumerable<(string Relative, string File)> FilesIn(string folder) =>
        Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
            .Select(f => (Path.GetRelativePath(folder, f).Replace('\\', '/'), f));
}
