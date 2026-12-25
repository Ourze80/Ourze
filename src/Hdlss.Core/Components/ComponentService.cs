using Hdlss.Core.Diagnostics;
using Hdlss.Core.Text;
using Hdlss.Core.Transactions;

namespace Hdlss.Core.Components;

/// <summary>Plan → preview → apply workflow shared by every component.</summary>
public sealed class ComponentService(Services services)
{
    public static void CheckGlobal(GameContext ctx)
    {
        if (ctx.Game.MissingReason != null) throw new BlockedException(ctx.Game.MissingReason);
        if (ctx.Game.ProtectedReason != null) throw new BlockedException(ctx.Game.ProtectedReason);
        if (!IO.PeFile.IsProgram(ctx.Game.Exe) && !Games.XboxLibrary.IsDeclaredX64(ctx.Game, ctx.Game.Exe)) throw new BlockedException(Tx.Get("svc.notX64"));
        if (AntiCheatBlock(ctx) is { } antiCheat) throw new BlockedException(antiCheat);
        GameLauncher.EnsureClosed(ctx.Game);
    }

    /// <summary>The anti-cheat reason that blocks this game, or null: none found, or the user unlocked this game.</summary>
    public static string? AntiCheatBlock(GameContext ctx) =>
        ctx.Scan.AntiCheat == null || Unlocked(ctx.Services.Settings, ctx.Game.Id) ? null : ctx.Scan.AntiCheat;

    /// <summary>Read-only lookup (no profile is created): safe from background threads.</summary>
    public static bool Unlocked(Settings.AppSettings settings, string gameId) =>
        settings.Profiles.TryGetValue(gameId, out var p) && p.AllowAntiCheat;

    public async Task<ChangePlan> PlanInstallAsync(GameContext ctx, IComponent component, IReadOnlyDictionary<string, string> options,
        IProgress<OperationProgress>? progress, CancellationToken cancel)
    {
        CheckGlobal(ctx);
        var blockers = component.Blockers(ctx);
        if (blockers.Count > 0) throw new BlockedException(string.Join("\n", blockers));
        var plan = await component.PlanInstallAsync(ctx, options, progress, cancel);
        services.Log.Info($"Anteprima {component.Name} per {ctx.Game.Name}: {plan.Files.Count} file");
        return plan;
    }

    public async Task<ChangePlan> PlanImportAsync(GameContext ctx, IComponent component, string file,
        IProgress<OperationProgress>? progress, CancellationToken cancel)
    {
        // The RenoDX HDR button also takes any other ReShade add-on (an HDR add-on under another name, for
        // example): it goes to the "downloaded ReShade add-ons" card instead of being refused.
        if (component.Id == RenoDxHdrComponent.ComponentId
            && !Path.GetFileName(file).StartsWith("renodx-", StringComparison.OrdinalIgnoreCase)
            && Path.GetExtension(file).ToLowerInvariant() is ".addon64" or ".addon")
        {
            var other = ComponentCatalog.Get(ReShadeAddonComponent.ComponentId);
            var redirected = await PlanImportAsync(ctx, other, file, progress, cancel);
            redirected.Notes.Insert(0, Tx.Get("rsa.note.viaHdr", other.Name));
            return redirected;
        }
        if (component is not ILocalImport importer) throw new HdlssException(Tx.Get("svc.noImport", component.Name));
        CheckGlobal(ctx);
        var blockers = component.Blockers(ctx);
        if (blockers.Count > 0) throw new BlockedException(string.Join("\n", blockers));
        return await importer.PlanImportAsync(ctx, file, progress, cancel);
    }

    public ChangePlan PlanRemoval(GameContext ctx, string componentId, bool force = false)
    {
        CheckGlobal(ctx);
        var record = ctx.State.Get(componentId) ?? throw new HdlssException(Tx.Get("svc.notManaged"));
        var dependents = ComponentCatalog.Dependents(ctx, componentId).ToList();
        if (dependents.Count > 0)
            throw new BlockedException(Tx.Get("svc.removeFirst", string.Join(", ", dependents.Select(d => d.Name))));
        return RemovalPlanner.Plan(services.Store, ctx.State, ctx.StateStamp, ctx.Game.Name, record, force);
    }

    public Journal Apply(GameContext ctx, ChangePlan plan, IProgress<OperationProgress>? progress)
    {
        GameLauncher.EnsureClosed(ctx.Game);
        try { return services.Engine.Apply(plan, progress); }
        finally
        {
            ctx.Refresh();
            SyncVulkanLoader(ctx);
        }
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _notices = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Keeps the game's Vulkan loader settings entry in step with what is installed (outside the game
    /// folder, so not part of the transaction). A failure never undoes the change: it is logged and
    /// left as a notice for that game's page.
    /// </summary>
    public void SyncVulkanLoader(GameContext ctx)
    {
        if (services.VulkanLoader is not { } loader) return;
        if (loader.Sync(ctx) == VulkanLoaderResult.Failed && (Vulkan.UsesLayers(ctx) || ctx.Api == Games.GraphicsApi.Vulkan))
            _notices[ctx.Game.Id] = Tx.Get(GameLauncher.RelaunchedByStore(ctx.Game) ? "vk.settings.failedSteam" : "vk.settings.failed", ctx.Game.Name);
    }

    /// <summary>The message left for this game by its last change (then cleared), or null.</summary>
    public string? TakeNotice(string gameId) => _notices.TryRemove(gameId, out var notice) ? notice : null;
}
