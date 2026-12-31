using Hdlss.Core.Text;
using Hdlss.Core.Diagnostics;
using Hdlss.Core.Games;
using Hdlss.Core.Hardware;
using Hdlss.Core.IO;
using Hdlss.Core.Transactions;

namespace Hdlss.Core.Components;

/// <summary>Rules shared by every Neural Rendering path: only one NR injector per game.</summary>
public static class NrRules
{
    public static readonly string[] Injectors = [RenoDxNrComponent.ComponentId, FeederComponent.ComponentId, OptiScalerComponent.ComponentId];

    public static void CheckSingleInjector(GameContext ctx, string self, List<string> blockers)
    {
        foreach (var other in Injectors.Where(i => i != self && DoesNr(ctx, i)))
            blockers.Add(Tx.Get("nrr.otherInstalled", ComponentCatalog.NameOf(other)));
        var owned = ctx.State.Components.Values.SelectMany(c => c.Files).Select(f => f.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var addon in ctx.Scan.NrAddons().Where(a => !owned.Contains(a)))
            blockers.Add(Tx.Get("nrr.foreignAddon", addon));
    }

    /// <summary>
    /// True when the component is installed and runs a Neural Rendering pass. OptiScaler Standard
    /// is only an upscaler: it can sit next to ReShade + RenoDX NR without a second NR pass.
    /// </summary>
    public static bool DoesNr(GameContext ctx, string id) =>
        ctx.State.Get(id) is { } r && (id != OptiScalerComponent.ComponentId || OptiScalerComponent.IsNrBuild(r));

    public static bool DoesNr(Transactions.ComponentRecord? r, string id) =>
        r != null && (id != OptiScalerComponent.ComponentId || OptiScalerComponent.IsNrBuild(r));

    /// <summary>
    /// The standalone "Modello NR" is only a model file: RenoDX NR and Feeder ship the same model,
    /// so they take it over (remove the standalone one, then install with the model included).
    /// </summary>
    public static bool CanTakeOverModel(string? owner) => owner == NrModelComponent.ComponentId;

    /// <summary>Component that must be removed before <paramref name="componentId"/> installs, or null.</summary>
    public static string? ModelToRelease(GameContext ctx, string componentId) =>
        componentId is RenoDxNrComponent.ComponentId or FeederComponent.ComponentId
        && CanTakeOverModel(ctx.State.OwnerOf("nvngx_dlssnr.dll")) ? NrModelComponent.ComponentId : null;

    public static void CheckGpu(GameContext ctx, List<string> blockers)
    {
        if (!ctx.Gpu.SupportsNr) blockers.Add(Tx.Get("nrr.noGpu"));
        else if (ctx.Gpu.DriverTooOld) blockers.Add(Tx.Get("nrr.oldDriver", ctx.Gpu.Driver, GpuInfo.MinimumDriver));
    }

    public static string ModelFile(GameContext ctx, out NrModel model)
    {
        model = NrModels.ForGpu(ctx.Gpu);
        return NrModels.Locate(model, ctx.Services.Paths.NrPackageCandidates(ctx.Services.Settings.LegacyAppDir));
    }

    /// <summary>Path (relative to the game folder) where ReShade looks for add-ons.</summary>
    public static string AddonPath(GameContext ctx, string fileName)
    {
        if (ctx.Scan.AddonFolder == "?") throw new BlockedException(AddonPathOutside(ctx));
        return ctx.Scan.AddonFolder.Length == 0 ? fileName : ctx.Scan.AddonFolder + "/" + fileName;
    }

    public static string AddonPathOutside(GameContext ctx) =>
        Tx.Get("nrr.addonOutside", ctx.Scan.AddonPathValue, ctx.Scan.ReShadeConfig);
}

/// <summary>Only the NR model DLL, for loaders that bring their own NR pass (OptiScaler F5).</summary>
public sealed class NrModelComponent : ComponentBase
{
    public const string ComponentId = "nr-model";
    public override string Id => ComponentId;
    public override string Name => Tx.Get("nrm.name");
    public override string Description => Tx.Get("nrm.desc");
    public override ComponentCategory Category => ComponentCategory.Upscaling;

