using System.Windows;
using System.Windows.Controls;
using Hdlss.Core;
using Hdlss.Core.Games;
using Hdlss.Core.IO;

namespace Hdlss.App.Views;

public partial class ExeDialog : Window
{
    /// <summary>One entry of the executable picker.</summary>
    public sealed record ExeChoice(string Rel, string Label);

    private readonly AppHost _host;
    private readonly Game _game;
    private readonly List<ExeChoice> _choices = [];
    private readonly string? _recommended;

    public ExeDialog(AppHost host, Game game)
    {
        InitializeComponent();
        _host = host;
        _game = game;
        Func<string, bool> accept64 = f => PeFile.IsPe64(f) || XboxLibrary.IsDeclaredX64(game, f);
        var found = ExecutableDetector.Candidates(game.Root, accept: f => PeFile.IsProgram(f) || accept64(f));
        var (pick, _) = ExecutableDetector.PickGame(game.Root, accept64);
        // A manual game is what the user added: no "recommended" guess over it.
        _recommended = game.Store != GameStore.Manual && pick.Length > 0 ? PathGuard.RelativeTo(game.Root, pick) : null;

        foreach (var f in found) Add(PathGuard.RelativeTo(game.Root, f));
        var exe = game.HasExe ? game.Exe : game.AddedExe;
        var current = exe != null ? PathGuard.RelativeTo(game.Root, exe) : null;
        if (current != null) Add(current);
        // Recommended first, then the rest by size (the game is almost always the biggest).
        var sizes = _choices.ToDictionary(c => c, c => Size(c.Rel));
        var ordered = _choices.OrderByDescending(c => string.Equals(c.Rel, _recommended, StringComparison.OrdinalIgnoreCase))
                              .ThenByDescending(c => sizes[c]).ToList();
        _choices.Clear();
        _choices.AddRange(ordered);
        Targets.ItemsSource = _choices;
        Targets.SelectedItem = _choices.FirstOrDefault(c => c.Rel.Equals(current ?? _recommended, StringComparison.OrdinalIgnoreCase));

        var saved = host.Settings.Profile(game.Id).ModFolder;
        ModAuto.IsChecked = string.IsNullOrEmpty(saved);
        ModFolder.Text = saved ?? "";
        UpdateModHint();

        var detected = game.HasExe ? ExecutableDetector.DetectApi(game.Exe, out _, game.ModFolder) : GraphicsApi.Unknown;
        ApiAuto.Content = $"{Loc.T("exe.auto")} ({(detected == GraphicsApi.Unknown ? Loc.T("exe.notRecognized") : detected.Label())})";
        var chosen = host.Settings.Profile(game.Id).ApiOverride;
        (chosen switch { GraphicsApi.DX9 => ApiDx9, GraphicsApi.DX10 => ApiDx10, GraphicsApi.OpenGL => ApiOpenGl, GraphicsApi.DX11 => ApiDx11, GraphicsApi.DX12 => ApiDx12, GraphicsApi.Vulkan => ApiVulkan, _ => ApiAuto }).IsChecked = true;
        ConfigFolder.Text = host.Settings.Profile(game.Id).ConfigFolder ?? host.Library.UnrealConfigFolder(game) ?? "";
    }

    private long Size(string rel)
    {
        try { return new FileInfo(PathGuard.Resolve(_game.Root, rel)).Length; } catch (Exception ex) when (ex is IOException or UnsafePathException) { return 0; }
    }

    private ExeChoice Add(string rel)
    {
        var existing = _choices.FirstOrDefault(c => c.Rel.Equals(rel, StringComparison.OrdinalIgnoreCase));
        if (existing != null) return existing;
        var full = PathGuard.Resolve(_game.Root, rel);
        var notes = new List<string>();
        var info = ExecutableDetector.Describe(full);
        if (info.Length > 0) notes.Add(info);
        if (PeFile.IsPe32(full)) notes.Add("32 bit");
        if (rel.Equals(_recommended, StringComparison.OrdinalIgnoreCase)) notes.Add(Loc.T("exe.recommended"));
        else if (ExecutableDetector.IsServiceExecutable(full)) notes.Add(Loc.T("exe.tool"));
        var choice = new ExeChoice(rel, notes.Count == 0 ? rel : $"{rel}   —   {string.Join(" · ", notes)}");
        _choices.Add(choice);
        return choice;
    }

    private string? AutoModFolder() =>
        Targets.SelectedItem is ExeChoice c ? ExecutableDetector.ModFolderFor(_game.Root, PathGuard.Resolve(_game.Root, c.Rel)) : null;

