using Hdlss.Core.IO;
using Hdlss.Core.Settings;

namespace Hdlss.Core.Games;

/// <summary>
/// «Elimina profilo»: takes a game off HDLSS5's list (the game itself is never touched) and brings it back.
/// Only edits <see cref="AppSettings"/>; the caller saves it. Mods are handled by <c>ProfileRemoval</c>.
/// </summary>
public static class GameProfiles
{
    /// <summary>
    /// Manual game → dropped from <see cref="AppSettings.ManualGames"/>; store game → hidden, so the next scan
    /// does not bring it back. With <paramref name="modsLeftInGame"/> the per-game choices (executable, mod
    /// folder, anti-cheat unlock) are kept, so re-adding the game finds and manages those mods again.
    /// </summary>
    public static void Delete(AppSettings settings, Game game, bool modsLeftInGame)
    {
        if (game.Store == GameStore.Manual)
            settings.ManualGames.RemoveAll(m => SameManual(m, game.Id));
        else
        {
            if (!settings.HiddenGames.Contains(game.Id)) settings.HiddenGames.Add(game.Id);
            settings.HiddenGameInfo.RemoveAll(h => h.Id == game.Id);
            settings.HiddenGameInfo.Add(new HiddenGameEntry
            {
                Id = game.Id, Name = game.Name, Root = game.Root,
                Exe = !string.IsNullOrEmpty(game.Exe) ? game.Exe : game.DeclaredExe ?? "",
            });
        }
        if (!modsLeftInGame) settings.Profiles.Remove(game.Id);
        // A store game keeps its custom name for when it is shown again; a deleted manual game starts over.
        if (!modsLeftInGame && game.Store == GameStore.Manual) settings.CustomNames.Remove(game.Id);
        if (settings.LastGameId == game.Id) settings.LastGameId = null;
    }

    /// <summary>
    /// Saves a deletion. When saving fails the in-memory settings go back to <paramref name="before"/> (what
    /// is still on disk), so the app never shows a deletion that would come back at the next start.
    /// Returns the error, or null when saved.
    /// </summary>
    public static Exception? Commit(AppSettings settings, AppSettings before, Action save)
    {
        try { save(); return null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            settings.RestoreFrom(before);
            return ex;
        }
    }

    public const int MaxNameLength = 80;

    /// <summary>
    /// «Rinomina»: changes only the name HDLSS5 shows, and saves. Empty input restores the original name.
    /// When saving fails the old name stays. Returns the error, or null when saved (or nothing to change).
    /// </summary>
    public static Exception? Rename(AppSettings settings, Game game, string? input, Action save)
    {
        var original = game.OriginalName ?? game.Name;
        var name = input?.Trim() ?? "";
        if (name == game.Name) return null;
        if (name.Length > MaxNameLength)
        {
            var length = char.IsHighSurrogate(name[MaxNameLength - 1]) ? MaxNameLength - 1 : MaxNameLength;
            name = name[..length].TrimEnd();
        }
        if (name.Length == 0) name = original;
        if (name == game.Name) return null;

        var before = settings.Clone();
        if (name == original) settings.CustomNames.Remove(game.Id);
        else settings.CustomNames[game.Id] = name;
        var error = Commit(settings, before, save);
        if (error != null) return error;
        game.OriginalName = original;
        game.Name = name;
        return null;
    }

    /// <summary>Hidden store games, by name (an id hidden by hand in settings.json is listed by its id).</summary>
    public static List<HiddenGameEntry> Hidden(AppSettings settings) =>
        settings.HiddenGames.Distinct()
            .Select(id => settings.HiddenGameInfo.FirstOrDefault(h => h.Id == id) ?? new HiddenGameEntry { Id = id, Name = id })
            .OrderBy(h => h.Name, StringComparer.CurrentCultureIgnoreCase).ToList();

    /// <summary>Shows a hidden game again at the next scan.</summary>
    public static bool Unhide(AppSettings settings, string gameId)
    {
        var removed = settings.HiddenGames.RemoveAll(id => id == gameId) > 0;
        settings.HiddenGameInfo.RemoveAll(h => h.Id == gameId);
        return removed;
    }