    public override Task<string?> LatestVersionAsync(GameContext ctx, IReadOnlyDictionary<string, string> options, CancellationToken cancel) =>
        Task.FromResult<string?>(NrModels.ForGpu(ctx.Gpu).Label);

    public override bool ChecksGameFiles => true;

    protected override string? PresentVersion(GameContext ctx)
    {
        var file = PathGuard.Resolve(ctx.Folder, "nvngx_dlssnr.dll");
        if (!File.Exists(file)) return null;
        if (NrModels.Identify(file) is { } known) return known.Label;
        var v = PeFile.FileVersion(file);
        return v == null || v.Major == 0 ? null : v.ToString();
    }

    protected override ComponentStatus? DetectExternal(GameContext ctx)
    {
        var file = PathGuard.Resolve(ctx.Folder, "nvngx_dlssnr.dll");
        if (!File.Exists(file)) return null;
        var owner = ctx.State.OwnerOf("nvngx_dlssnr.dll");
        if (owner != null) return new ComponentStatus(ComponentStatusKind.External, Tx.Get("nrm.status.included", ComponentCatalog.NameOf(owner)));
        var model = NrModels.Identify(file);
        return new ComponentStatus(ComponentStatusKind.External, model != null ? Tx.Get("nrm.status.present", model.Label) : Tx.Get("nrm.status.presentVer", PeFile.FileVersion(file)));
    }

    protected override void CheckBlockers(GameContext ctx, List<string> blockers)
    {
        // DirectX 9/10 and OpenGL: only GITC Uplift does DLSS 5 there, and it keeps the model in its own folder.
        if (ctx.LegacyApi) { blockers.Add(Tx.Get("nrm.block.legacyApi", Name, ctx.Api.Label())); return; }
        NrRules.CheckGpu(ctx, blockers);
        var owner = ctx.State.OwnerOf("nvngx_dlssnr.dll");
        if (owner != null && owner != Id) blockers.Add(Tx.Get("nrm.block.together", ComponentCatalog.NameOf(owner)));
    }

    public override Task<ChangePlan> PlanInstallAsync(GameContext ctx, IReadOnlyDictionary<string, string> options,
        IProgress<OperationProgress>? progress, CancellationToken cancel)
    {
        if (ctx.LegacyApi) throw new BlockedException(Tx.Get("nrm.block.legacyApi", Name, ctx.Api.Label()));
        var file = NrRules.ModelFile(ctx, out var model);
        var plan = ctx.NewPlan(this, model.Label);
        plan.AddFile("nvngx_dlssnr.dll", file);
        return Task.FromResult(plan.Build());
    }
}

/// <summary>
/// RenoDX NR add-on for ReShade on games with native DLSS (DX12, or native Vulkan DLSS).
/// Installs the add-on, the NR model for the GPU and registers early loading. The "lecram12"
/// variant installs a locally imported DLSS5 NR 12.x package (add-ons + host folder) instead.
/// </summary>
public sealed class RenoDxNrComponent : ComponentBase
{
    public const string ComponentId = "renodx-nr";
    public const string AddonName = "renodx-dlss5.addon64";
    public const string Variant12 = "lecram12";
    public const string LecramHash = "79871879324053d49931a9f8c1865fcb83e8146df4a56b146d7a8a14cc7e70fe";
    public const string ShortFuseHash = "a8fd34b531fd22c3dbd008ed8fd3cbfcca2fb451729e19cd1fc2e4c85b5068d4";
    public const string Legacy85Hash = "ee99295d60426c9e05165ac4cb44a9ce773ff05b39bd7ae4a3c0f61e53b6c8a0";
    /// <summary>Lowest ReShade version DLSS5 NR 12.x supports.</summary>
    public static readonly Version MinReShade12 = new(6, 8);