    private void UpdateModHint()
    {
        if (ModHint == null) return;
        ModFolder.IsEnabled = ModBrowse.IsEnabled = ModAuto.IsChecked != true;
        string folder;
        if (ModAuto.IsChecked == true)
        {
            var auto = AutoModFolder();
            folder = auto != null ? PathGuard.RelativeTo(_game.Root, auto)
                : Targets.SelectedItem is ExeChoice c ? (Path.GetDirectoryName(c.Rel) is { Length: > 0 } d ? d : ".") : "?";
            ModHint.Text = auto != null
                ? Loc.F("exe.hint.redirect", folder)
                : Loc.F("exe.hint.same", folder);
        }
        else ModHint.Text = Loc.T("exe.hint.manual");
    }

    private void Targets_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateModHint();
    private void ModAuto_Changed(object sender, RoutedEventArgs e) => UpdateModHint();

    private void BrowseMod_Click(object sender, RoutedEventArgs e)
    {
        var folder = Dialogs.PickFolder(ModFolder.Text.Length > 0 && ModFolder.Text != "." ? Path.Combine(_game.Root, ModFolder.Text) : _game.Root);
        if (folder == null) return;
        if (string.Equals(Path.GetFullPath(folder).TrimEnd('\\'), Path.GetFullPath(_game.Root).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
        {
            ModFolder.Text = ".";
            return;
        }
        try { ModFolder.Text = PathGuard.RelativeTo(_game.Root, folder); }
        catch (HdlssException) { ErrorText.Text = Loc.T("exe.err.modInside"); }
    }

    private void BrowseConfig_Click(object sender, RoutedEventArgs e)
    {
        var folder = Dialogs.PickFolder(ConfigFolder.Text.Length > 0 ? ConfigFolder.Text
            : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
        if (folder != null) ConfigFolder.Text = folder;
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        var file = Dialogs.PickExe(_game.Root);
        if (file == null) return;
        try
        {
            var rel = PathGuard.RelativeTo(_game.Root, file);
            if (!PeFile.IsProgram(file) && !XboxLibrary.IsDeclaredX64(_game, file)) throw new HdlssException(Loc.T("exe.err.notX64"));
            var choice = Add(rel);
            Targets.Items.Refresh();
            Targets.SelectedItem = choice;
        }
        catch (Exception ex) when (ex is HdlssException or UnsafePathException) { ErrorText.Text = ex.Message; }
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var profile = _host.Settings.Profile(_game.Id);
            if (Targets.SelectedItem is not ExeChoice choice) throw new HdlssException(Loc.T("exe.err.choose"));
            var full = PathGuard.Resolve(_game.Root, choice.Rel);
            if (!File.Exists(full) || (!PeFile.IsProgram(full) && !XboxLibrary.IsDeclaredX64(_game, full))) throw new HdlssException(Loc.T("exe.err.invalid"));
            GameProfiles.ChooseExecutable(_host.Settings, _game.Id, choice.Rel);
            if (ModAuto.IsChecked == true) profile.ModFolder = null;
            else
            {
                var rel = ModFolder.Text.Trim().TrimEnd('\\', '/');
                if (rel.Length == 0) throw new HdlssException(Loc.T("exe.err.modEmpty"));
                if (rel == ".") profile.ModFolder = "."; // the game's root folder
                else
                {
                    if (!Directory.Exists(PathGuard.Resolve(_game.Root, rel))) throw new HdlssException(Loc.T("exe.err.modMissing"));
                    profile.ModFolder = rel;
                }
            }
            profile.ApiOverride = ApiDx9.IsChecked == true ? GraphicsApi.DX9 : ApiDx10.IsChecked == true ? GraphicsApi.DX10
                : ApiOpenGl.IsChecked == true ? GraphicsApi.OpenGL : ApiDx11.IsChecked == true ? GraphicsApi.DX11 : ApiDx12.IsChecked == true ? GraphicsApi.DX12
                : ApiVulkan.IsChecked == true ? GraphicsApi.Vulkan : null;
            var config = ConfigFolder.Text.Trim();
            var auto = _host.Library.UnrealConfigFolder(_game);
            if (config.Length == 0 || string.Equals(config, auto, StringComparison.OrdinalIgnoreCase)) profile.ConfigFolder = null;
            else
            {
                if (!File.Exists(Path.Combine(config, "GameUserSettings.ini"))) throw new HdlssException(Loc.T("exe.err.noIni"));
                Hdlss.Core.Transactions.Locations.ValidateRoot(config, _game.Root);
                profile.ConfigFolder = Path.GetFullPath(config);
            }
            _host.SaveSettings();
            _host.Log.Info($"{_game.Name}: eseguibile {profile.Target ?? _game.Exe} · mod {profile.ModFolder ?? "automatica"} · API {profile.ApiOverride?.ToString() ?? "automatica"}");
            DialogResult = true;
        }
        catch (Exception ex) when (ex is HdlssException or IOException or UnsafePathException)
        {
            ErrorText.Text = ex.Message;
        }
    }
}
