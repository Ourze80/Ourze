using Hdlss.Core.Text;
using System.Diagnostics;
using System.Text.Json;
using Hdlss.Core.Games;
using Hdlss.Core.IO;

namespace Hdlss.Core.Components;

/// <summary>
/// Per-game Vulkan layers. Layers are never registered machine-wide: they are enabled only for the
/// game's executables through the per-user loader settings file (<see cref="VulkanLoaderSettings"/>),
/// or, as a fallback, by starting the game with VK_LAYER_PATH/VK_INSTANCE_LAYERS set for that child process.
/// </summary>
public static class Vulkan
{
    public const string Dir = "hdlss-vulkan";
    public const string ReShadeDll = Dir + "/ReShade64.dll";
    public const string ReShadeJson = Dir + "/ReShade64.json";
    public const string ReShadeDll32 = Dir + "/ReShade32.dll";
    public const string ReShadeJson32 = Dir + "/ReShade32.json";
    public const string FeedDll = Dir + "/VkLayer_feed_vk.dll";
    public const string FeedJson = Dir + "/VkLayer_feed_vk.json";
    public const string ReShadeLayer = "VK_LAYER_reshade";
    public const string FeedLayer = "VK_LAYER_feed_vk";

    public static string ReShadeDllFor(bool is32) => is32 ? ReShadeDll32 : ReShadeDll;
    public static string ReShadeJsonFor(bool is32) => is32 ? ReShadeJson32 : ReShadeJson;

    public static bool IsReShadeDll(string? path) =>
        string.Equals(path, ReShadeDll, StringComparison.OrdinalIgnoreCase) || string.Equals(path, ReShadeDll32, StringComparison.OrdinalIgnoreCase);

    /// <summary>The manifest of the managed ReShade layer (64 or 32-bit), or null when it is not installed.</summary>
    public static string? InstalledReShadeJson(Transactions.GameState state)
    {
        if (state.Get(ReShadeComponent.ComponentId) is not { } record) return null;
        foreach (var is32 in new[] { false, true })
            if (record.FindFile(ReShadeDllFor(is32)) != null && record.FindFile(ReShadeJsonFor(is32)) != null) return ReShadeJsonFor(is32);
        return null;
    }

    public static byte[] LayerManifest(string name, string library, bool reshade)
    {
        var layer = new Dictionary<string, object>
        {
            ["name"] = name, ["type"] = "GLOBAL", ["library_path"] = ".\\" + library,
            ["api_version"] = "1.3.268", ["implementation_version"] = "1",
            ["description"] = reshade ? "ReShade - HDLSS per-game Vulkan" : "DLSS5 Feeder - HDLSS per-game Vulkan",
        };
        if (reshade)
            layer["device_extensions"] = new[] { new Dictionary<string, object> { ["name"] = "VK_EXT_tooling_info", ["spec_version"] = "1", ["entrypoints"] = new[] { "vkGetPhysicalDeviceToolPropertiesEXT" } } };
        else
            layer["functions"] = new Dictionary<string, string> { ["vkNegotiateLoaderLayerInterfaceVersion"] = "vkNegotiateLoaderLayerInterfaceVersion" };
        return JsonSerializer.SerializeToUtf8Bytes(new { file_format_version = "1.2.0", layer }, new JsonSerializerOptions { WriteIndented = true });
    }

    public static bool UsesLayers(GameContext ctx) => UsesLayers(ctx.State);

    public static bool UsesLayers(Transactions.GameState state) => state.Get(ReShadeComponent.ComponentId)?.Files.Any(f => IsReShadeDll(f.Path)) == true;

    public static bool HasFeedLayer(Transactions.GameState state) => state.Components.Values.Any(c => c.FindFile(FeedJson) != null);

    /// <summary>The first managed file under <see cref="Dir"/> that differs from what HDLSS5 installed, or null. Hashes files.</summary>
    public static string? ModifiedLayerFile(Transactions.GameState state, string folder)
    {
        foreach (var record in state.Components.Values)
            foreach (var f in record.Files.Where(f => f.Path.StartsWith(Dir + "/", StringComparison.OrdinalIgnoreCase)))
                if (!FileHash.Equal(FileHash.OfFileOrNull(PathGuard.Resolve(folder, f.Path)), f.After))
                    return f.Path;
        return null;
    }