    public override string Id => ComponentId;
    public override string Name => Tx.Get("rdx.name");
    public override string Description => Tx.Get("rdx.desc");
    public override IReadOnlyList<string> Requires => [ReShadeComponent.ComponentId];
    /// <summary>Label of the 12.x recorded for the game last loaded (for the drop-down when nothing is imported).</summary>
    private static volatile string? _installed12Label;
    public override bool IsRelevant(GameContext ctx) => true; // with a 12.x package it also fits games without native DLSS

    public override IReadOnlyList<ComponentOption> Options
    {
        get
        {
            var choices = new List<(string, string)> { ("lecram", Tx.Get("rdx.opt.lecram")) };
            var packages = NrAddonLibrary.Current?.Packages ?? [];
            var imported = packages.Count > 0 ? packages[0] : null;
            // The installed 12.x stays selectable by its label even when nothing is imported (manual copy).
            if (imported != null) choices.Add((Variant12, imported.Label));
            else if (_installed12Label != null) choices.Add((Variant12, _installed12Label));
            // Older imported versions stay selectable next to the newest one (a stable beside an alpha).
            foreach (var older in packages.Skip(1)) choices.Add((VariantFor(older), older.Label));
            choices.Add(("shortfuse", "ShortFuse 2026-10-16"));
            choices.Add((GitcUplift.Variant, Tx.Get("rdx.opt.gitc")));
            return [new("variant", Tx.Get("rdx.opt.variant"), choices, imported != null ? Variant12 : "lecram")];
        }
    }

    public override bool Supports32Bit => true;   // only the GITC Uplift variant, see OnlyGitc

    /// <summary>32-bit games and DirectX 9/10 / OpenGL: of all variants only GITC Uplift works there.</summary>
    public static bool OnlyGitc(GameContext ctx) => ctx.Is32 || ctx.LegacyApi;

    /// <summary>GITC Uplift is the default variant: the only one, or no imported 12.x and no DLSS for Lecram 10.8 to build on.</summary>
    public static bool PrefersGitc(GameContext ctx) => OnlyGitc(ctx)
        || ComponentCatalog.Get(ComponentId).Options[0].Default == "lecram"
        && !(ctx.Api is GraphicsApi.DX12 or GraphicsApi.Vulkan && ctx.HasNativeDlss);

    /// <summary>
    /// The default is a variant that can work on this game: an imported 12.x, Lecram 10.8 where the game has the
    /// DLSS it builds on (DX12, native Vulkan DLSS), GITC Uplift everywhere else.
    /// </summary>
    public override IReadOnlyList<ComponentOption> OptionsFor(GameContext ctx)
    {
        var option = Options[0];
        var only = OnlyGitc(ctx);
        var gitc = PrefersGitc(ctx);
        var choices = option.Choices.Where(c => !only || c.Value == GitcUplift.Variant)
            .Select(c => !gitc ? c
                : c.Value == GitcUplift.Variant ? (c.Value, Tx.Get("rdx.opt.gitcRec"))
                : c.Value == "lecram" ? (c.Value, "Lecram 10.8") : c).ToList();
        var fallback = gitc ? GitcUplift.Variant : option.Default;
        // Installed without a recorded choice (one-click install of earlier versions): show what is installed.
        if (ctx.State.Get(ComponentId) is { } record && !record.Meta.ContainsKey("variant") && VariantOf(record.Version) is { } installed
            && choices.Any(c => c.Item1 == installed)) fallback = installed;
        return [option with { Choices = choices, Default = fallback }];
    }

    internal static string VariantOf(string version) =>
        version.StartsWith(GitcUplift.Product, StringComparison.Ordinal) ? GitcUplift.Variant
        : version.StartsWith("Lecram 10.", StringComparison.Ordinal) ? "lecram"
        : version.StartsWith("ShortFuse", StringComparison.Ordinal) ? "shortfuse"
        : version.StartsWith("Lecram ", StringComparison.Ordinal) ? Variant12
        // Labels of earlier releases ("8.5-model (precedente)", "RenoDX NR 8.5"): an existing install is never moved to another variant.
        : "lecram";

