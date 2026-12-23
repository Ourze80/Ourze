using System.Text.Json;
using Hdlss.Core.Components;
using Hdlss.Core.Games;
using Hdlss.Core.Hardware;
using Hdlss.Core.Net;
using Hdlss.Core.Settings;
using Hdlss.Core.Transactions;
using Xunit;

namespace Hdlss.Core.Tests;

/// <summary>Never touches the real registry or %LOCALAPPDATA%: fake registry, settings folder inside the fixture.</summary>
[Collection("Services")]
public class VulkanLoaderSettingsTests : IDisposable
{
    private readonly Fixture _f = new();
    private readonly FakeRegistry _registry = new();
    private readonly VulkanLoaderSettings _loader;

    public VulkanLoaderSettingsTests()
    {
        _loader = new VulkanLoaderSettings(SettingsFolder, _registry, Diagnostics.Log.Null, _f.Paths.Data);
    }

    private string SettingsFolder => Path.Combine(_f.Root, "Local AppData", "HDLSS5", "vulkan");

    /// <summary>A second HDLSS5 copy (e.g. the portable one) sharing the same settings file and registry.</summary>
    private VulkanLoaderSettings OtherCopy(out string dataFolder)
    {
        dataFolder = Path.Combine(_f.Root, "Portable HDLSS5", "data-v2");
        Directory.CreateDirectory(dataFolder);
        return new VulkanLoaderSettings(SettingsFolder, _registry, Diagnostics.Log.Null, dataFolder);
    }

    public void Dispose() => _f.Dispose();

    private sealed class FakeRegistry : ILoaderSettingsRegistry
    {
        public Dictionary<string, int?> Data { get; } = new(StringComparer.OrdinalIgnoreCase);
        public int Registers { get; private set; }
        public IReadOnlyDictionary<string, int?> Values() => new Dictionary<string, int?>(Data, StringComparer.OrdinalIgnoreCase);
        public void Register(string path) { Registers++; Data[path] = 0; }
        public void Unregister(string path) => Data.Remove(path);
    }

    private Game NewGame(string id, string name, string exeName)
    {
        var folder = Path.Combine(_f.Root, "Steam Library", "steamapps", "common", name);
        Directory.CreateDirectory(folder);
        var exe = Path.Combine(folder, exeName);
        File.WriteAllBytes(exe, FakePe.Build(name, "1.0.0"));
        return new Game { Id = id, Name = name, Root = folder, Exe = exe, Store = GameStore.Steam };
    }

    private Game Poe() => NewGame("2694490", "Path of Exile 2", "PathOfExileSteam.exe");

    private GameState State(Game g) => _f.States.Load(g.Id, g.Folder);

    private void Install(Game g, bool feeder = false)
    {
        var b = new PlanBuilder(_f.Store, State(g), _f.States.Stamp(g.Folder), g.Name, ReShadeComponent.ComponentId, "ReShade", "6.8.0");
        b.AddFile(Vulkan.ReShadeDll, _f.PayloadFile(Guid.NewGuid().ToString("N"), "reshade"));
        b.AddBytes(Vulkan.ReShadeJson, Vulkan.LayerManifest(Vulkan.ReShadeLayer, "ReShade64.dll", reshade: true));
        _f.Engine.Apply(b.Build());
        if (!feeder) return;
        var fb = new PlanBuilder(_f.Store, State(g), _f.States.Stamp(g.Folder), g.Name, "feeder", "Feeder", "1");
        fb.AddFile(Vulkan.FeedDll, _f.PayloadFile(Guid.NewGuid().ToString("N"), "feed"));
        fb.AddBytes(Vulkan.FeedJson, Vulkan.LayerManifest(Vulkan.FeedLayer, "VkLayer_feed_vk.dll", reshade: false));
        _f.Engine.Apply(fb.Build());
    }

    private void Remove(Game g, string component) =>
        _f.Engine.Apply(RemovalPlanner.Plan(_f.Store, State(g), _f.States.Stamp(g.Folder), g.Name, State(g).Get(component)!, false));

