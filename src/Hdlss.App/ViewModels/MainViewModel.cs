using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Hdlss.App.Views;
using Hdlss.Core;
using Hdlss.Core.Components;
using Hdlss.Core.Diagnostics;
using Hdlss.Core.Games;
using Hdlss.Core.Settings;

namespace Hdlss.App.ViewModels;

public enum Page { Library, Game, Dlss }
public enum LibraryFilter { All, Active, Attention }

public sealed partial class MainViewModel : ObservableObject
{
    private CancellationTokenSource? _cts;
    private CancellationTokenSource? _summaryCts;

    public AppHost Host { get; }
    public ObservableCollection<GameItemViewModel> Games { get; } = [];
    public ICollectionView GamesView { get; }
    public ObservableCollection<string> LogLines { get; } = [];
    public DlssPageViewModel DlssPage { get; }

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsLibrary), nameof(IsGame), nameof(IsDlss), nameof(IsGamesSection))] private Page _page = Page.Library;
    [ObservableProperty] private string _search = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(FilterAll), nameof(FilterActive), nameof(FilterAttention))] private LibraryFilter _filter;
    [ObservableProperty] private GameDetailViewModel? _detail;
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(CancelCommand))] private bool _busy;
    [ObservableProperty] private bool _scanning;
    [ObservableProperty] private string _status = Loc.T("status.ready");
    [ObservableProperty] private double _progress;
    [ObservableProperty] private bool _progressIndeterminate;
    [ObservableProperty] private string _gpuText = "…";
    [ObservableProperty] private bool _logOpen;
    [ObservableProperty] private string _librarySummary = "";

    public MainViewModel(AppHost host)
    {
        Host = host;
        DlssPage = new DlssPageViewModel(this);
        GamesView = CollectionViewSource.GetDefaultView(Games);
        GamesView.Filter = o => o is GameItemViewModel g
            && (Search.Length == 0 || g.Game.MatchesSearch(Search))
            && Filter switch { LibraryFilter.Active => g.IsActive, LibraryFilter.Attention => g.NeedsAttention, _ => true };
        host.Log.Written += entry =>
        {
            if (entry.Level == LogLevel.Debug) return;
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                LogLines.Add(entry.ToString());
                while (LogLines.Count > 400) LogLines.RemoveAt(0);
            });
        };
    }

    public bool IsLibrary => Page == Page.Library;
    public bool IsGame => Page == Page.Game;
    public bool IsDlss => Page == Page.Dlss;
    public bool IsGamesSection => Page is Page.Library or Page.Game;

    /// <summary>"Modalità avanzata": shows paths, options, all components, 1.x details and history.</summary>
    public bool Advanced
    {
        get => Host.Settings.AdvancedMode;
        set
        {
            if (Host.Settings.AdvancedMode == value) return;
            Host.Settings.AdvancedMode = value;
            TrySaveSettings();
            OnPropertyChanged();
            Detail?.AdvancedChanged();
        }
    }

    public bool FilterAll { get => Filter == LibraryFilter.All; set { if (value) Filter = LibraryFilter.All; } }
    public bool FilterActive { get => Filter == LibraryFilter.Active; set { if (value) Filter = LibraryFilter.Active; } }
    public bool FilterAttention { get => Filter == LibraryFilter.Attention; set { if (value) Filter = LibraryFilter.Attention; } }

    public async Task InitializeAsync()
    {
        var maintenance = Host.StartupMaintenanceAsync();
        var gpu = await Task.Run(() => Host.Gpu.Value);
        GpuText = gpu.Series == 0 ? gpu.Name : $"{gpu.Name.Replace("NVIDIA GeForce ", "")} · driver {gpu.Driver}";
        await RefreshAsync();
        await Host.SyncVulkanLoaderAsync(Games.Select(g => g.Game).ToList());
        await maintenance;
    }

    partial void OnSearchChanged(string value) => GamesView.Refresh();
    partial void OnFilterChanged(LibraryFilter value) => GamesView.Refresh();

    [RelayCommand]
    private async Task OpenGameAsync(GameItemViewModel? item)
    {
        if (item == null) return;
        Host.Settings.LastGameId = item.Game.Id;
        var detail = new GameDetailViewModel(this, item);
        Detail = detail;
        Page = Page.Game;
        await detail.ReloadAsync();
    }

    [RelayCommand]
    private void ShowLibrary()
    {
        Page = Page.Library;
        UpdateLibrarySummary();
        GamesView.Refresh();
    }

    [RelayCommand]
    private async Task ShowDlssAsync()
    {
        Page = Page.Dlss;
        if (!DlssPage.Loaded) await DlssPage.RefreshAsync();
    }

    [RelayCommand]
    private void GoBack()
    {
        if (Page != Page.Library) ShowLibrary();
    }

    [RelayCommand]
    private void ToggleLog() => LogOpen = !LogOpen;

    [RelayCommand]
    private async Task RefreshAsync()
    {
        Scanning = true;
        Status = Loc.T("lib.scanning");
        try
        {
            _coverCts?.Cancel();
            var games = await Task.Run(() => Host.Library.Scan());
            Games.Clear();
            foreach (var g in games) Games.Add(new GameItemViewModel(g, Host.Services.Covers));
            Status = Loc.F(games.Count == 1 ? "lib.found.one" : "lib.found.many", games.Count);
            _ = BackgroundLibraryWorkAsync();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HdlssException)
        {
            Host.Log.Error("Scansione libreria", ex);
            Status = Loc.F("lib.scanFailed", ex.Message);
        }
        finally { Scanning = false; }
    }

    private CancellationTokenSource? _coverCts;

    private async Task BackgroundLibraryWorkAsync()
    {
        await ComputeSummariesAsync();
        await ResolveCoversAsync();
    }

    /// <summary>Downloads missing covers one game at a time; refreshes only the tile that got one.</summary>
    private async Task ResolveCoversAsync()
    {
        _coverCts?.Cancel();
        var cts = _coverCts = new CancellationTokenSource();
        try
        {
            foreach (var item in Games.ToList())
            {
                if (cts.IsCancellationRequested) return;
                if (item.CoverPath != null && Host.Services.Covers.CurrentHero(item.Game) != null && !Host.Services.Covers.NeedsSearch(item.Game)) continue;   // auto covers from before may still lack the wide hero
                var path = await Host.Services.Covers.ResolveAsync(item.Game, cts.Token);
                if (path == null || cts.IsCancellationRequested) continue;
                item.RefreshCover();
                if (Detail?.Item == item) Detail.RefreshHero();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HdlssException or HttpRequestException)
        {
            Host.Log.Warn("Copertine automatiche", ex);
        }
    }

    /// <summary>Resolves executables and card status in the background, one game at a time.</summary>
    private async Task ComputeSummariesAsync()
    {
        _summaryCts?.Cancel();
        var cts = _summaryCts = new CancellationTokenSource();
        foreach (var item in Games.ToList())
        {
            if (cts.IsCancellationRequested) return;
            try
            {
                var summary = await Task.Run(() =>
                {
                    Host.Library.Resolve(item.Game);
                    return GameSummary.Compute(item.Game, Host.Services);
                }, cts.Token);
                item.Summary = summary;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HdlssException)
            {
                Host.Log.Warn($"Stato di {item.Name}", ex);
            }
            catch (OperationCanceledException) { return; }
        }
        UpdateLibrarySummary();
        GamesView.Refresh();
    }

    public void UpdateLibrarySummary()
    {
        int active = Games.Count(g => g.IsActive), attention = Games.Count(g => g.NeedsAttention);
        LibrarySummary = Loc.F(Games.Count == 1 ? "lib.summary.one" : "lib.summary.many", Games.Count, active) + (attention > 0 ? Loc.F("lib.summary.attn", attention) : "");
    }

    [RelayCommand]
    private async Task AddGameAsync()
    {
        var exe = Dialogs.PickExe(null);
        if (exe == null) return;
        try
        {
            // An exe of a store game whose profile was deleted shows that game again instead of a duplicate.
            var id = GameProfiles.AddManual(Host.Settings, exe, Games.Select(g => g.Game.Root).ToList());
            TrySaveSettings();
            await RefreshAsync();
            if (Games.All(g => g.Game.Id != id) && !id.StartsWith("manual-", StringComparison.Ordinal))
            {
                // The store no longer lists it: add the exe by hand after all.
                id = GameProfiles.AddManual(Host.Settings, exe);
                TrySaveSettings();
                await RefreshAsync();
            }
            await OpenGameAsync(Games.FirstOrDefault(g => g.Game.Id == id));
        }
        catch (HdlssException ex) { Dialogs.Error(ex.Message); }
    }

    /// <summary>After «Rinomina»: tiles show the new name, move to their place in the list and are searchable by it.</summary>
    public void GameRenamed(Game game)
    {
        foreach (var item in Games.Where(g => g.Game.Id == game.Id).ToList())
        {
            item.Game.OriginalName = game.OriginalName;
            item.Game.Name = game.Name;
            item.RefreshName();
            var index = Games.Count(o => o != item && StringComparer.CurrentCultureIgnoreCase.Compare(o.Name, item.Name) < 0);
            Games.Move(Games.IndexOf(item), index);
        }
        GamesView.Refresh();
        _ = ResearchCoverAsync(game);
    }

    /// <summary>Automatic cover for the current name, in the background; on failure the current one simply stays.</summary>
    public async Task ResearchCoverAsync(Game game)
    {
        await Task.Run(() => Host.Services.Covers.ResearchAsync(game, CancellationToken.None));   // may also remove one
        foreach (var item in Games.Where(g => g.Game.Id == game.Id)) item.RefreshCover();
        if (Detail?.Item.Game.Id == game.Id) Detail.RefreshHero();
    }

    /// <summary>
    /// After «Elimina profilo» (settings already changed by Core): save, then back to the refreshed library.
    /// If saving fails the settings return to <paramref name="before"/> (what is on disk) and the error is shown.
    /// </summary>
    public async Task ProfileDeletedAsync(Game game, bool modsLeftInGame, AppSettings before)
    {
        var error = GameProfiles.Commit(Host.Settings, before, Host.SaveSettings);
        if (error == null) Host.Log.Info($"Profilo eliminato: {game.Name} ({game.Id}){(modsLeftInGame ? ", mod lasciate nel gioco" : "")}");
        ShowLibrary();
        Detail = null;
        await RefreshAsync();
        if (error == null) { Status = Loc.F("profile.deleted", game.Name); return; }
        Status = Loc.F("profile.saveFailed", game.Name, error.Message).Split('\n')[0];
        Dialogs.Error(Loc.F("profile.saveFailed", game.Name, error.Message));
    }

    [RelayCommand]
    private async Task OpenSettingsAsync()
    {
        var before = Loc.Instance.Language;
        if (!Dialogs.Settings(this)) return;
        await RefreshAsync();
        if (Loc.Instance.Language != before) await ReloadForLanguageAsync();
    }

    /// <summary>
    /// Core builds its texts (blockers, warnings, statuses, plan notes) when a page loads, so after a
    /// language change the open pages are rebuilt in the new language.
    /// </summary>
    private async Task ReloadForLanguageAsync()
    {
        Status = Loc.T("status.ready");
        if (Page == Page.Game && Detail != null) await Detail.ReloadAsync();
        await DlssPage.OnLanguageChangedAsync();
    }

    [RelayCommand]
    private void OpenGuide() => Dialogs.Guide();

    [RelayCommand(CanExecute = nameof(Busy))]
    private void Cancel() => _cts?.Cancel();

    public void TrySaveSettings()
    {
        try { Host.SaveSettings(); }
        catch (IOException ex) { Host.Log.Warn("Salvataggio impostazioni", ex); }
    }

    /// <summary>Runs a long operation with progress, cancellation and uniform error reporting.</summary>
    public async Task<bool> RunAsync(string title, Func<IProgress<OperationProgress>, CancellationToken, Task> work)
    {
        if (Busy) return false;
        Busy = true;
        _cts = new CancellationTokenSource();
        Status = title;
        Progress = 0;
        ProgressIndeterminate = true;
        var progress = new Progress<OperationProgress>(p =>
        {
            Status = p.Message;
            ProgressIndeterminate = p.Percent == null;
            if (p.Percent != null) Progress = p.Percent.Value;
        });
        try
        {
            await work(progress, _cts.Token);
            return true;
        }
        catch (OperationCanceledException)
        {
            Status = Loc.T("op.cancelled");
            return false;
        }
        catch (HdlssException ex)
        {
            Host.Log.Warn($"{title}: {ex.Message}");
            Status = ex.Message.Split('\n')[0];
            Dialogs.Error(ex.Message, ex is BlockedException ? Loc.T("dlg.blocked") : Loc.T("dlg.error"));
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HttpRequestException)
        {
            Host.Log.Error(title, ex);
            Status = ex.Message;
            Dialogs.Error($"{ex.Message}\n\n{Loc.T("dlg.details")}");
            return false;
        }
        finally
        {
            Busy = false;
            ProgressIndeterminate = false;
            _cts.Dispose();
            _cts = null;
        }
    }
}