    /// <summary>Option value of an imported package that is not the newest: "lecram12@15.6.76".</summary>
    public static string VariantFor(NrAddonPackage package) => $"{Variant12}@{NrAddonInfo.Format(package.Version)}";

    /// <summary>True for the newest imported 12.x ("lecram12") and for a pinned one ("lecram12@15.6.76").</summary>
    public static bool Is12(string? variant) =>
        variant == Variant12 || (variant?.StartsWith(Variant12 + "@", StringComparison.Ordinal) ?? false);

    /// <summary>The package a variant names: the pinned version when it is still imported, otherwise the newest.</summary>
    public static NrAddonPackage? PackageFor(NrAddonLibrary library, string? variant)
    {
        if (variant != null && variant.StartsWith(Variant12 + "@", StringComparison.Ordinal))
        {
            var wanted = variant[(Variant12.Length + 1)..];
            if (library.Packages.FirstOrDefault(p => NrAddonInfo.Format(p.Version) == wanted) is { } pinned) return pinned;
        }
        return library.Newest;
    }

    public static string VariantLabel(string? hash) => hash?.ToLowerInvariant() switch
    {
        LecramHash => "Lecram 10.8",
        ShortFuseHash => "ShortFuse 2026-10-16",
        Legacy85Hash => Tx.Get("rdx.variant.legacy"),
        _ => Tx.Get("rdx.variant.unknown"),
    };

    /// <summary>Label of an add-on file: known hashes first, then DLSS5 NR recognized by its content.</summary>
    public static string AddonLabel(string file)
    {
        var hash = FileHash.OfFile(file);
        if (hash.ToLowerInvariant() is LecramHash or ShortFuseHash or Legacy85Hash) return VariantLabel(hash);
        return NrAddonInfo.Identify(file) ?? VariantLabel(hash);
    }

    /// <summary>The NR add-on in the folder: RenoDX-named, GITC Uplift, or any DLSS5 NR build whatever its name.</summary>
    private static string? FindAddon(GameContext ctx) => Pick(ctx, ctx.Scan.Addons.Where(a =>
        Path.GetFileName(a).StartsWith("renodx-dlss", StringComparison.OrdinalIgnoreCase) || GitcUplift.IsAddon(a) || ctx.Scan.IsNrAddon(a)));

    /// <summary>
    /// With several add-ons (an old leftover next to the new one): the one this component installed, else the
    /// highest version (a DLSS5 NR build before an older RenoDX one). <c>NrConflicts</c> offers to remove the rest.
    /// </summary>
    private static string? Pick(GameContext ctx, IEnumerable<string> addons) => addons
        .OrderByDescending(a => ctx.State.OwnerOf(a) == ComponentId)
        .ThenByDescending(ctx.Scan.IsNrAddon)
        .ThenBy(GitcUplift.IsAddon)   // another product, numbered on its own: versions are compared within one product only
        .ThenByDescending(a => VersionOf(PathGuard.Resolve(ctx.Folder, a)))
        .ThenBy(a => a, StringComparer.OrdinalIgnoreCase)
        .FirstOrDefault();

    private static Version VersionOf(string file) => NrAddonInfo.Read(file) ?? PeFile.FileVersion(file) ?? new Version(0, 0);

    protected override ComponentStatus? DetectExternal(GameContext ctx)
    {
        var addon = FindAddon(ctx);
        return addon == null ? null
            : new ComponentStatus(ComponentStatusKind.External, Tx.Get("rdx.status.external", addon,
                GitcUplift.IsAddon(addon) ? GitcUplift.Product + " (ghostinthecamera)" : AddonLabel(PathGuard.Resolve(ctx.Folder, addon))));
    }

    private static bool Installed12(GameContext ctx) => Is12(ctx.State.Get(ComponentId)?.Meta.GetValueOrDefault("variant"));

