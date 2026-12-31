using Hdlss.Core.Games;
using Hdlss.Core.Storage;

namespace Hdlss.Core.Settings;

public sealed class ManualGameEntry
{
    public string Exe { get; set; } = "";
    public string Name { get; set; } = "";
}

/// <summary>A store game whose profile the user deleted: what Settings needs to list it and bring it back.</summary>
public sealed class HiddenGameEntry
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>Install folder, so adding one of its executables by hand shows the store game again.</summary>
    public string Root { get; set; } = "";
    /// <summary>The game's own executable when it was hidden (resolved or store-declared), or empty.</summary>
    public string Exe { get; set; } = "";
}

public sealed class AppSettings
{
    public string Language { get; set; } = "it";
    public List<string> ExtraSteamLibraries { get; set; } = [];
    public List<string> ExtraXboxLibraries { get; set; } = [];
    public List<ManualGameEntry> ManualGames { get; set; } = [];
    public List<string> HiddenGames { get; set; } = [];
    /// <summary>Name and folder of the games in <see cref="HiddenGames"/> (filled by «Elimina profilo»).</summary>
    public List<HiddenGameEntry> HiddenGameInfo { get; set; } = [];
    public Dictionary<string, GameProfile> Profiles { get; set; } = [];
    /// <summary>Game id → display name chosen with «Rinomina». Only what HDLSS5 shows: files and ids are untouched.</summary>
    public Dictionary<string, string> CustomNames { get; set; } = [];
    /// <summary>Folder of an HDLSS5 1.x installation (contains <c>data</c> and <c>nr-packages</c>).</summary>
    public string? LegacyAppDir { get; set; }
    public string? LastGameId { get; set; }
    /// <summary>Shows paths, options, every component, 1.x details and history.</summary>
    public bool AdvancedMode { get; set; }
    public int KeepJournalsPerGame { get; set; } = 10;
    public long DownloadCacheLimitMb { get; set; } = 2048;
    /// <summary>App and logo color, "#RRGGBB" (null = logo cyan).</summary>
    public string? AccentColor { get; set; }

    public GameProfile Profile(string gameId)
    {
        if (!Profiles.TryGetValue(gameId, out var p)) Profiles[gameId] = p = new GameProfile();
        return p;
    }

    public static AppSettings Load(AppPaths paths) => (JsonFile.Read<AppSettings>(paths.SettingsFile) ?? new AppSettings()).Normalize();
    public void Save(AppPaths paths) => JsonFile.Write(paths.SettingsFile, this);

    /// <summary>
    /// A hand-edited settings.json may hold <c>null</c> for a list or map ("hiddenGames": null): every
    /// collection becomes empty instead, and null entries inside are dropped.
    /// </summary>
    public AppSettings Normalize()
    {
        ExtraSteamLibraries = ExtraSteamLibraries?.Where(x => x != null).ToList() ?? [];
        ExtraXboxLibraries = ExtraXboxLibraries?.Where(x => x != null).ToList() ?? [];
        ManualGames = ManualGames?.Where(x => x != null).ToList() ?? [];
        foreach (var m in ManualGames) { m.Exe ??= ""; m.Name ??= ""; }
        ManualGames.RemoveAll(m => m.Exe.Length == 0);
        HiddenGames = HiddenGames?.Where(x => !string.IsNullOrEmpty(x)).ToList() ?? [];
        HiddenGameInfo = HiddenGameInfo?.Where(x => x != null).ToList() ?? [];
        foreach (var h in HiddenGameInfo) { h.Id ??= ""; h.Name ??= ""; h.Root ??= ""; h.Exe ??= ""; }
        Profiles = Profiles == null ? [] : Profiles.Where(p => p.Value != null).ToDictionary(p => p.Key, p => p.Value);
        CustomNames = CustomNames?.Where(p => !string.IsNullOrWhiteSpace(p.Value)).ToDictionary(p => p.Key, p => p.Value) ?? [];
        Language ??= "it";
        return this;
    }

    /// <summary>A separate copy (JSON round trip), to roll back an in-memory change whose save failed.</summary>
    public AppSettings Clone() =>
        System.Text.Json.JsonSerializer.Deserialize<AppSettings>(JsonFile.Serialize(this), JsonFile.Options)!.Normalize();

    /// <summary>Puts every setting back to the values of <paramref name="other"/> (same instance, shared by all services).</summary>
    public void RestoreFrom(AppSettings other)
    {
        foreach (var p in typeof(AppSettings).GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
            if (p.CanRead && p.CanWrite) p.SetValue(this, p.GetValue(other));
    }
}
