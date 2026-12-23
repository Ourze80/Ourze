using System.Security;
using System.Text;
using System.Text.Json;
using Hdlss.Core.Diagnostics;
using Hdlss.Core.Games;
using Hdlss.Core.IO;
using Hdlss.Core.Transactions;
using Microsoft.Win32;

namespace Hdlss.Core.Components;

/// <summary>
/// The values under HKCU\SOFTWARE\Khronos\Vulkan\LoaderSettings. Behind an interface so tests never
/// touch the real registry. The real implementation writes only HDLSS5's own value under HKCU.
/// </summary>
public interface ILoaderSettingsRegistry
{
    /// <summary>Value name (a settings file path) → DWORD data, or null when the value is not a DWORD.</summary>
    IReadOnlyDictionary<string, int?> Values();
    /// <summary>Adds the value <paramref name="path"/> = DWORD 0 (enabled).</summary>
    void Register(string path);
    /// <summary>Deletes the value <paramref name="path"/>; no error when missing.</summary>
    void Unregister(string path);
}

internal sealed class WindowsLoaderSettingsRegistry : ILoaderSettingsRegistry
{
    public const string KeyPath = @"SOFTWARE\Khronos\Vulkan\LoaderSettings";

    public IReadOnlyDictionary<string, int?> Values()
    {
        var result = new Dictionary<string, int?>(StringComparer.OrdinalIgnoreCase);
        using var key = Registry.CurrentUser.OpenSubKey(KeyPath);
        if (key == null) return result;
        foreach (var name in key.GetValueNames())
            result[name] = key.GetValueKind(name) == RegistryValueKind.DWord && key.GetValue(name) is int v ? v : null;
        return result;
    }

    public void Register(string path)
    {
        using var key = Registry.CurrentUser.CreateSubKey(KeyPath, writable: true);
        key.SetValue(path, 0, RegistryValueKind.DWord);
    }

    public void Unregister(string path)
    {
        using var key = Registry.CurrentUser.OpenSubKey(KeyPath, writable: true);
        key?.DeleteValue(path, throwOnMissingValue: false);
    }
}

public enum VulkanLoaderResult
{
    /// <summary>The settings file is registered and used by the loader.</summary>
    Active,
    /// <summary>No game needs it: file and registry value are gone.</summary>
    NotNeeded,
    /// <summary>Another program's settings file is registered: ours is written but not registered.</summary>
    Foreign,
    /// <summary>File or registry could not be written (logged).</summary>
    Failed,
}

/// <summary>
/// Makes per-game Vulkan layers load however the game is started (Steam, shortcut, HDLSS5), through
/// the Vulkan loader settings file. One file per Windows user, shared by every HDLSS5 copy, at
/// %LOCALAPPDATA%\HDLSS5\vulkan\vk_loader_settings.json, registered as a DWORD 0 value named after its
/// full path under HKCU\SOFTWARE\Khronos\Vulkan\LoaderSettings. One settings_array entry per game,
/// limited to that game's executables (app_keys); "unordered_layer_location" keeps every other layer
/// (Steam overlay, drivers) working. The loader uses only the first valid file it finds, so when
/// another program's file is registered (e.g. vkconfig) HDLSS5 leaves it alone and does not register ours.
/// <para>
/// Ownership: several HDLSS5 copies (dev build, portable) share the file, each with its own data folder
/// and game states. Which copy wrote an entry is kept in a sidecar file next to it (<see cref="OwnersFileName"/>),
/// not inside the loader file, so the loader only ever reads the exact, verified format (the sidecar is written
/// first). A copy with the layer installed for a game takes that game's entry over when it differs from what
/// it needs. A copy without the layer removes only its own entry; another copy's or an ownerless entry only
/// when its layer files are gone, or when the owning copy's data folder no longer exists.
/// </para>
/// </summary>
public sealed class VulkanLoaderSettings
{
    public const string FileName = "vk_loader_settings.json";
    public const string OwnersFileName = "hdlss5-owners.json";

    private readonly ILoaderSettingsRegistry _registry;
    private readonly Log _log;
    private readonly string _owner;
    private readonly string _mutexName;

