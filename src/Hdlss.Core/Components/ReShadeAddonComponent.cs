using System.Text.RegularExpressions;
using Hdlss.Core.Diagnostics;
using Hdlss.Core.IO;
using Hdlss.Core.Text;
using Hdlss.Core.Transactions;

namespace Hdlss.Core.Components;

/// <summary>
/// Any ReShade add-on the user downloaded (Nexus Mods, GitHub…): the .addon64 / .addon file plus,
/// when present, the folder with the same name next to it (DLLs, shaders, manifest), copied next
/// to the add-on. Import only: there is nothing to download. Every import is added to the same
/// record, so earlier add-ons stay tracked; "Rimuovi" takes all of them away.
/// </summary>
public sealed partial class ReShadeAddonComponent : ComponentBase, ILocalImport
{
    public const string ComponentId = "reshade-addon";
    /// <summary>Record meta: the imported add-on file names, separated by '|'.</summary>
    public const string AddonsMeta = "addons";
    public const int MaxFiles = 2000;
    public const long MaxBytes = 2L * 1024 * 1024 * 1024;

    public override string Id => ComponentId;
    public override string Name => Tx.Get("rsa.name");
    public override string Description => Tx.Get("rsa.desc");
    public override ComponentCategory Category => ComponentCategory.Shaders;
    public override bool NeedsReShade => true;
    public string ImportLabel => Tx.Get("rsa.importLabel");
    public string ImportFilter => Tx.Get("rsa.importFilter");
    public bool ImportOnly => true;

    [GeneratedRegex(@"^renodx-", RegexOptions.IgnoreCase)] private static partial Regex RenoDxName();
    [GeneratedRegex(@"^(dlss5-nr|gitc-uplift|uplift\.)", RegexOptions.IgnoreCase)] private static partial Regex NrName();

    protected override void CheckBlockers(GameContext ctx, List<string> blockers) => ReShadeAddons.RequireAddonSupport(ctx, blockers);

    public override Task<ChangePlan> PlanInstallAsync(GameContext ctx, IReadOnlyDictionary<string, string> options,
        IProgress<OperationProgress>? progress, CancellationToken cancel) =>
        throw new HdlssException(Tx.Get("rsa.err.importOnly"));

    /// <summary>Add-on file names recorded for this game (import order).</summary>
    public static IReadOnlyList<string> Installed(ComponentRecord? record) =>
        record != null && record.Meta.TryGetValue(AddonsMeta, out var list)
            ? list.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : [];

