using System.Text.RegularExpressions;
using Hdlss.Core.IO;
using Hdlss.Core.Text;
using Hdlss.Core.Transactions;

namespace Hdlss.Core.Components;

public enum CompatKind { Loader, NrAddons }

public sealed record CompatIssue(string Text, bool Fixable, CompatKind Kind = CompatKind.Loader);

/// <summary>
/// Keeps ReShade and OptiScaler working together. The usual breakage with other tools is a
/// double hook: ReShade as dxgi.dll and OptiScaler as another proxy both hooking the swap chain.
/// The supported layout is OptiScaler as the proxy loading ReShade64.dll ([Plugins] LoadReshade=true),
/// so OptiScaler can do DLSS 5 while ReShade carries HDR and the other add-ons.
/// </summary>
public static class Compatibility
{
    public static List<CompatIssue> Check(GameContext ctx)
    {
        var issues = new List<CompatIssue>();
        var s = ctx.Scan;
        var reshade = ctx.State.Get(ReShadeComponent.ComponentId);
        var loader = reshade?.Files.Select(f => f.Path).FirstOrDefault(p => p.EndsWith(".dll", StringComparison.OrdinalIgnoreCase));
        bool opti = s.OptiScalerProxy != null, viaOpti = ReShadeComponent.ViaOptiScaler(ctx);

        if (s.ReShadeLoaders.Count > 1)
            issues.Add(new(Tx.Get("compat.reshadeTwice", s.ReShadeLoaders.Count, string.Join(", ", s.ReShadeLoaders)), false));

        if (ReShadeComponent.WrongBitness(ctx) is { } wrongBits)
            issues.Add(new(wrongBits, false));
        else if (reshade != null && loader != null && ctx.Api != Games.GraphicsApi.Vulkan)
        {
            var desired = ReShadeComponent.DesiredLoader(ctx, loader);
            if (viaOpti && !loader.Equals("ReShade64.dll", StringComparison.OrdinalIgnoreCase))
                issues.Add(new(Tx.Get("compat.separate", loader, s.OptiScalerProxy), true));
            else if (!viaOpti && loader.Equals("ReShade64.dll", StringComparison.OrdinalIgnoreCase))
                issues.Add(new(Tx.Get("compat.optiGone"), true));
            else if (viaOpti && !string.Equals(IniDocument.Load(PathGuard.Resolve(ctx.Folder, "OptiScaler.ini")).Get("Plugins", "LoadReshade"), "true", StringComparison.OrdinalIgnoreCase))
                issues.Add(new(Tx.Get("compat.loadReshadeOff"), true));
            // An older API guessed from the imports of a 64-bit exe is no reason to move a working loader.
            else if (!string.Equals(desired, loader, StringComparison.OrdinalIgnoreCase) && !viaOpti && !ctx.LegacyApiGuessed)
                issues.Add(new(Tx.Get("compat.shouldUse", desired), true));
        }
        // Vulkan game with ReShade installed as a DirectX proxy (the API was unknown at the time): it never loads.
        else if (reshade != null && loader != null && !Vulkan.IsReShadeDll(loader))
            issues.Add(new(Tx.Get("compat.vulkanLayer", loader), true));
        else if (reshade == null && opti && s.ReShadeLoaders.Any(l => FolderScan.ProxyNames.Contains(l, StringComparer.OrdinalIgnoreCase)))
            issues.Add(new(Tx.Get("compat.foreignReshade", s.ReShadeLoaders[0]), false));

        // Two Neural Rendering passes: OptiScaler with NR on plus a ReShade NR add-on.
        if (opti && OptiScalerNrEnabled(ctx) && s.Addons.Any(a => Regex.IsMatch(Path.GetFileName(a), "renodx-dlss|dlss5-feed", RegexOptions.IgnoreCase)))
            issues.Add(new(Tx.Get("compat.twoNr"), false));
        issues.AddRange(NrConflicts.Check(ctx));
        return issues;
    }

    public static bool OptiScalerNrEnabled(GameContext ctx)
    {
        var ini = PathGuard.Resolve(ctx.Folder, "OptiScaler.ini");
        return File.Exists(ini) && string.Equals(IniDocument.Load(ini).Get("DlssNr", "Enabled"), "true", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The plan that resolves the fixable issues (moving ReShade to the right loader), or null.</summary>
    public static ChangePlan? PlanFix(GameContext ctx)
    {
        var fixable = Check(ctx).Where(i => i.Fixable).ToList();
        if (fixable.Any(i => i.Kind == CompatKind.NrAddons) && NrConflicts.PlanFix(ctx) is { } cleanup) return cleanup;
        if (!fixable.Any(i => i.Kind == CompatKind.Loader)) return null;
        var reshade = (ReShadeComponent)ComponentCatalog.Get(ReShadeComponent.ComponentId);
        var plan = reshade.PlanRelocate(ctx);
        plan.Notes.Insert(0, Tx.Get("compat.fixNote"));
        return plan.IsEmpty ? null : plan;
    }
}