    private VulkanLoaderResult Sync(Game g) => _loader.Sync(g, State(g), g.Folder);

    private static string Json(Game g, string rel) => Path.Combine(g.Folder, rel.Replace('/', '\\'));

    [Fact]
    public void Writes_the_verified_shape_and_registers_it_under_its_own_path()
    {
        var poe = Poe();
        Install(poe);
        Assert.Equal(VulkanLoaderResult.Active, Sync(poe));

        Assert.Equal("vk_loader_settings.json", Path.GetFileName(_loader.SettingsPath));
        Assert.Equal(0, _registry.Data[_loader.SettingsPath]);
        Assert.Single(_registry.Data);

        using var doc = JsonDocument.Parse(File.ReadAllText(_loader.SettingsPath));
        var root = doc.RootElement;
        Assert.Equal(["file_format_version", "settings_array"], root.EnumerateObject().Select(p => p.Name));
        Assert.Equal("1.0.0", root.GetProperty("file_format_version").GetString());
        var entry = Assert.Single(root.GetProperty("settings_array").EnumerateArray());
        Assert.Equal(["app_keys", "layers"], entry.EnumerateObject().Select(p => p.Name));
        Assert.Equal([poe.Exe], entry.GetProperty("app_keys").EnumerateArray().Select(e => e.GetString()));
        var layers = entry.GetProperty("layers").EnumerateArray().ToList();
        Assert.Equal(2, layers.Count);
        Assert.Equal(["name", "path", "treat_as_implicit_manifest", "control"], layers[0].EnumerateObject().Select(p => p.Name));
        Assert.Equal("VK_LAYER_reshade", layers[0].GetProperty("name").GetString());
        Assert.Equal(Json(poe, Vulkan.ReShadeJson), layers[0].GetProperty("path").GetString());
        Assert.False(layers[0].GetProperty("treat_as_implicit_manifest").GetBoolean());
        Assert.Equal("on", layers[0].GetProperty("control").GetString());
        var unordered = Assert.Single(layers[1].EnumerateObject());
        Assert.Equal("control", unordered.Name);
        Assert.Equal("unordered_layer_location", unordered.Value.GetString());
        // Paths with spaces are written as plain strings (only backslashes escaped).
        Assert.Contains(@"Steam Library\\steamapps\\common\\Path of Exile 2\\hdlss-vulkan\\ReShade64.json", File.ReadAllText(_loader.SettingsPath));
        // Ownership lives in the sidecar, never in the loader file.
        Assert.DoesNotContain("owner", File.ReadAllText(_loader.SettingsPath), StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(_loader.OwnersPath));
        Assert.Equal(Path.GetFullPath(_f.Paths.Data), Assert.Single(_loader.Entries()).Owner);
    }

    [Fact]
    public void Two_copies_share_the_file_and_neither_removes_the_other_copys_entry()
    {
        var copyB = OtherCopy(out _);
        var poe = Poe();                                   // managed by this copy (A)
        var other = NewGame("g2", "Other Vulkan Game", "OtherGame.exe");
        Install(poe);
        Install(other);                                    // stands in for copy B's install
        Assert.Equal(VulkanLoaderResult.Active, _loader.Sync(poe, State(poe), poe.Folder));
        Assert.Equal(VulkanLoaderResult.Active, copyB.Sync(other, State(other), other.Folder));

        // Each copy, with no ReShade of its own for the other's game, leaves that entry alone.
        Assert.Equal(VulkanLoaderResult.Active, copyB.Sync(poe, new GameState(), poe.Folder));
        Assert.Equal(VulkanLoaderResult.Active, copyB.Remove(poe.Folder));
        Assert.Equal(VulkanLoaderResult.Active, _loader.Sync(other, new GameState(), other.Folder));
        Assert.Equal(VulkanLoaderResult.Active, _loader.Remove(other.Folder));
        copyB.Prune();
        _loader.Prune();
        Assert.Equal(2, _loader.Entries().Count);

        // Each copy removes its own.
        Remove(poe, ReShadeComponent.ComponentId);
        Assert.Equal(VulkanLoaderResult.Active, _loader.Sync(poe, State(poe), poe.Folder));
        Assert.Equal([other.Exe], Assert.Single(_loader.Entries()).AppKeys);
        Assert.Equal(VulkanLoaderResult.NotNeeded, copyB.Remove(other.Folder));
        Assert.False(File.Exists(_loader.SettingsPath));
        Assert.False(File.Exists(_loader.OwnersPath));
        Assert.Empty(_registry.Data);
    }