    protected override void CheckBlockers(GameContext ctx, List<string> blockers)
    {
        NrRules.CheckGpu(ctx, blockers);
        NrRules.CheckSingleInjector(ctx, Id, blockers);
        // The DirectX check is in the plan: it only applies to 10.8 / ShortFuse, not to 12.x or GITC Uplift.
        if (ctx.State.Get(Id)?.Meta.GetValueOrDefault("variant") == GitcUplift.Variant)
            blockers.AddRange(GitcUplift.ReShadeBlockers(ctx));
        if (ctx.Installed(ReShadeComponent.ComponentId) && !ctx.Scan.ReShadeSupportsAddons && ctx.Api != GraphicsApi.Vulkan)
            blockers.Add(Tx.Get("rdx.block.noEarly"));
        if (Installed12(ctx)) blockers.AddRange(Lecram12Blockers(ctx));
        var owner = ctx.State.OwnerOf("nvngx_dlssnr.dll");
        if (owner != null && owner != Id && !NrRules.CanTakeOverModel(owner)) blockers.Add(Tx.Get("rdx.block.model", ComponentCatalog.NameOf(owner)));
    }

    /// <summary>Extra conditions of DLSS5 NR 12.x: ReShade 6.8+, and no Feeder / Lumenite / depth add-on.</summary>
    public static IReadOnlyList<string> Lecram12Blockers(GameContext ctx)
    {
        var list = new List<string>();
        if (ctx.Installed(FeederComponent.ComponentId)
            || ctx.Scan.Addons.Any(a => Path.GetFileName(a) is var n
                && (n.Equals(FeederComponent.FeedAddon, StringComparison.OrdinalIgnoreCase) || n.Contains("lumenite", StringComparison.OrdinalIgnoreCase))))
            list.Add(Tx.Get("rdx.block.feeder12"));
        if (ctx.Scan.ReShadeLoaders.Count == 1
            && PeFile.FileVersion(PathGuard.Resolve(ctx.Folder, ctx.Scan.ReShadeLoaders[0])) is { Major: > 0 } v && v < MinReShade12)
            list.Add(Tx.Get("rdx.block.reshade12", NrAddonInfo.Format(v), "6.8"));
        return list;
    }

    public override Task<string?> LatestVersionAsync(GameContext ctx, IReadOnlyDictionary<string, string> options, CancellationToken cancel)
    {
        var variant = Option(ctx, options, "variant");
        if (variant == GitcUplift.Variant) return LatestGitcAsync(ctx, cancel);
        if (Is12(variant))
            return Task.FromResult(PackageFor(ctx.Services.NrAddons, variant) is { } p ? $"{p.Label} · {NrModels.ForGpu(ctx.Gpu).Label}" : null);
        return Task.FromResult<string?>($"{VariantLabel(variant == "shortfuse" ? ShortFuseHash : LecramHash)} · {NrModels.ForGpu(ctx.Gpu).Label}");
    }

    private static async Task<string?> LatestGitcAsync(GameContext ctx, CancellationToken cancel)
    {
        var (release, _) = await GitcUplift.FindReleaseAsync(ctx, cancel);
        return $"{GitcUplift.Label(release.Tag)} · {NrModels.ForGpu(ctx.Gpu).Label}";
    }

    /// <summary>Add-on variant and NR model read from the files in the game folder.</summary>
    protected override string? PresentVersion(GameContext ctx)
    {
        var addon = FindAddon(ctx);
        var model = PathGuard.Resolve(ctx.Folder, "nvngx_dlssnr.dll");
        if (addon == null || !File.Exists(model)) return null;
        var full = PathGuard.Resolve(ctx.Folder, addon);
        var hash = FileHash.OfFile(full).ToLowerInvariant();
        var label = hash is LecramHash or ShortFuseHash ? VariantLabel(hash) : NrAddonInfo.Identify(full);
        if (label == null || NrModels.Identify(model) is not { } known) return null;
        return $"{label} · {known.Label}";
    }

    /// <summary>"Lecram 12.9.9 · model" when the NR add-on in the folder is a DLSS5 NR build, otherwise null.</summary>
    public static string? Present12(GameContext ctx)
    {
        var addon = Pick(ctx, ctx.Scan.Addons.Where(ctx.Scan.IsNrAddon));
        if (addon == null || NrAddonInfo.Identify(PathGuard.Resolve(ctx.Folder, addon)) is not { } label) return null;
        var model = PathGuard.Resolve(ctx.Folder, "nvngx_dlssnr.dll");
        return File.Exists(model) && NrModels.Identify(model) is { } known ? $"{label} · {known.Label}" : label;
    }