    /// <summary>The executable the user picked for a game (<paramref name="relative"/> to its root): it beats every guess.</summary>
    public static void ChooseExecutable(AppSettings settings, string gameId, string relative)
    {
        var profile = settings.Profile(gameId);
        profile.Target = relative;
        profile.TargetChosen = true;
    }

    /// <summary>
    /// «+ Aggiungi gioco»: the picked exe becomes the game's executable. The executable of a hidden store game un-hides that game instead of adding a
    /// duplicate (see <see cref="HiddenOwner"/>); otherwise the exe becomes a manual game (again, if its
    /// profile was deleted before). <paramref name="knownRoots"/> = install folders of the games listed now.
    /// Returns the id of the game to open. Throws <see cref="HdlssException"/> for a file that is not a program.
    /// </summary>
    public static string AddManual(AppSettings settings, string exe, IEnumerable<string>? knownRoots = null)
    {
        var game = GameLibrary.Manual(exe);
        var hidden = HiddenOwner(settings, game.Exe, knownRoots ?? []);
        if (hidden != null)
        {
            Unhide(settings, hidden.Id);
            if (PathGuard.IsUnder(game.Exe, hidden.Root)) ChooseExecutable(settings, hidden.Id, PathGuard.RelativeTo(hidden.Root, game.Exe));
            return hidden.Id;
        }
        settings.HiddenGames.RemoveAll(id => id == game.Id);
        // Added again: whatever was chosen for it since, the exe picked now is the one.
        if (settings.Profiles.TryGetValue(game.Id, out var profile)) (profile.Target, profile.TargetChosen) = (null, false);
        if (!settings.ManualGames.Any(m => SameManual(m, game.Id)))
            settings.ManualGames.Add(new ManualGameEntry { Exe = game.Exe, Name = game.Name });
        return game.Id;
    }

    /// <summary>
    /// The hidden store game this exe belongs to, or null. Only a close match counts: the game's own exe, or an
    /// exe whose folder is the game's root or one of its binaries folders (bin, x64, Binaries\Win64…), with no
    /// other known game root in between. A hidden "library" folder that holds other games never captures them.
    /// </summary>
    internal static HiddenGameEntry? HiddenOwner(AppSettings settings, string exe, IEnumerable<string> knownRoots)
    {
        var candidates = settings.HiddenGameInfo.Where(h => h.Root.Length > 0 && settings.HiddenGames.Contains(h.Id)).ToList();
        if (candidates.Count == 0) return null;
        var folder = Path.GetDirectoryName(exe)!;
        var gameRoot = GameLibrary.ManualRoot(exe);
        var roots = knownRoots.Concat(candidates.Select(c => c.Root)).Where(r => !string.IsNullOrEmpty(r)).ToList();
        foreach (var h in candidates)
        {
            if (h.Exe.Length > 0 && Same(h.Exe, exe)) return h;
            if (!Same(folder, h.Root) && !Same(gameRoot, h.Root) && !IsUnrealBinariesOf(folder, h.Root)) continue;
            // Another game installed inside this one, holding the exe: the exe is that game's, not this one's.
            if (roots.Any(r => !Same(r, h.Root) && PathGuard.IsUnder(r, h.Root) && PathGuard.IsUnder(exe, r))) continue;
            return h;
        }
        return null;
    }

    /// <summary>&lt;root&gt;\&lt;Project&gt;\Binaries\Win64 (or WinGDK).</summary>
    private static bool IsUnrealBinariesOf(string folder, string root)
    {
        var dir = new DirectoryInfo(folder);
        return dir.Name is "Win64" or "WinGDK" && dir.Parent is { Name: "Binaries" } bin && bin.Parent?.Parent is { } install && Same(install.FullName, root);
    }

    private static bool Same(string a, string b)
    {
        try { return string.Equals(Path.GetFullPath(a).TrimEnd('\\'), Path.GetFullPath(b).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }

    private static bool SameManual(ManualGameEntry entry, string gameId)
    {
        try { return GameLibrary.ManualId(entry.Exe) == gameId; }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }
}