    [Fact]
    public void An_ownerless_entry_survives_a_copy_without_the_layer_and_is_adopted_by_one_with_it()
    {
        var copyB = OtherCopy(out var dataB);
        var poe = Poe();
        Install(poe);
        Sync(poe);
        File.Delete(_loader.OwnersPath);                    // interrupted write / lost sidecar
        Assert.Null(Assert.Single(_loader.Entries()).Owner);

        // A copy with no layer for that game (unrelated Apply) leaves it alone.
        Assert.Equal(VulkanLoaderResult.Active, copyB.Sync(poe, new GameState(), poe.Folder));
        Assert.Equal(VulkanLoaderResult.Active, copyB.Remove(poe.Folder));
        copyB.Prune();
        Assert.Single(_loader.Entries());

        // The copy that has the layer installed adopts it.
        Sync(poe);
        Assert.Equal(Path.GetFullPath(_f.Paths.Data), Assert.Single(_loader.Entries()).Owner);

        // Ownerless and stale: removed by anyone.
        File.Delete(_loader.OwnersPath);
        File.Delete(Json(poe, Vulkan.ReShadeJson));
        Assert.Equal(VulkanLoaderResult.NotNeeded, copyB.Sync(poe, new GameState(), poe.Folder));
        Assert.Empty(_loader.Entries());
    }

    [Fact]
    public void A_second_copy_managing_the_same_folder_takes_over_a_different_entry_and_cleans_up_after_removal()
    {
        var copyB = OtherCopy(out var dataB);
        var poe = Poe();
        Install(poe);
        Sync(poe);                                         // owned by A: ReShade only
        Assert.True(_loader.IsActiveFor(poe, State(poe), poe.Folder));

        // Feeder installed (by copy B, sharing the folder): B wants a different entry.
        var fb = new PlanBuilder(_f.Store, State(poe), _f.States.Stamp(poe.Folder), poe.Name, "feeder", "Feeder", "1");
        fb.AddFile(Vulkan.FeedDll, _f.PayloadFile("feedB", "feed"));
        fb.AddBytes(Vulkan.FeedJson, Vulkan.LayerManifest(Vulkan.FeedLayer, "VkLayer_feed_vk.dll", reshade: false));
        _f.Engine.Apply(fb.Build());
        Assert.False(copyB.IsActiveFor(poe, State(poe), poe.Folder));   // entry doesn't match what B needs

        Assert.Equal(VulkanLoaderResult.Active, copyB.Sync(poe, State(poe), poe.Folder));
        var entry = Assert.Single(_loader.Entries());
        Assert.Equal(Path.GetFullPath(dataB), entry.Owner);
        Assert.Equal([Vulkan.ReShadeLayer, Vulkan.FeedLayer], entry.Layers.Select(l => l.Name));
        Assert.True(copyB.IsActiveFor(poe, State(poe), poe.Folder));
        // An identical entry is not churned by A: still B's.
        Sync(poe);
        Assert.Equal(Path.GetFullPath(dataB), Assert.Single(_loader.Entries()).Owner);

        // A removes everything: B's entry now points to missing files and goes.
        Remove(poe, "feeder");
        Remove(poe, ReShadeComponent.ComponentId);
        Assert.Equal(VulkanLoaderResult.NotNeeded, Sync(poe));
        Assert.Empty(_loader.Entries());
    }