    /// <param name="owner">This copy's identity: its data folder (full path).</param>
    public VulkanLoaderSettings(string folder, ILoaderSettingsRegistry registry, Log log, string owner)
    {
        SettingsPath = Path.GetFullPath(Path.Combine(folder, FileName));
        OwnersPath = Path.GetFullPath(Path.Combine(folder, OwnersFileName));
        _registry = registry;
        _log = log;
        _owner = Path.GetFullPath(owner);
        _mutexName = @"Local\HDLSS5.vkls." + FileHash.OfBytes(Encoding.UTF8.GetBytes(SettingsPath.ToUpperInvariant()))[..16];
    }

    /// <summary>The real per-user instance: %LOCALAPPDATA%\HDLSS5\vulkan and HKCU, owned by this copy's data folder.</summary>
    public static VulkanLoaderSettings ForCurrentUser(Log log, string dataFolder) =>
        new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HDLSS5", "vulkan"),
            new WindowsLoaderSettingsRegistry(), log, dataFolder);

    public string SettingsPath { get; }
    public string OwnersPath { get; }

    public sealed record Layer(string Name, string Manifest);

    /// <summary>One settings_array entry: the game's executables and its layers, in loading order. Owner is not written to the loader file.</summary>
    public sealed record Entry(IReadOnlyList<string> AppKeys, IReadOnlyList<Layer> Layers, string? Owner = null);

    /// <summary>
    /// Executables the entry applies to. Always the configured one. For store games (not manual ones,
    /// whose exe may sit in a shared folder) also every other .exe of the same folder and bitness that imports
    /// vulkan-1.dll and is not a launcher/crash reporter/installer: some games start a different exe of
    /// the folder than the one HDLSS5 picked.
    /// </summary>
    public static IReadOnlyList<string> AppKeys(Game game) => AppKeys(game, ImportsVulkan);

    internal static IReadOnlyList<string> AppKeys(Game game, Func<string, bool> usesVulkan)
    {
        var keys = new List<string> { Path.GetFullPath(game.Exe) };
        if (game.Store == GameStore.Manual) return keys;
        // The layer DLL loads only in processes of its own bitness.
        Func<string, bool> sameBits = ExecutableDetector.RunsAs32(game) ? PeFile.IsPe32 : PeFile.IsPe64;
        try
        {
            foreach (var file in Directory.EnumerateFiles(game.ExeFolder, "*.exe").Order(StringComparer.OrdinalIgnoreCase))
            {
                var full = Path.GetFullPath(file);
                if (keys.Contains(full, StringComparer.OrdinalIgnoreCase) || ExecutableDetector.IsServiceExecutable(full)
                    || !sameBits(full) || !usesVulkan(full)) continue;
                keys.Add(full);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return keys;
    }

    private static bool ImportsVulkan(string exe)
    {
        try { return PeFile.Read(exe).Imports.Contains("vulkan-1.dll", StringComparer.OrdinalIgnoreCase); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or EndOfStreamException or ArgumentException) { return false; }
    }

    /// <summary>The entry this game needs now, or null: no managed Vulkan ReShade, or its layer files were changed.</summary>
    public static Entry? Desired(Game game, GameState state, string folder)
    {
        if (!game.HasExe || Vulkan.InstalledReShadeJson(state) is not { } manifest) return null;
        if (Vulkan.ModifiedLayerFile(state, folder) != null) return null;
        // Same order as VK_INSTANCE_LAYERS in Vulkan.StartInfo: ReShade, then the Feeder layer.
        var layers = new List<Layer> { new(Vulkan.ReShadeLayer, PathGuard.Resolve(folder, manifest)) };
        if (Vulkan.HasFeedLayer(state)) layers.Add(new(Vulkan.FeedLayer, PathGuard.Resolve(folder, Vulkan.FeedJson)));
        return new Entry(AppKeys(game), layers);
    }

    /// <summary>Adds, updates or removes this copy's entry for the game to match its current state. Never throws.</summary>
    public VulkanLoaderResult Sync(GameContext ctx) => Sync(ctx.Game, ctx.State, ctx.Folder);

    public VulkanLoaderResult Sync(Game game, GameState state, string folder)
    {
        Entry? desired;
        try { desired = Desired(game, state, folder); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HdlssException)
        {
            _log.Warn($"Impostazioni Vulkan per {game.Name}", ex);
            desired = null;
        }
        return Update(folder, desired);
    }

    /// <summary>Removes this copy's entry of the game in <paramref name="folder"/>. Idempotent, never throws.</summary>
    public VulkanLoaderResult Remove(string folder) => Update(folder, null);

    /// <summary>
    /// Drops this copy's (and ownerless) entries whose executables, layer manifests or layer DLLs no longer
    /// exist, and entries of copies whose data folder is gone. Paths on a drive that is not connected are kept. Never throws.
    /// </summary>
    public VulkanLoaderResult Prune() => Update(null, null);

    /// <summary>A registered settings file of another program the loader would use, or null.</summary>
    public string? ForeignFile()
    {
        try { return ForeignFile(_registry.Values()); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException) { return null; }
    }

    /// <summary>True when our file is registered, no other file competes, and it holds an entry for this game's exe.</summary>
    public bool IsActiveFor(GameContext ctx) => IsActiveFor(ctx.Game, ctx.State, ctx.Folder);

    /// <summary>True only when the entry in the file is exactly the one this game needs now.</summary>
    internal bool IsActiveFor(Game game, GameState state, string folder)
    {
        try
        {
            var values = _registry.Values();
            if (!IsRegistered(values) || ForeignFile(values) != null) return false;
            if (Desired(game, state, folder) is not { } desired) return false;
            return Read().Any(e => Belongs(e, folder) && Matches(e, desired));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or JsonException or HdlssException) { return false; }
    }

    /// <summary>The entries currently in the file, with their owners (empty when there is none).</summary>
    public IReadOnlyList<Entry> Entries() => Read();

    private VulkanLoaderResult Update(string? gameFolder, Entry? desired)
    {
        try
        {
            using var mutex = new Mutex(false, _mutexName);
            var owned = false;
            try
            {
                try { owned = mutex.WaitOne(TimeSpan.FromSeconds(10)); }
                catch (AbandonedMutexException) { owned = true; }
                if (!owned) throw new IOException("vk_loader_settings.json is busy");
                var entries = ReadOrReset();
                if (gameFolder != null)
                {
                    if (desired != null)
                    {
                        // This copy has the layer installed and is the one acting now: an entry that already says
                        // the same thing stays (whoever owns it); any other entry for the folder is taken over.
                        // An ownerless (or orphaned) match is adopted.
                        if (!entries.Any(e => Belongs(e, gameFolder) && Matches(e, desired) && e.Owner != null && !OwnerGone(e.Owner)))
                        {
                            entries.RemoveAll(e => Belongs(e, gameFolder));
                            entries.Add(desired with { Owner = _owner });
                        }
                    }
                    else
                    {
                        // No layer here: remove our own entry; another copy's or an ownerless one only when its
                        // layer files are gone (e.g. this copy just removed ReShade from that folder).
                        entries.RemoveAll(e => Belongs(e, gameFolder) && (IsMine(e) || Stale(e)));
                    }
                }
                // An orphan (its copy's data folder is gone) has nobody left to remove it: drop it. Otherwise
                // only our own and ownerless entries, and only when their game is gone.
                entries.RemoveAll(e => (e.Owner != null && OwnerGone(e.Owner)) || ((e.Owner == null || IsMine(e)) && Stale(e)));
                return Commit(entries);
            }
            finally { if (owned) mutex.ReleaseMutex(); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            _log.Warn("Impostazioni del loader Vulkan", ex);
            return VulkanLoaderResult.Failed;
        }
    }

    private bool IsMine(Entry e) => e.Owner != null && SamePath(e.Owner, _owner);

    /// <summary>Same executables and same layers, in the same order (paths compared case-insensitively).</summary>
    private static bool Matches(Entry a, Entry b) =>
        a.AppKeys.Select(Full).SequenceEqual(b.AppKeys.Select(Full), StringComparer.OrdinalIgnoreCase)
        && a.Layers.Count == b.Layers.Count
        && a.Layers.Zip(b.Layers).All(p => p.First.Name == p.Second.Name && SamePath(p.First.Manifest, p.Second.Manifest));

    /// <summary>The owner's data folder is missing on a drive that is connected.</summary>
    private static bool OwnerGone(string owner) => RootExists(owner) && !Directory.Exists(owner);

    private VulkanLoaderResult Commit(List<Entry> entries)
    {
        var values = _registry.Values();
        if (entries.Count == 0)
        {
            if (File.Exists(SettingsPath)) { File.Delete(SettingsPath); _log.Info("Impostazioni Vulkan: nessun gioco, file rimosso"); }
            if (File.Exists(OwnersPath)) File.Delete(OwnersPath);
            if (values.Keys.Any(IsOurs)) _registry.Unregister(SettingsPath);
            return VulkanLoaderResult.NotNeeded;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        // Owners first: if the settings write is interrupted, an entry never ends up without its owner.
        WriteIfChanged(OwnersPath, SerializeOwners(entries));
        if (WriteIfChanged(SettingsPath, Serialize(entries))) _log.Info($"Impostazioni Vulkan aggiornate: {entries.Count} giochi");

        if (ForeignFile(values) is { } foreign)
        {
            // Two enabled files: the loader would pick one of them. Leave the other program's file in charge.
            if (values.Keys.Any(IsOurs)) _registry.Unregister(SettingsPath);
            _log.Warn($"Impostazioni Vulkan: è già registrato un altro file ({foreign}), il nostro non viene registrato");
            return VulkanLoaderResult.Foreign;
        }
        if (!IsRegistered(values)) _registry.Register(SettingsPath);
        return VulkanLoaderResult.Active;
    }

    private static bool WriteIfChanged(string path, byte[] data)
    {
        if (File.Exists(path) && File.ReadAllBytes(path).AsSpan().SequenceEqual(data)) return false;
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp, data);
            File.Move(temp, path, overwrite: true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
        return true;
    }

    private bool IsOurs(string name) => SamePath(name, SettingsPath);

    private static bool SamePath(string a, string b) => string.Equals(Full(a), Full(b), StringComparison.OrdinalIgnoreCase);

    private bool IsRegistered(IReadOnlyDictionary<string, int?> values) =>
        values.Any(v => IsOurs(v.Key) && v.Value == 0);

    /// <summary>An enabled value (DWORD 0) naming an existing vk_loader_settings.json that is not ours.</summary>
    private string? ForeignFile(IReadOnlyDictionary<string, int?> values) =>
        values.Where(v => v.Value == 0 && !IsOurs(v.Key)
                          && string.Equals(Path.GetFileName(v.Key), FileName, StringComparison.OrdinalIgnoreCase)
                          && File.Exists(v.Key))
              .Select(v => v.Key).FirstOrDefault();

    private static string Full(string path)
    {
        try { return Path.GetFullPath(path).TrimEnd('\\'); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return path; }
    }

    private static bool RootExists(string path)
    {
        var root = Path.GetPathRoot(Full(path));
        return string.IsNullOrEmpty(root) || Directory.Exists(root);
    }

    private static string LayerDir(Entry entry) => entry.Layers.Count > 0 ? Path.GetDirectoryName(Full(entry.Layers[0].Manifest)) ?? "" : "";

    private static bool Belongs(Entry entry, string gameFolder)
    {
        var dir = Path.GetFullPath(Path.Combine(gameFolder, Vulkan.Dir));
        return entry.Layers.Any(l => string.Equals(Path.GetDirectoryName(Full(l.Manifest)), dir, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// The game is gone: no executable left, or a layer manifest or the DLL it names is missing.
    /// Never stale while a path is on a drive that is not connected (unplugged disk, unmapped share).
    /// </summary>
    private static bool Stale(Entry entry)
    {
        if (entry.Layers.Count == 0) return true;
        if (entry.AppKeys.Concat(entry.Layers.Select(l => l.Manifest)).Any(p => !RootExists(p))) return false;
        return !entry.AppKeys.Any(File.Exists) || entry.Layers.Any(l => !File.Exists(l.Manifest) || LayerLibraryMissing(l.Manifest));
    }

    private static bool LayerLibraryMissing(string manifest)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(manifest));
            if (!doc.RootElement.TryGetProperty("layer", out var layer) || !layer.TryGetProperty("library_path", out var lib)
                || lib.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(lib.GetString())) return true;
            var path = lib.GetString()!;
            if (!Path.IsPathRooted(path)) path = Path.Combine(Path.GetDirectoryName(manifest)!, path);
            return !File.Exists(path);
        }
        catch (JsonException) { return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }   // locked, not gone
    }

    private List<Entry> ReadOrReset()
    {
        try { return Read(); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            _log.Warn("Impostazioni Vulkan illeggibili: vengono ricostruite", ex);
            return [];
        }
    }

    private List<Entry> Read()
    {
        var entries = new List<Entry>();
        if (!File.Exists(SettingsPath)) return entries;
        var owners = ReadOwners();
        using var doc = JsonDocument.Parse(File.ReadAllBytes(SettingsPath));
        if (!doc.RootElement.TryGetProperty("settings_array", out var array) || array.ValueKind != JsonValueKind.Array) return entries;
        foreach (var item in array.EnumerateArray())
        {
            var keys = item.TryGetProperty("app_keys", out var k) && k.ValueKind == JsonValueKind.Array
                ? k.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).ToList() : [];
            var layers = new List<Layer>();
            if (item.TryGetProperty("layers", out var l) && l.ValueKind == JsonValueKind.Array)
                foreach (var layer in l.EnumerateArray())
                    if (layer.ValueKind == JsonValueKind.Object
                        && layer.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String
                        && layer.TryGetProperty("path", out var path) && path.ValueKind == JsonValueKind.String)
                        layers.Add(new(name.GetString()!, path.GetString()!));
            var entry = new Entry(keys, layers);
            entries.Add(entry with { Owner = owners.GetValueOrDefault(LayerDir(entry)) });
        }
        return entries;
    }

    /// <summary>Layer folder → owner data folder. A missing or unreadable sidecar means "no owners" (ownerless entries).</summary>
    private Dictionary<string, string> ReadOwners()
    {
        var owners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!File.Exists(OwnersPath)) return owners;
            using var doc = JsonDocument.Parse(File.ReadAllBytes(OwnersPath));
            if (doc.RootElement.TryGetProperty("owners", out var map) && map.ValueKind == JsonValueKind.Object)
                foreach (var p in map.EnumerateObject())
                    if (p.Value.ValueKind == JsonValueKind.String) owners[Full(p.Name)] = p.Value.GetString()!;
        }
        catch (JsonException ex) { _log.Warn("Proprietari delle impostazioni Vulkan illeggibili", ex); }
        return owners;
    }

    private static byte[] SerializeOwners(IEnumerable<Entry> entries)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            w.WriteStartObject();
            w.WriteStartObject("owners");
            foreach (var e in entries.Where(e => e.Owner != null && e.Layers.Count > 0)) w.WriteString(LayerDir(e), e.Owner);
            w.WriteEndObject();
            w.WriteEndObject();
        }
        return ms.ToArray();
    }

    internal static byte[] Serialize(IEnumerable<Entry> entries)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            w.WriteStartObject();
            w.WriteString("file_format_version", "1.0.0");
            w.WriteStartArray("settings_array");
            foreach (var entry in entries)
            {
                w.WriteStartObject();
                w.WriteStartArray("app_keys");
                foreach (var key in entry.AppKeys) w.WriteStringValue(key);
                w.WriteEndArray();
                w.WriteStartArray("layers");
                foreach (var layer in entry.Layers)
                {
                    w.WriteStartObject();
                    w.WriteString("name", layer.Name);
                    w.WriteString("path", layer.Manifest);
                    w.WriteBoolean("treat_as_implicit_manifest", false);
                    w.WriteString("control", "on");
                    w.WriteEndObject();
                }
                w.WriteStartObject();
                w.WriteString("control", "unordered_layer_location");
                w.WriteEndObject();
                w.WriteEndArray();
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        return ms.ToArray();
    }
}