    public override Task<ChangePlan> PlanInstallAsync(GameContext ctx, IReadOnlyDictionary<string, string> options,
        IProgress<OperationProgress>? progress, CancellationToken cancel)
    {
        var variant = Option(ctx, options, "variant");
        if (variant != GitcUplift.Variant && OnlyGitc(ctx))
            throw new BlockedException(Tx.Get("rdx.block.onlyGitc", ctx.Is32 ? Tx.Get("game.bits32") : ctx.Api.Label()));
        if (variant == GitcUplift.Variant)
        {
            var gitcModel = NrRules.ModelFile(ctx, out var gitcNr);
            return GitcUplift.PlanAsync(ctx, this, gitcModel, gitcNr, progress, cancel);
        }
        if (Is12(variant))
        {
            var model12 = NrRules.ModelFile(ctx, out var nr12);
            return Task.FromResult(Plan12(ctx, model12, nr12, variant));
        }
        if (ctx.Api != GraphicsApi.DX12 && ctx.Api != GraphicsApi.Vulkan)
            throw new BlockedException(Tx.Get(ctx.Services.NrAddons.Newest != null ? "rdx.block.dxLecram12" : "rdx.block.dx"));
        var (file, hash) = variant == "shortfuse"
            ? ("renodx-dlss5-shortfuse.addon64", ShortFuseHash)
            : ("renodx-dlss5-lecram-10.8.addon64", LecramHash);
        var source = Bundled(ctx, file, hash);
        var model = NrRules.ModelFile(ctx, out var nr);

        var plan = ctx.NewPlan(this, $"{VariantLabel(hash)} · {nr.Label}");
        plan.Meta("variant", variant);
        plan.AddFile(NrRules.AddonPath(ctx, AddonName), source);
        plan.AddFile("nvngx_dlssnr.dll", model);
        DropListed(plan, ctx, NrAddonPackage.Addon64); // switching back from 12.x: the plan releases its files
        DropGitc(plan, ctx);
        plan.IniListAdd(ctx.Scan.ReShadeConfig, "ADDON", "LoadFromDllMain", AddonName);
        plan.Note(Tx.Get("rdx.note"));
        return Task.FromResult(plan.Build());
    }

    internal ChangePlan Plan12(GameContext ctx, string model, NrModel nr, string? variant = null)
    {
        var package = PackageFor(ctx.Services.NrAddons, variant) ?? throw new HdlssException(Tx.Get("rdx.err.noImported"));
        var blockers = Lecram12Blockers(ctx);
        if (blockers.Count > 0) throw new BlockedException(string.Join("\n", blockers));

        var plan = ctx.NewPlan(this, $"{package.Label} · {nr.Label}");
        plan.Meta("variant", variant ?? Variant12);
        foreach (var (relative, source) in package.Files())
            plan.AddFile(NrRules.AddonPath(ctx, relative), source);
        plan.AddFile("nvngx_dlssnr.dll", model);
        // The older renodx-dlss5.addon64 HDLSS wrote is not wanted any more: PlanBuilder.Build releases it
        // (back to the original) and its early-load entry is dropped here.
        DropListed(plan, ctx, AddonName);
        DropGitc(plan, ctx);
        plan.IniListAdd(ctx.Scan.ReShadeConfig, "ADDON", "LoadFromDllMain", NrAddonPackage.Addon64);
        plan.Note(Tx.Get("rdx.note12"));
        return plan.Build();
    }

    /// <summary>Takes a file name out of ReShade's LoadFromDllMain when this component put that file there before.</summary>
    internal static void DropListed(PlanBuilder plan, GameContext ctx, string addonName)
    {
        if (plan.Existing?.FindFile(NrRules.AddonPath(ctx, addonName)) == null) return;
        plan.IniListDrop(ctx.Scan.ReShadeConfig, "ADDON", "LoadFromDllMain", addonName);
    }