    [Fact]
    public void Entries_of_a_copy_whose_data_folder_is_gone_are_pruned_by_another_copy()
    {
        var copyB = OtherCopy(out var dataB);
        var poe = Poe();
        Install(poe);
        copyB.Sync(poe, State(poe), poe.Folder);
        _loader.Prune();
        Assert.Single(_loader.Entries());

        Directory.Delete(dataB, recursive: true);
        Assert.Equal(VulkanLoaderResult.NotNeeded, _loader.Prune());
        Assert.Empty(_loader.Entries());
    }

    [Fact]
    public void A_foreign_file_registered_after_ours_takes_over_and_ours_is_unregistered()
    {
        var poe = Poe();
        Install(poe);
        Assert.Equal(VulkanLoaderResult.Active, Sync(poe));
        Assert.Equal(0, _registry.Data[_loader.SettingsPath]);

        var foreign = Path.Combine(_f.Root, "vkconfig", "vk_loader_settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(foreign)!);
        File.WriteAllText(foreign, "{}");
        _registry.Data[foreign] = 0;
        Assert.Equal(VulkanLoaderResult.Foreign, Sync(poe));
        Assert.False(_registry.Data.ContainsKey(_loader.SettingsPath));
        Assert.Equal(0, _registry.Data[foreign]);

        // The other tool goes away: ours is registered again on the next sync.
        _registry.Data.Remove(foreign);
        Assert.Equal(VulkanLoaderResult.Active, Sync(poe));
        Assert.Equal(0, _registry.Data[_loader.SettingsPath]);
    }

    [Fact]
    public void Entries_on_a_drive_that_is_not_connected_are_kept()
    {
        var missing = Enumerable.Range('D', 23).Select(c => $"{(char)c}:\\").FirstOrDefault(d => !Directory.Exists(d));
        if (missing == null) return;   // every drive letter in use: nothing to test
        var poe = Poe();
        Install(poe);
        Sync(poe);
        var unplugged = new VulkanLoaderSettings.Entry([missing + @"Games\Unplugged\Game.exe"],
            [new(Vulkan.ReShadeLayer, missing + @"Games\Unplugged\hdlss-vulkan\ReShade64.json")]);
        File.WriteAllBytes(_loader.SettingsPath, VulkanLoaderSettings.Serialize([.. _loader.Entries(), unplugged]));

        _loader.Prune();
        Assert.Equal(2, _loader.Entries().Count);
        Sync(poe);
        Assert.Contains(_loader.Entries(), e => e.AppKeys[0].StartsWith(missing, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void A_missing_layer_dll_makes_the_entry_stale()
    {
        var poe = Poe();
        Install(poe);
        Sync(poe);
        File.Delete(Json(poe, Vulkan.ReShadeDll));
        Assert.Equal(VulkanLoaderResult.NotNeeded, _loader.Prune());
        Assert.Empty(_loader.Entries());
    }

    [Fact]
    public void Feeder_layer_follows_ReShade_and_removing_ReShade_removes_the_entry_file_and_value()
    {
        var poe = Poe();
        Install(poe);
        Assert.Equal(VulkanLoaderResult.Active, Sync(poe));

        var fb = new PlanBuilder(_f.Store, State(poe), _f.States.Stamp(poe.Folder), poe.Name, "feeder", "Feeder", "1");
        fb.AddFile(Vulkan.FeedDll, _f.PayloadFile("feed", "feed"));
        fb.AddBytes(Vulkan.FeedJson, Vulkan.LayerManifest(Vulkan.FeedLayer, "VkLayer_feed_vk.dll", reshade: false));
        _f.Engine.Apply(fb.Build());
        Assert.Equal(VulkanLoaderResult.Active, Sync(poe));
        var layers = Assert.Single(_loader.Entries()).Layers;
        Assert.Equal([Vulkan.ReShadeLayer, Vulkan.FeedLayer], layers.Select(l => l.Name));
        Assert.Equal(Json(poe, Vulkan.FeedJson), layers[1].Manifest);

        Remove(poe, "feeder");
        Sync(poe);
        Assert.Equal([Vulkan.ReShadeLayer], Assert.Single(_loader.Entries()).Layers.Select(l => l.Name));

        Remove(poe, ReShadeComponent.ComponentId);
        Assert.Equal(VulkanLoaderResult.NotNeeded, Sync(poe));
        Assert.False(File.Exists(_loader.SettingsPath));
        Assert.Empty(_registry.Data);
    }

    [Fact]
    public void Two_games_get_one_entry_each_and_removing_one_keeps_the_other()
    {
        var poe = Poe();
        var other = NewGame("g2", "Other Vulkan Game", "OtherGame.exe");
        Install(poe);
        Install(other, feeder: true);
        Sync(poe);
        Sync(other);
        Assert.Equal(2, _loader.Entries().Count);
        Assert.Equal(1, _registry.Registers);

        Remove(other, "feeder");
        Remove(other, ReShadeComponent.ComponentId);
        Assert.Equal(VulkanLoaderResult.Active, Sync(other));
        var left = Assert.Single(_loader.Entries());
        Assert.Equal([poe.Exe], left.AppKeys);
        Assert.True(File.Exists(_loader.SettingsPath));
        Assert.Equal(0, _registry.Data[_loader.SettingsPath]);
    }

    [Fact]
    public void Entries_of_games_whose_exe_or_layer_is_gone_are_pruned()
    {
        var poe = Poe();
        var gone = NewGame("g2", "Uninstalled Game", "Gone.exe");
        var noLayer = NewGame("g3", "Broken Game", "Broken.exe");
        Install(poe);
        Install(gone);
        Install(noLayer);
        Sync(poe); Sync(gone); Sync(noLayer);
        Assert.Equal(3, _loader.Entries().Count);

        File.Delete(gone.Exe);
        File.Delete(Json(noLayer, Vulkan.ReShadeJson));
        Assert.Equal(VulkanLoaderResult.Active, _loader.Prune());
        Assert.Equal([poe.Exe], Assert.Single(_loader.Entries()).AppKeys);

        File.Delete(poe.Exe);
        Assert.Equal(VulkanLoaderResult.NotNeeded, _loader.Prune());
        Assert.False(File.Exists(_loader.SettingsPath));
        Assert.Empty(_registry.Data);
    }

    [Fact]
    public void A_modified_layer_file_removes_the_entry()
    {
        var poe = Poe();
        Install(poe);
        Sync(poe);
        File.WriteAllText(Json(poe, Vulkan.ReShadeDll), "replaced by another tool");
        Assert.Equal(VulkanLoaderResult.NotNeeded, Sync(poe));
        Assert.Empty(_loader.Entries());
    }

    [Fact]
    public void A_foreign_settings_file_is_left_alone_and_ours_is_not_registered()
    {
        var foreignDir = Path.Combine(_f.Root, "vkconfig");
        Directory.CreateDirectory(foreignDir);
        var foreign = Path.Combine(foreignDir, "vk_loader_settings.json");
        File.WriteAllText(foreign, "{\"file_format_version\":\"1.0.0\",\"settings_array\":[]}");
        _registry.Data[foreign] = 0;

        var poe = Poe();
        Install(poe);
        Assert.Equal(VulkanLoaderResult.Foreign, Sync(poe));
        Assert.Equal(foreign, _loader.ForeignFile());
        Assert.False(_registry.Data.ContainsKey(_loader.SettingsPath));
        Assert.Equal(0, _registry.Data[foreign]);
        Assert.Equal("{\"file_format_version\":\"1.0.0\",\"settings_array\":[]}", File.ReadAllText(foreign));

        // Removing our last entry still leaves the foreign value alone.
        Remove(poe, ReShadeComponent.ComponentId);
        Assert.Equal(VulkanLoaderResult.NotNeeded, Sync(poe));
        Assert.Equal(0, _registry.Data[foreign]);
        Assert.Single(_registry.Data);
    }

    [Fact]
    public void Disabled_missing_or_misnamed_foreign_values_do_not_count()
    {
        var dir = Path.Combine(_f.Root, "other");
        Directory.CreateDirectory(dir);
        var disabled = Path.Combine(dir, "vk_loader_settings.json");
        File.WriteAllText(disabled, "{}");
        var misnamed = Path.Combine(dir, "settings.json");
        File.WriteAllText(misnamed, "{}");
        _registry.Data[disabled] = 1;
        _registry.Data[misnamed] = 0;
        _registry.Data[Path.Combine(_f.Root, "missing", "vk_loader_settings.json")] = 0;

        var poe = Poe();
        Install(poe);
        Assert.Null(_loader.ForeignFile());
        Assert.Equal(VulkanLoaderResult.Active, Sync(poe));
        Assert.Equal(0, _registry.Data[_loader.SettingsPath]);
        Assert.Equal(4, _registry.Data.Count);
    }

    [Fact]
    public void Sync_and_remove_are_idempotent()
    {
        var poe = Poe();
        Install(poe);
        Assert.Equal(VulkanLoaderResult.Active, Sync(poe));
        var bytes = File.ReadAllBytes(_loader.SettingsPath);
        var stamp = File.GetLastWriteTimeUtc(_loader.SettingsPath);
        Assert.Equal(VulkanLoaderResult.Active, Sync(poe));
        Assert.Equal(VulkanLoaderResult.Active, _loader.Prune());
        Assert.Equal(bytes, File.ReadAllBytes(_loader.SettingsPath));
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(_loader.SettingsPath));
        Assert.Equal(1, _registry.Registers);

        Assert.Equal(VulkanLoaderResult.NotNeeded, _loader.Remove(poe.Folder));
        Assert.Equal(VulkanLoaderResult.NotNeeded, _loader.Remove(poe.Folder));
        Assert.False(File.Exists(_loader.SettingsPath));
        Assert.Empty(_registry.Data);
    }

    [Fact]
    public void Our_value_registered_with_other_casing_is_recognised()
    {
        var poe = Poe();
        Install(poe);
        _registry.Data[_loader.SettingsPath.ToUpperInvariant()] = 0;
        Assert.Equal(VulkanLoaderResult.Active, Sync(poe));
        Assert.Equal(0, _registry.Registers);
    }

    [Fact]
    public void App_keys_are_the_configured_exe_plus_other_x64_game_exes_of_the_same_folder()
    {
        var poe = Poe();
        File.WriteAllBytes(Path.Combine(poe.Folder, "PathOfExile_x64Steam.exe"), FakePe.Build("PoE", "1.0.0"));
        File.WriteAllBytes(Path.Combine(poe.Folder, "CrashReporter.exe"), FakePe.Build("Crash", "1.0.0"));
        File.WriteAllBytes(Path.Combine(poe.Folder, "UnityCrashHandler64.exe"), FakePe.Build("Crash", "1.0.0"));
        File.WriteAllText(Path.Combine(poe.Folder, "notpe.exe"), "MZ-not-really");
        Directory.CreateDirectory(Path.Combine(poe.Folder, "Redist"));
        File.WriteAllBytes(Path.Combine(poe.Folder, "Redist", "Sub.exe"), FakePe.Build("Sub", "1.0.0"));

        File.WriteAllBytes(Path.Combine(poe.Folder, "ModdingTool.exe"), FakePe.Build("Tool", "1.0.0"));
        // Stand-in for "imports vulkan-1.dll" (FakePe has no import table); the tool and crash reporters "use" Vulkan too.
        static bool usesVulkan(string exe) => !Path.GetFileName(exe).Equals("ModdingTool.exe", StringComparison.OrdinalIgnoreCase);

        var keys = VulkanLoaderSettings.AppKeys(poe, usesVulkan);
        Assert.Equal([poe.Exe, Path.Combine(poe.Folder, "PathOfExile_x64Steam.exe")], keys);

        // Real import check: none of the fake siblings imports vulkan-1.dll, only the configured exe stays.
        Assert.Equal([poe.Exe], VulkanLoaderSettings.AppKeys(poe));

        // Manual games: their exe may sit in a shared folder, so only the configured exe.
        var manual = new Game { Id = "m1", Name = "Manual", Root = poe.Root, Exe = poe.Exe, Store = GameStore.Manual };
        Assert.Equal([poe.Exe], VulkanLoaderSettings.AppKeys(manual, usesVulkan));
    }

    [Fact]
    public void Nothing_is_written_for_a_game_without_the_Vulkan_layer()
    {
        var poe = Poe();
        Assert.Equal(VulkanLoaderResult.NotNeeded, Sync(poe));
        Assert.False(File.Exists(_loader.SettingsPath));
        Assert.Empty(_registry.Data);
        Assert.Equal(0, _registry.Registers);
    }

    [Fact]
    public void ComponentService_apply_adds_and_removes_the_entry_and_IsActiveFor_follows()
    {
        using var http = new HttpService(_f.Paths, Diagnostics.Log.Null);
        var settings = new AppSettings();
        var game = NewGame("g9", "Hdlss Vulkan Test", "HdlssVkTestGame9.exe");
        settings.Profile(game.Id).ApiOverride = GraphicsApi.Vulkan;
        var services = new Services(_f.Paths, settings, _f.Store, _f.States, _f.Engine, http, Diagnostics.Log.Null) { VulkanLoader = _loader };
        var svc = new ComponentService(services);
        var ctx = new GameContext(game, services, new GpuInfo("RTX 4090", "600.0", 40));

        var b = ctx.NewPlan(ComponentCatalog.Get(ReShadeComponent.ComponentId), "6.8.0");
        b.AddFile(Vulkan.ReShadeDll, _f.PayloadFile("rs", "reshade"));
        b.AddBytes(Vulkan.ReShadeJson, Vulkan.LayerManifest(Vulkan.ReShadeLayer, "ReShade64.dll", reshade: true));
        svc.Apply(ctx, b.Build(), null);
        Assert.Single(_loader.Entries());
        Assert.True(_loader.IsActiveFor(ctx));
        Assert.Null(svc.TakeNotice(game.Id));

        svc.Apply(ctx, svc.PlanRemoval(ctx, ReShadeComponent.ComponentId), null);
        Assert.Empty(_loader.Entries());
        Assert.False(_loader.IsActiveFor(ctx));
        Assert.False(File.Exists(_loader.SettingsPath));
    }

    [Fact]
    public void The_ReShade_plan_note_says_how_the_game_must_be_started()
    {
        using var http = new HttpService(_f.Paths, Diagnostics.Log.Null);
        var game = NewGame("g8", "Note Game", "HdlssVkTestGame8.exe");
        var plain = new Services(_f.Paths, new AppSettings(), _f.Store, _f.States, _f.Engine, http, Diagnostics.Log.Null);
        var withLoader = new Services(_f.Paths, new AppSettings(), _f.Store, _f.States, _f.Engine, http, Diagnostics.Log.Null) { VulkanLoader = _loader };
        var gpu = new GpuInfo("RTX 4090", "600.0", 40);

        Assert.Equal(Text.Tx.Get("rs.note.vulkanHdlss"), ReShadeComponent.VulkanNote(new GameContext(game, plain, gpu)));
        Assert.Equal(Text.Tx.Get("rs.note.vulkan"), ReShadeComponent.VulkanNote(new GameContext(game, withLoader, gpu)));

        var foreign = Path.Combine(_f.Root, "vkconfig", "vk_loader_settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(foreign)!);
        File.WriteAllText(foreign, "{}");
        _registry.Data[foreign] = 0;
        Assert.Equal(Text.Tx.Get("rs.note.vulkanForeign", foreign), ReShadeComponent.VulkanNote(new GameContext(game, withLoader, gpu)));

        // Steam games are relaunched by steam.exe: no «Avvia» advice.
        var steam = NewGame("1234567", "Steam Note Game", "HdlssVkTestGame7.exe");
        Assert.Equal(Text.Tx.Get("rs.note.vulkanForeignSteam", foreign), ReShadeComponent.VulkanNote(new GameContext(steam, withLoader, gpu)));
        Assert.Equal(Text.Tx.Get("rs.note.vulkanUnavailableSteam"), ReShadeComponent.VulkanNote(new GameContext(steam, plain, gpu)));
    }
}
