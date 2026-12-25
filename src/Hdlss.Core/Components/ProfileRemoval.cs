using Hdlss.Core.Diagnostics;
using Hdlss.Core.Games;
using Hdlss.Core.Settings;
using Hdlss.Core.Text;
using Hdlss.Core.Transactions;

namespace Hdlss.Core.Components;

/// <summary>
/// «Elimina profilo» → «Rimuovi prima le mod»: removes every component HDLSS5 installed in the game, one
/// transaction each, in an order that never removes something another installed component still needs
/// (add-ons before ReShade, NR before its loader). Any failure or cancellation stops here: what was already
/// removed stays removed (each step is atomic), the rest stays installed, and the profile is not deleted.
/// </summary>
public static class ProfileRemoval
{
    /// <summary>Plans the removal of one component (the app asks about files changed by others here).</summary>
    public delegate Task<ChangePlan> Planner(GameContext ctx, string componentId, CancellationToken cancel);

    /// <summary>Installed components HDLSS5 manages in this game's mod folder.</summary>
    public static int InstalledCount(GameContext ctx) => ctx.State.Components.Count;

    /// <summary>The next component that can be removed now: nothing installed depends on it. Null when none is left.</summary>
    public static string? Next(GameContext ctx)
    {
        var installed = ctx.State.Components.Keys.ToList();
        if (installed.Count == 0) return null;
        var free = installed.Where(id => !ComponentCatalog.Dependents(ctx, id).Any()).ToList();
        if (free.Count == 0) throw new BlockedException(Tx.Get("profile.removeOrder", string.Join(", ", installed.Select(ComponentCatalog.NameOf))));
        // Components that need others go first, then the catalog in reverse (loaders and ReShade last).
        return free.OrderBy(id => NeedsOthers(id) ? 0 : 1).ThenByDescending(CatalogIndex).First();
    }

    /// <summary>Removes everything; throws (and leaves the profile alone) at the first failure.</summary>
    public static async Task RemoveAllAsync(ComponentService service, GameContext ctx, Planner plan,
        IProgress<OperationProgress>? progress, CancellationToken cancel)
    {
        var steps = 0;
        while (Next(ctx) is { } id)
        {
            cancel.ThrowIfCancellationRequested();
            var name = ComponentCatalog.NameOf(id);
            progress?.Report(new OperationProgress(Tx.Get("profile.removing", name)));
            var removal = await plan(ctx, id, cancel);
            await Task.Run(() => service.Apply(ctx, removal, progress), cancel);   // refreshes ctx, syncs the Vulkan loader
            if (ctx.Installed(id) || ++steps > 100) throw new HdlssException(Tx.Get("profile.removeStuck", name));
        }
    }

    /// <summary>
    /// «Elimina profilo». With <paramref name="removeMods"/> every installed component is removed first; any
    /// failure throws before the profile is touched. Otherwise the mods stay in the game and the per-game
    /// choices are kept so they are still managed if the game comes back. The caller saves the settings.
    /// Returns true when mods were left in the game.
    /// </summary>
    public static async Task<bool> DeleteProfileAsync(AppSettings settings, ComponentService service, Game game, GameContext? ctx,
        bool removeMods, Planner plan, IProgress<OperationProgress>? progress, CancellationToken cancel)
    {
        if (removeMods && ctx != null) await RemoveAllAsync(service, ctx, plan, progress, cancel);
        cancel.ThrowIfCancellationRequested();
        var modsLeft = ctx != null && InstalledCount(ctx) > 0;
        GameProfiles.Delete(settings, game, modsLeft);
        return modsLeft;
    }

    /// <summary>Default planner: the plain removal plan (refuses files changed by other programs).</summary>
    public static Planner Plain(ComponentService service) => (ctx, id, _) => Task.FromResult(service.PlanRemoval(ctx, id));

    private static bool NeedsOthers(string id) =>
        ComponentCatalog.All.FirstOrDefault(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase)) is { } c
        && (c.Requires.Count > 0 || c is ComponentBase { NeedsReShade: true });

    private static int CatalogIndex(string id)
    {
        for (var i = 0; i < ComponentCatalog.All.Count; i++)
            if (string.Equals(ComponentCatalog.All[i].Id, id, StringComparison.OrdinalIgnoreCase)) return i;
        return int.MaxValue;   // not in the catalog (older records): a leaf, removed first
    }
}