    /// <summary>Leaving GITC Uplift: its shader folder is no longer searched by ReShade (the files are released by the plan).</summary>
    private static void DropGitc(PlanBuilder plan, GameContext ctx)
    {
        RefuseModified(plan, ctx, n => n.StartsWith("gitc-uplift", StringComparison.OrdinalIgnoreCase)
                                       || GitcUplift.OldNames.Contains(n, StringComparer.OrdinalIgnoreCase));
        GitcUplift.DropSearchPaths(plan, ctx);
    }

    /// <summary>
    /// An add-on of the other variant that was changed since install would be left in place by the plan,
    /// giving two Neural Rendering add-ons: refuse instead.
    /// </summary>
    internal static void RefuseModified(PlanBuilder plan, GameContext ctx, Func<string, bool> otherVariant)
    {
        foreach (var file in plan.Existing?.Files.Where(f => otherVariant(Path.GetFileName(f.Path))) ?? [])
        {
            var current = FileHash.OfFileOrNull(plan.Full(file.Path));
            if (current != null && !FileHash.Equal(current, file.After) && !FileHash.Equal(current, file.Before))
                throw new BlockedException(Tx.Get("plan.modifiedByOtherApp", file.Path));
        }
    }

    /// <summary>
    /// A managed add-on that the user replaced by hand with a DLSS5 NR build (any version) is adopted:
    /// the record's After hash and version follow the file, so it is not "modified by another program"
    /// and removal still restores the pre-HDLSS original. Writes no game file; returns true when the
    /// state changed.
    /// </summary>
    public static bool AdoptManualReplacement(Services services, GameState state, bool track = true)
    {
        var changed = AdoptCore(services, state);
        if (!track) return changed; // background scans of other games must not change the open game's drop-down
        var r = state.Get(ComponentId);
        _installed12Label = r != null && Is12(r.Meta.GetValueOrDefault("variant")) && r.Version.StartsWith("Lecram ", StringComparison.Ordinal)
            ? r.Version.Split(" · ")[0] : null;
        return changed;
    }

    private static bool AdoptCore(Services services, GameState state)
    {
        if (state.Get(ComponentId) is not { } record) return false;
        string? label = null;
        bool changed = false;
        foreach (var file in record.Files.Where(f => f.Path.EndsWith(".addon64", StringComparison.OrdinalIgnoreCase)))
        {
            string full;
            try { full = Locations.Resolve(state.Folder, record.Roots, file.Path); }
            catch (Exception ex) when (ex is HdlssException or IOException or ArgumentException) { continue; }
            if (!File.Exists(full)) continue;
            string hash;
            try { hash = FileHash.OfFile(full); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            if (FileHash.Equal(hash, file.After) || FileHash.Equal(hash, file.Before)) continue;
            var identified = NrAddonInfo.Identify(full);
            if (identified == null) continue;
            file.After = hash;
            changed = true;
            if (label == null || !file.Path.Contains(NrAddonPackage.HostDir, StringComparison.OrdinalIgnoreCase)) label = identified;
            services.Log.Info($"Add-on sostituito a mano, adottato: {file.Path} · {identified}");
        }
        if (!changed) return false;
        var rest = record.Version.IndexOf(" · ", StringComparison.Ordinal) is var i and >= 0 ? record.Version[i..] : "";
        record.Version = label + rest;
        record.Meta["variant"] = Variant12;
        record.UpdatedAt = DateTime.Now;
        services.States.Save(state);
        return true;
    }

    internal static string Bundled(GameContext ctx, string file, string hash)
    {
        var path = Path.Combine(ctx.Services.Paths.Bundled, file);
        if (!File.Exists(path)) throw new HdlssException(Tx.Get("rdx.err.bundledMissing", file));
        if (!FileHash.Equal(FileHash.OfFile(path), hash) || !PeFile.IsPe64(path)) throw new HdlssException(Tx.Get("rdx.err.bundledHash", file));
        return path;
    }
}