    public static ProcessStartInfo StartInfo(GameContext ctx)
    {
        if (!UsesLayers(ctx)) throw new BlockedException(Tx.Get("vk.installFirst"));
        if (ModifiedLayerFile(ctx.State, ctx.Folder) is { } modified) throw new HdlssException(Tx.Get("vk.layerModified", modified));
        var layers = ReShadeLayer;
        if (HasFeedLayer(ctx.State)) layers += ";" + FeedLayer;
        var psi = new ProcessStartInfo(ctx.Game.Exe) { WorkingDirectory = ctx.Game.ExeFolder, UseShellExecute = false };
        Prepend(psi, "VK_LAYER_PATH", Path.Combine(ctx.Folder, Dir));
        Prepend(psi, "VK_INSTANCE_LAYERS", layers);
        return psi;
    }

    private static void Prepend(ProcessStartInfo psi, string name, string value)
    {
        var prior = psi.Environment.TryGetValue(name, out var v) ? v : null;
        psi.Environment[name] = string.IsNullOrEmpty(prior) ? value : value + ";" + prior;
    }
}

public static class GameLauncher
{
    /// <summary>
    /// Steam games: a directly started exe is closed and started again by steam.exe, without HDLSS5's
    /// environment variables, so the «Avvia» fallback cannot load Vulkan layers for them.
    /// </summary>
    public static bool RelaunchedByStore(Game game) =>
        game.Store == GameStore.Steam && System.Text.RegularExpressions.Regex.IsMatch(game.Id, "^[0-9]+$");

    public static void Launch(GameContext ctx)
    {
        if (ctx.Api == GraphicsApi.Vulkan && Vulkan.UsesLayers(ctx))
        {
            // With the loader settings entry active the layer loads however the game starts: use the normal
            // store launch (Steam relaunches a directly started exe anyway, without our environment variables).
            if (ctx.Services.VulkanLoader is { } loader && loader.Sync(ctx) == VulkanLoaderResult.Active && loader.IsActiveFor(ctx))
            {
                Launch(ctx.Game, ctx.Services.Settings);
                return;
            }
            Process.Start(Vulkan.StartInfo(ctx));
            return;
        }
        Launch(ctx.Game, ctx.Services.Settings);
    }

    /// <summary>Launch through the game's own store (Steam/Xbox) or the executable.</summary>
    public static void Launch(Game game, Settings.AppSettings settings)
    {
        if (game.Store == GameStore.Xbox)
        {
            Process.Start(new ProcessStartInfo("explorer.exe", XboxLibrary.LaunchArgument(game)) { UseShellExecute = true });
            return;
        }
        if (RelaunchedByStore(game))
        {
            var steam = Path.Combine(GameLibrary.SteamRoot(), "steam.exe");
            if (!File.Exists(steam)) throw new HdlssException(Tx.Get("vk.noSteam"));
            var args = "-applaunch " + game.Id;
            var api = settings.Profile(game.Id).ApiOverride;
            if (api != null && game.Engine is EngineKind.Unreal5 or EngineKind.Unreal4 or EngineKind.UnrealUnverified)
                args += api switch { GraphicsApi.DX11 => " -dx11", GraphicsApi.DX12 => " -dx12", GraphicsApi.Vulkan => " -vulkan", _ => "" };
            Process.Start(new ProcessStartInfo(steam, args) { UseShellExecute = true });
            return;
        }
        if (EpicLibrary.LaunchUri(game) is { } epic)
        {
            // Epic titles often refuse to start without the launcher's ownership token; fall back to the exe without it.
            try { Process.Start(new ProcessStartInfo(epic) { UseShellExecute = true }); return; }
            catch (System.ComponentModel.Win32Exception) { }
        }
        if (!game.HasExe) throw new HdlssException(Tx.Get("vk.noExe"));
        Process.Start(new ProcessStartInfo(game.Exe) { WorkingDirectory = game.ExeFolder, UseShellExecute = true });
    }

    /// <summary>Throws if a process with the game's executable name is running.</summary>
    public static void EnsureClosed(Game game)
    {
        var name = Path.GetFileNameWithoutExtension(game.Exe);
        if (string.IsNullOrEmpty(name)) return;
        foreach (var p in Process.GetProcessesByName(name))
        {
            using (p)
            {
                if (p.Id != Environment.ProcessId) throw new BlockedException(Tx.Get("vk.close", game.Name));
            }
        }
    }
}