    public Task<ChangePlan> PlanImportAsync(GameContext ctx, string file, IProgress<OperationProgress>? progress, CancellationToken cancel)
    {
        var name = Path.GetFileName(file);
        var ext = Path.GetExtension(name);
        if (!File.Exists(file) || !(ext.Equals(".addon64", StringComparison.OrdinalIgnoreCase) || ext.Equals(".addon", StringComparison.OrdinalIgnoreCase)))
            throw new HdlssException(Tx.Get("rsa.err.pick"));
        if (RenoDxName().IsMatch(name)) throw new HdlssException(Tx.Get("rsa.err.renodx", name));
        if (NrName().IsMatch(name) || NrAddonInfo.Read(file) != null) throw new HdlssException(Tx.Get("rsa.err.nr", name));
        if (!PeFile.IsPe64(file)) throw new HdlssException(Tx.Get("rsa.err.notX64", name));

        var baseName = Path.GetFileNameWithoutExtension(name);
        var addonRel = PathGuard.Normalize(ReShadeAddons.AddonTarget(ctx, name));
        var folderRel = PathGuard.Normalize(ReShadeAddons.AddonTarget(ctx, baseName));
        var companion = Companion(file, baseName);

        var existing = ctx.State.Get(Id);
        // Same add-on imported again (update): its own files are replaced, everything else stays owned.
        var others = Installed(existing)
            .Where(n => !string.Equals(Path.GetFileNameWithoutExtension(n), baseName, StringComparison.OrdinalIgnoreCase)).ToList();

        var plan = ctx.NewPlan(this, string.Join(", ", others.Append(name)));
        plan.Meta("source", "local file");
        plan.Meta(AddonsMeta, string.Join("|", others.Append(name)));
        // Files that already sit in the game, identical and owned by nobody: their original is the same
        // file, so "Rimuovi" restores it, i.e. leaves it in place. Tell the user up front.
        bool AlreadyThere(string rel, string source) =>
            ctx.State.OwnerOf(rel) == null && FileHash.Equal(FileHash.OfFileOrNull(plan.Full(rel)), FileHash.OfFile(source));
        var addonAlready = AlreadyThere(addonRel, file);
        int folderAlready = 0;
        plan.AddFile(addonRel, file);
        int count = 0;
        if (companion != null)
        {
            long total = 0;
            try
            {
                var links = Links(companion);
                if (links.Count > 0) throw new HdlssException(Tx.Get("rsa.err.nestedLinks", baseName, string.Join(", ", links.Take(5))));
                foreach (var f in Directory.EnumerateFiles(companion, "*", new EnumerationOptions
                         {
                             RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false,
                         }))
                {
                    cancel.ThrowIfCancellationRequested();
                    if (++count > MaxFiles) throw new HdlssException(Tx.Get("rsa.err.tooMany", baseName, MaxFiles));
                    total += new FileInfo(f).Length;
                    if (total > MaxBytes) throw new HdlssException(Tx.Get("rsa.err.tooBig", baseName, MaxBytes / (1024 * 1024 * 1024)));
                    var rel = folderRel + "/" + Path.GetRelativePath(companion, f).Replace('\\', '/');
                    if (AlreadyThere(PathGuard.Normalize(rel), f)) folderAlready++;
                    plan.AddFile(rel, f);
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                throw new HdlssException(Tx.Get("rsa.err.folderAccess", baseName, ex.Message));
            }
        }
        if (existing != null)
            foreach (var f in existing.Files)
                if (!BelongsTo(f.Path, ctx, baseName, folderRel)) plan.Want(f.Path);

        plan.Note(count > 0 ? Tx.Get("rsa.note.withFolder", name, baseName, count) : Tx.Get("rsa.note.single", name));
        if (others.Count > 0) plan.Note(Tx.Get("rsa.note.kept", string.Join(", ", others)));
        var already = new List<string>();
        if (addonAlready) already.Add(name);
        if (folderAlready > 0) already.Add(Tx.Get("rsa.note.alreadyFolder", folderAlready, baseName));
        if (already.Count > 0) plan.Note(Tx.Get("rsa.note.already", string.Join(", ", already)));
        plan.Note(Tx.Get("rsa.note.remove"));
        plan.Note(Tx.Get("hdr.note.manual"));
        return Task.FromResult(plan.Build());
    }

    /// <summary>
    /// The folder named like the add-on next to the picked file, or null when there is none. A junction or
    /// symbolic link is refused: installing only the add-on without its files would silently break it.
    /// </summary>
    private static string? Companion(string file, string baseName)
    {
        var dir = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(file))!, baseName);
        if (!Directory.Exists(dir)) return null;
        if (new DirectoryInfo(dir).Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new HdlssException(Tx.Get("rsa.err.junction", baseName));
        return dir;
    }

    /// <summary>
    /// Junctions / symbolic links (folders or files) inside the add-on's folder, as relative paths. They are
    /// never followed; copying the rest without them would leave the add-on incomplete without saying so.
    /// </summary>
    private static List<string> Links(string root)
    {
        var links = new List<string>();
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(root));
        int seen = 0;
        while (pending.Count > 0 && seen <= MaxFiles * 2)
        {
            foreach (var entry in pending.Pop().EnumerateFileSystemInfos())
            {
                seen++;
                if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint)) links.Add(Path.GetRelativePath(root, entry.FullName).Replace('\\', '/'));
                else if (entry is DirectoryInfo dir) pending.Push(dir);
            }
        }
        return links;
    }

    /// <summary>True when the recorded path is this add-on (any extension) or inside its folder.</summary>
    private static bool BelongsTo(string path, GameContext ctx, string baseName, string folderRel) =>
        string.Equals(path, PathGuard.Normalize(ReShadeAddons.AddonTarget(ctx, baseName + ".addon64")), StringComparison.OrdinalIgnoreCase)
        || string.Equals(path, PathGuard.Normalize(ReShadeAddons.AddonTarget(ctx, baseName + ".addon")), StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(folderRel + "/", StringComparison.OrdinalIgnoreCase);
}
