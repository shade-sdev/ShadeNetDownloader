using System.Collections.Concurrent;
using System.Collections.Specialized;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Data;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ShadeNet.Core;
using ShadeNet.Core.Models;
using ShadeNet.Core.Net;
using ShadeNetDownloader.Models;
using ShadeNetDownloader.Services;
using ShadeNetDownloader.Services.Browser;

namespace ShadeNetDownloader.ViewModels;

/// <summary>
/// The list page. Engine events arrive on thread-pool threads at up to 4 Hz per job; they are coalesced here and
/// applied to the cards in one batch on the UI thread every 100 ms, so hundreds of downloads never flood the dispatcher.
/// </summary>
public sealed partial class DownloadsViewModel : ObservableObject
{
    static readonly TimeSpan UndoWindow = TimeSpan.FromSeconds(6);

    readonly DownloadManager _manager;
    readonly ToastService _toasts;
    readonly IBrowserBridge? _bridge;
    readonly SettingsService? _settings;
    readonly ListSortSettings _sort;
    long _sequence;
    readonly Dispatcher _ui;
    readonly DispatcherTimer _tick;
    readonly ConcurrentDictionary<Guid, JobSnapshot> _pending = new();
    readonly Dictionary<Guid, DownloadItemViewModel> _byId = new();
    readonly HashSet<Guid> _hidden = new();
    List<DownloadItemViewModel> _selection = new();
    NavItem _filter = new(NavKind.All, "All downloads", Wpf.Ui.Controls.SymbolRegular.ArrowDownload24);
    string _search = "";

    readonly IDialogService? _dialogs;

    /// <param name="dialogs">For an archive's password (none in some tests: Extract then says it needs one).</param>
    public DownloadsViewModel(DownloadManager manager, ToastService toasts, IBrowserBridge? bridge = null, SettingsService? settings = null,
        IDialogService? dialogs = null)
    {
        _manager = manager;
        _toasts = toasts;
        _dialogs = dialogs;
        _bridge = bridge;
        _settings = settings;
        _sort = settings?.Current.Sort ?? new ListSortSettings();
        _ui = Dispatcher.CurrentDispatcher;

        Items = new ObservableCollection<DownloadItemViewModel>();
        View = new ListCollectionView(Items) { Filter = Matches };
        View.IsLiveFiltering = true;
        View.LiveFilteringProperties.Add(nameof(DownloadItemViewModel.State));
        View.LiveFilteringProperties.Add(nameof(DownloadItemViewModel.IsPendingRemoval));
        View.IsLiveSorting = true;
        View.LiveSortingProperties.Add(nameof(DownloadItemViewModel.Priority));
        View.LiveSortingProperties.Add(nameof(DownloadItemViewModel.FileName));
        View.LiveSortingProperties.Add(nameof(DownloadItemViewModel.TotalBytes));
        ApplySort();
        ((INotifyCollectionChanged)View).CollectionChanged += (_, _) => UpdateTexts();

        foreach (var job in _manager.Jobs.OrderBy(j => j.CreatedAt)) AddItem(job);

        _manager.JobAdded += job => _ui.BeginInvoke(() => AddItem(job));
        _manager.JobRemoved += id => _ui.BeginInvoke(() => DropItem(id));
        _manager.JobUpdated += s => _pending[s.Id] = s;
        _manager.JobCompleted += OnCompleted;
        _manager.ArchiveExtracted += (job, set, result) => _ui.BeginInvoke(() => OnExtracted(job, set, result));

        _tick = new DispatcherTimer(DispatcherPriority.Background, _ui) { Interval = TimeSpan.FromMilliseconds(100) };
        _tick.Tick += (_, _) => ApplyPending();
        _tick.Start();

        UpdateTexts();
        _ready = true;
    }

    bool _ready;   // the cards there at start-up are not "new"

    /// <summary>The list shows other downloads, or in another order (the view slides the list in again).</summary>
    public event Action? ListReshuffled;

    /// <summary>Sets a card's flag for a moment (what the card animates on), then clears it. Nothing when motion is off.</summary>
    void Flash(DownloadItemViewModel item, Action<DownloadItemViewModel, bool> set, TimeSpan forHowLong)
    {
        if (!ShadeNetDownloader.Util.Animate.Enabled) return;
        set(item, true);
        var timer = new DispatcherTimer(DispatcherPriority.Background, _ui) { Interval = forHowLong };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            set(item, false);
        };
        timer.Start();
    }

    /// <summary>Raised when cards are hidden for removal or brought back by Undo (the shell recounts its badges).</summary>
    public event Action? PendingRemovalChanged;

    /// <summary>True while a download waits out its undo window: it is gone from the UI, not yet from the engine.</summary>
    public bool IsPendingRemoval(Guid id) => _hidden.Contains(id);

    public ObservableCollection<DownloadItemViewModel> Items { get; }
    public ListCollectionView View { get; }

    [ObservableProperty] string _title = "All downloads";
    [ObservableProperty] string _subtitle = "";
    [ObservableProperty] bool _isEmpty = true;
    [ObservableProperty] string _emptyTitle = "Nothing here yet";
    [ObservableProperty] string _emptyHint = "";
    [ObservableProperty] bool _showClearCompleted;

    /// <summary>Text typed in the title-bar search box.</summary>
    public string SearchText
    {
        get => _search;
        set
        {
            value ??= "";
            if (_search == value) return;
            _search = value;
            OnPropertyChanged();
            View.Refresh();
        }
    }

    // ------------------------------------------------------------------------------------------------------------
    // Filtering
    // ------------------------------------------------------------------------------------------------------------

    public void SetFilter(NavItem item)
    {
        _filter = item;

        ApplySort();
        OnPropertyChanged(nameof(IsQueueView));
        View.Refresh();
        UpdateTexts();
        ListReshuffled?.Invoke();
    }

    // ------------------------------------------------------------------------------------------------------------
    // Sorting
    // ------------------------------------------------------------------------------------------------------------

    /// <summary>The queue is shown in the order it will run; every other list in the order the user chose.</summary>
    void ApplySort()
    {
        using (View.DeferRefresh())
        {
            if (_filter.Kind == NavKind.Queued)
            {
                View.CustomSort = null;
                View.SortDescriptions.Clear();
                View.SortDescriptions.Add(new SortDescription(nameof(DownloadItemViewModel.Priority), ListSortDirection.Descending));
                View.SortDescriptions.Add(new SortDescription(nameof(DownloadItemViewModel.CreatedAt), ListSortDirection.Ascending));
            }
            else
            {
                View.CustomSort = new DownloadSortComparer(_sort.By, _sort.Descending);   // (replaces any sort descriptions)
            }
        }
    }

    public DownloadSortKey SortBy => _sort.By;
    public bool SortDescending => _sort.Descending;
    public bool SortAscending => !_sort.Descending;
    public bool IsSortByDate => SortBy == DownloadSortKey.Date;
    public bool IsSortByName => SortBy == DownloadSortKey.Name;
    public bool IsSortByType => SortBy == DownloadSortKey.FileType;
    public bool IsSortBySize => SortBy == DownloadSortKey.Size;

    public string SortLabel => SortBy switch
    {
        DownloadSortKey.Name => "Name",
        DownloadSortKey.FileType => "File type",
        DownloadSortKey.Size => "Size",
        _ => "Date added",
    };

    /// <summary>What "ascending" means for the order chosen.</summary>
    public string AscendingLabel => SortBy switch
    {
        DownloadSortKey.Size => "Smallest first",
        DownloadSortKey.Date => "Oldest first",
        _ => "A to Z",
    };

    public string DescendingLabel => SortBy switch
    {
        DownloadSortKey.Size => "Largest first",
        DownloadSortKey.Date => "Newest first",
        _ => "Z to A",
    };

    /// <summary>Sorts by another key, in the direction most useful for it (names A to Z, the largest and the newest first).</summary>
    [RelayCommand]
    void SortByKey(DownloadSortKey key)
    {
        if (key == _sort.By) return;
        _sort.By = key;
        _sort.Descending = key is DownloadSortKey.Size or DownloadSortKey.Date;
        SortChanged();
    }

    [RelayCommand]
    void SetAscending() => SetDirection(false);

    [RelayCommand]
    void SetDescending() => SetDirection(true);

    void SetDirection(bool descending)
    {
        if (descending == _sort.Descending) return;
        _sort.Descending = descending;
        SortChanged();
    }

    void SortChanged()
    {
        ApplySort();
        ListReshuffled?.Invoke();
        foreach (var name in new[] { nameof(SortBy), nameof(SortDescending), nameof(SortAscending), nameof(IsSortByDate), nameof(IsSortByName), nameof(IsSortByType),
                     nameof(IsSortBySize), nameof(SortLabel), nameof(AscendingLabel), nameof(DescendingLabel) })
            OnPropertyChanged(name);
        _settings?.Save();
    }

    /// <summary>The Queued list is showing (it gets the start/stop button and the order controls).</summary>
    public bool IsQueueView => _filter.Kind == NavKind.Queued;

    /// <summary>Moves queued downloads within the queue. For several selected cards "top" and "bottom" keep their relative order.</summary>
    public void MoveInQueue(DownloadItemViewModel clicked, QueueMove move)
    {
        var targets = Targets(clicked).Where(i => i.CanMoveInQueue).OrderBy(i => i.Priority).ToList();   // lowest first
        if (targets.Count == 0) return;

        if (move is QueueMove.Top)
            foreach (var i in targets) _manager.MoveInQueue(i.Id, QueueMove.Top);          // last moved ends first: highest priority stays on top
        else if (move is QueueMove.Bottom)
            foreach (var i in targets.AsEnumerable().Reverse()) _manager.MoveInQueue(i.Id, QueueMove.Bottom);
        else
            _manager.MoveInQueue(clicked.Id, move);
    }

    /// <summary>"Add to queue" for paused or failed downloads.</summary>
    public void EnqueueSelectionOf(DownloadItemViewModel clicked)
    {
        foreach (var i in Targets(clicked).Where(i => i.CanQueue)) _manager.Enqueue(i.Id);
    }

    bool Matches(object o)
    {
        var item = (DownloadItemViewModel)o;
        if (item.IsPendingRemoval) return false;

        var ok = _filter.Kind switch
        {
            NavKind.Downloading => item.State is DownloadState.Probing or DownloadState.Downloading or DownloadState.Stopping,
            NavKind.Queued => item.State == DownloadState.Queued,
            NavKind.Paused => item.State == DownloadState.Paused,
            NavKind.Completed => item.State == DownloadState.Completed,
            NavKind.Failed => item.State == DownloadState.Failed,
            NavKind.Category => item.Category == _filter.Category,
            _ => true,
        };
        if (!ok) return false;

        if (_search.Length == 0) return true;
        foreach (var term in _search.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!item.FileName.Contains(term, StringComparison.OrdinalIgnoreCase)
                && !item.Host.Contains(term, StringComparison.OrdinalIgnoreCase)
                && !item.Url.Contains(term, StringComparison.OrdinalIgnoreCase))
                return false;
        }

        return true;
    }

    void UpdateTexts()
    {
        var count = View.Count;
        Title = _filter.Title;
        IsEmpty = count == 0;
        ShowClearCompleted = _filter.Kind == NavKind.Completed && count > 0;
        Subtitle = count switch
        {
            0 => "",
            1 => "1 download",
            _ => $"{count} downloads",
        };

        var anyVisibleAtAll = Items.Any(i => !i.IsPendingRemoval);
        if (_search.Length > 0 && anyVisibleAtAll)
        {
            (EmptyTitle, EmptyHint) = ($"No results for “{_search}”", "Try another name, or part of the web address.");
            return;
        }

        (EmptyTitle, EmptyHint) = _filter.Kind switch
        {
            NavKind.All => ("Nothing downloading, yet", "Paste a link, drop one anywhere on this window,\nor use the browser extension."),
            NavKind.Downloading => ("Nothing is downloading right now", "Active downloads show up here with live speed and progress."),
            NavKind.Queued => ("The queue is empty", "Downloads waiting for a free slot are listed here."),
            NavKind.Paused => ("No paused downloads", "Pause a download and it will wait here until you resume it."),
            NavKind.Completed => ("No finished downloads", "Completed files are listed here so you can open them again."),
            NavKind.Failed => ("No failed downloads", "If something goes wrong you will see why and how to fix it."),
            NavKind.Category => ($"Nothing in {_filter.Title}", "Files are sorted into categories automatically."),
            _ => ("Nothing here yet", ""),
        };
    }

    // ------------------------------------------------------------------------------------------------------------
    // Engine → UI
    // ------------------------------------------------------------------------------------------------------------

    void AddItem(DownloadJob job)
    {
        if (_byId.ContainsKey(job.Id)) return;
        var item = new DownloadItemViewModel(job, _manager.Snapshot(job), this);
        _byId[job.Id] = item;
        item.Sequence = ++_sequence;   // (the order cards were added in breaks ties when sorting)
        Items.Insert(0, item); // newest on top
        if (_ready) Flash(item, (i, on) => i.IsNew = on, TimeSpan.FromMilliseconds(1200));
    }

    void DropItem(Guid id)
    {
        _pending.TryRemove(id, out _);
        _hidden.Remove(id);
        if (_byId.Remove(id, out var item))
        {
            if (Details != null && ReferenceEquals(Details.Item, item)) CloseDetails();
            Items.Remove(item);
        }
    }

    // ---- details drawer ----

    /// <summary>The drawer's content; <c>null</c> while it is closed.</summary>
    [ObservableProperty] DownloadDetailsViewModel? _details;

    public bool IsDetailsOpen => Details != null;

    partial void OnDetailsChanged(DownloadDetailsViewModel? value) => OnPropertyChanged(nameof(IsDetailsOpen));

    /// <summary>Shows the drawer for this download (keeping the tab the user was on).</summary>
    public void OpenDetails(DownloadItemViewModel item)
    {
        var previous = Details;
        var tab = previous?.Tab ?? DetailsTab.Overview;
        if (previous != null) previous.Item.IsDetailsTarget = false;
        previous?.Dispose();

        item.IsDetailsTarget = true;
        Details = new DownloadDetailsViewModel(item, _manager, _toasts) { Tab = tab };
    }

    [RelayCommand]
    public void CloseDetails()
    {
        var previous = Details;
        Details = null;
        if (previous != null) previous.Item.IsDetailsTarget = false;
        previous?.Dispose();
    }

    /// <summary>Alt+Enter: open the drawer for the selected download, or close it if it is open.</summary>
    public void ToggleDetails()
    {
        if (Details != null) CloseDetails();
        else if (_selection.Count > 0) OpenDetails(_selection[0]);
    }

    void ApplyPending()
    {
        if (_pending.IsEmpty) return;

        foreach (var (id, snapshot) in _pending.ToArray())
        {
            if (!_byId.TryGetValue(id, out var item)) continue; // card not created yet: keep for the next tick
            _pending.TryRemove(new KeyValuePair<Guid, JobSnapshot>(id, snapshot));
            item.Update(snapshot);
        }
    }

    // ---- archives ----

    readonly HashSet<Guid> _extractingByHand = new();

    /// <summary>Opens a folder in File Explorer; tests replace it.</summary>
    internal Action<string> OpenFolder { get; set; } = OpenPath;

    /// <summary>
    /// An archive was unpacked (or could not be): the user is told, the archive goes to the Recycle Bin and its folder opens when
    /// Settings say so.
    /// </summary>
    internal void OnExtracted(DownloadJob job, ShadeNet.Core.Archives.ArchiveSet set, ShadeNet.Core.Archives.ExtractResult result)
    {
        var name = set.Parts.Count > 1 ? $"{set.Stem} ({set.Parts.Count} parts)" : Path.GetFileName(set.First);
        switch (result.Status)
        {
            case ShadeNet.Core.Archives.ExtractStatus.Extracted:
                var recycled = _manager.Settings.DeleteArchivesAfterExtracting && RecycleBin.Send(set.Parts);
                var folder = result.Folder!;
                if (_manager.Settings.OpenFolderAfterExtracting && Directory.Exists(folder))
                {
                    OpenFolder(folder);
                    _toasts.Show($"Extracted {name}" + (recycled ? " (the archive is in the Recycle Bin)" : ""), ToastKind.Success);
                }
                else
                {
                    _toasts.Show($"Extracted {name}" + (recycled ? " (the archive is in the Recycle Bin)" : ""), ToastKind.Success, "Open folder",
                        () => OpenFolder(folder));
                }

                break;
            case ShadeNet.Core.Archives.ExtractStatus.NeedsPassword or ShadeNet.Core.Archives.ExtractStatus.WrongPassword:
                // (asked by hand: the password box is open already)
                if (_extractingByHand.Contains(job.Id)) break;
                // found locked when it finished by itself: its password is asked for at once (after any dialog that is open)
                if (_dialogs != null)
                {
                    _ = ExtractAsync(job.Id, job.FileName, result);
                    break;
                }

                _toasts.Show($"{name} is locked with a password.", ToastKind.Info, "Enter password", () => _ = ExtractAsync(job.Id, job.FileName));
                break;
            default:
                _toasts.Show($"Could not extract {name}: {result.Message}", ToastKind.Error);
                break;
        }
    }

    /// <summary>"Extract": unpacks a finished archive now, asking for its password when it has one.</summary>
    public Task CheckExtractAsync(DownloadItemViewModel item) => ExtractAsync(item.Id, item.FileName);

    /// <param name="found">What an earlier try found (it needs a password): it is not tried again without one.</param>
    async Task ExtractAsync(Guid id, string fileName, ShadeNet.Core.Archives.ExtractResult? found = null)
    {
        if (!_extractingByHand.Add(id)) return;
        try
        {
            var result = found ?? await _manager.ExtractAsync(id);
            while (result.Status is ShadeNet.Core.Archives.ExtractStatus.NeedsPassword or ShadeNet.Core.Archives.ExtractStatus.WrongPassword)
            {
                var password = _dialogs == null ? null : await _dialogs.AskPasswordAsync(fileName, result.Status == ShadeNet.Core.Archives.ExtractStatus.WrongPassword);
                if (password == null)
                {
                    // cancelled when it was asked unasked (or nobody to ask): it can be given later, from here or from the card's Extract
                    if (found != null || _dialogs == null)
                        _toasts.Show($"{fileName} is locked with a password.", ToastKind.Info, "Enter password", () => _ = ExtractAsync(id, fileName));
                    return;
                }

                result = await _manager.ExtractAsync(id, password);
            }
        }
        finally
        {
            _extractingByHand.Remove(id);
        }
    }

    void OnCompleted(DownloadJob job)
    {
        _toasts.Show($"{job.FileName} finished", ToastKind.Success, "Open", () => OpenPath(job.TargetPath));
        _ui.BeginInvoke(() =>
        {
            if (_byId.TryGetValue(job.Id, out var item)) Flash(item, (i, on) => i.JustCompleted = on, TimeSpan.FromMilliseconds(1500));
        });
    }

    // ------------------------------------------------------------------------------------------------------------
    // Selection-aware actions
    // ------------------------------------------------------------------------------------------------------------

    /// <summary>Called by the view whenever the list selection changes.</summary>
    public void SetSelection(IEnumerable<DownloadItemViewModel> selected)
    {
        _selection = selected.ToList();
        SelectedCount = _selection.Count;

        // an open drawer shows whatever single download is selected now
        if (Details != null && _selection.Count == 1 && !ReferenceEquals(_selection[0], Details.Item)) OpenDetails(_selection[0]);
    }

    /// <summary>How many downloads are selected (the selection bar shows while any are).</summary>
    [ObservableProperty] int _selectedCount;

    public bool HasSelection => SelectedCount > 0;
    public string SelectionText => SelectedCount == 1 ? "1 selected" : $"{SelectedCount} selected";

    partial void OnSelectedCountChanged(int value)
    {
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(SelectionText));
    }

    // the selection bar: each acts on every selected download it applies to (pausing what runs, resuming what is paused ...)

    [RelayCommand]
    void PauseSelected()
    {
        foreach (var i in _selection.Where(i => i.CanPause)) _manager.Pause(i.Id);
    }

    [RelayCommand]
    void ResumeSelected()
    {
        foreach (var i in _selection.Where(i => i.CanResume)) _manager.Start(i.Id);
    }

    [RelayCommand]
    void QueueSelected()
    {
        foreach (var i in _selection.Where(i => i.CanQueue)) _manager.Enqueue(i.Id);
    }

    [RelayCommand]
    void CopySelectedLinks()
    {
        if (_selection.Count > 0) CopyLinks(_selection[0]);
    }

    [RelayCommand]
    void DeleteSelected() => RemoveWithUndo(_selection.ToList(), deleteFiles: true);

    /// <summary>The cards an action applies to: the whole selection if the clicked card is in it, else just that card.</summary>
    List<DownloadItemViewModel> Targets(DownloadItemViewModel clicked) =>
        _selection.Contains(clicked) ? _selection.ToList() : new List<DownloadItemViewModel> { clicked };

    public void RunPrimary(DownloadItemViewModel item)
    {
        switch (item.State)
        {
            case DownloadState.Completed:
                OpenFile(item);
                break;
            case DownloadState.Paused or DownloadState.Failed:
                ResumeSelectionOf(item);
                break;
            default:
                if (item.IsRecording) FinishRecording(item);
                else PauseSelectionOf(item);
                break;
        }
    }

    /// <summary>Ends a live recording and saves what it has so far.</summary>
    public void FinishRecording(DownloadItemViewModel item) => _manager.FinishRecording(item.Id);

    public void PauseSelectionOf(DownloadItemViewModel clicked)
    {
        foreach (var i in Targets(clicked).Where(i => i.CanPause)) _manager.Pause(i.Id);
    }

    public void ResumeSelectionOf(DownloadItemViewModel clicked)
    {
        foreach (var i in Targets(clicked).Where(i => i.CanResume)) _manager.Start(i.Id);
    }

    /// <summary>Space on the list: pause what is running, resume what is paused.</summary>
    public void ToggleSelection()
    {
        foreach (var i in _selection)
        {
            if (i.CanPause) _manager.Pause(i.Id);
            else if (i.CanResume) _manager.Start(i.Id);
        }
    }

    /// <summary>A finished torrent: stop sharing it (its files stay).</summary>
    public async Task StopSharingAsync(DownloadItemViewModel item)
    {
        await _manager.StopSeedingAsync(item.Id);
        _toasts.Show($"Stopped sharing {item.FileName}", ToastKind.Info);
    }

    /// <summary>A torrent: check its files against it again (see <see cref="DownloadDetailsViewModel.CheckTorrentFilesAgainAsync"/>).</summary>
    public Task CheckFilesAgainAsync(DownloadItemViewModel item) => DownloadDetailsViewModel.CheckTorrentFilesAgainAsync(_manager, _toasts, item);

    /// <summary>A finished torrent: share it again, until the sharing limits in Settings.</summary>
    public async Task ShareAgainAsync(DownloadItemViewModel item)
    {
        if (_manager.Settings.TorrentSeedRatio <= 0)
        {
            _toasts.Show("Sharing finished torrents is off. Turn it on in Settings > Torrents.", ToastKind.Info);
            return;
        }

        if (!await _manager.StartSeedingAsync(item.Id))
            _toasts.Show("It cannot be shared: its files are not all where they were saved.", ToastKind.Error);
    }

    public void OpenFile(DownloadItemViewModel item)
    {
        if (item.State != DownloadState.Completed) return;
        // (a torrent of several files is a folder)
        if (!File.Exists(item.Job.TargetPath) && !Directory.Exists(item.Job.TargetPath))
        {
            _toasts.Show("That file is no longer where it was saved.", ToastKind.Error);
            return;
        }

        OpenPath(item.Job.TargetPath);
    }

    public void OpenSelected()
    {
        foreach (var i in _selection) OpenFile(i);
    }

    /// <summary>"Open with…": Windows' own program chooser for the finished file.</summary>
    public void OpenWith(DownloadItemViewModel item)
    {
        if (item.State != DownloadState.Completed) return;
        if (Directory.Exists(item.Job.TargetPath))
        {
            OpenFile(item);   // a folder (a torrent of several files) opens in Explorer
            return;
        }

        if (!File.Exists(item.Job.TargetPath))
        {
            _toasts.Show("That file is no longer where it was saved.", ToastKind.Error);
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(item.Job.TargetPath) { UseShellExecute = true, Verb = "openas" });
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // the user closed the chooser: nothing to report
        }
        catch (Exception ex)
        {
            _toasts.Show($"Could not show the program list: {ex.Message}", ToastKind.Error);
        }
    }

    /// <summary>IDM's "Refresh download address": look for the same file on the page the link came from.</summary>
    public async Task RefreshAddressAsync(DownloadItemViewModel item)
    {
        if (!item.CanRefreshAddress) return;
        _toasts.Show("Looking for a fresh link on the page…", ToastKind.Info);

        try
        {
            var result = await _manager.RefreshFromOwnerPageAsync(item.Id);
            if (result.Outcome == RefreshOutcome.Found)
            {
                _toasts.Show("Found the new address - resuming.", ToastKind.Success);
                return;
            }

            // The page does not hand out a usable link on its own (a script makes it, or the session ended). IDM's other
            // route: the user starts the download again in the browser and the extension delivers the new address.
            var connected = _bridge?.IsBrowserConnected == true;
            if (_bridge != null) _bridge.ExpectRefresh(item.Id);
            OpenOwnerPage(item);

            var reason = result.Outcome == RefreshOutcome.Unchanged
                ? "The page still shows the same address; your sign-in may have expired."
                : result.Message;
            _toasts.Show(connected
                    ? $"{reason} Start the download again on the page that just opened and ShadeNet will pick up the new link."
                    : $"{reason} Start the download again on the page that just opened. (The browser extension is not connected: install it in Settings so the new link can be picked up automatically.)",
                ToastKind.Info);
        }
        catch (Exception ex)
        {
            _toasts.Show($"Could not refresh the address: {ex.Message}", ToastKind.Error);
        }
    }

    public void OpenOwnerPage(DownloadItemViewModel item)
    {
        if (!item.HasOwnerPage) return;
        try
        {
            Process.Start(new ProcessStartInfo(item.Job.Referer!) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _toasts.Show($"Could not open the page: {ex.Message}", ToastKind.Error);
        }
    }

    public void ShowInFolder(DownloadItemViewModel item)
    {
        // (a torrent writes its files in place as they come)
        var path = item.State == DownloadState.Completed || item.IsTorrent ? item.Job.TargetPath : item.Job.PartPath;
        try
        {
            if (File.Exists(path) || Directory.Exists(path))
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
            else if (Directory.Exists(item.Job.SaveDirectory))
                Process.Start(new ProcessStartInfo(item.Job.SaveDirectory) { UseShellExecute = true });
            else
                _toasts.Show("The save folder does not exist any more.", ToastKind.Error);
        }
        catch (Exception ex)
        {
            _toasts.Show($"Could not open the folder: {ex.Message}", ToastKind.Error);
        }
    }

    public void CopyLinks(DownloadItemViewModel clicked)
    {
        var urls = string.Join(Environment.NewLine, Targets(clicked).Select(i => i.Job.Url));
        try
        {
            Clipboard.SetText(urls);
            _toasts.Show(Targets(clicked).Count == 1 ? "Link copied" : "Links copied", ToastKind.Success);
        }
        catch (Exception ex)
        {
            _toasts.Show($"Could not copy: {ex.Message}", ToastKind.Error);
        }
    }

    static void OpenPath(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch
        {
            // no associated program: Explorer already shows its own message
        }
    }

    // ------------------------------------------------------------------------------------------------------------
    // Removal with undo
    // ------------------------------------------------------------------------------------------------------------

    public void RemoveSelectionOf(DownloadItemViewModel clicked, bool deleteFiles) =>
        RemoveWithUndo(Targets(clicked), deleteFiles);

    /// <summary>Delete key, and Remove on the selection bar.</summary>
    [RelayCommand]
    public void RemoveSelected() => RemoveWithUndo(_selection.ToList(), deleteFiles: false);

    [RelayCommand]
    void ClearCompleted() =>
        RemoveWithUndo(Items.Where(i => i.State == DownloadState.Completed && !i.IsPendingRemoval).ToList(), deleteFiles: false);

    /// <summary>
    /// Cards disappear at once; the engine only forgets them (and deletes files) after a few seconds, so "Undo" is
    /// simply "show them again". Running downloads are paused while they wait.
    /// </summary>
    void RemoveWithUndo(IReadOnlyList<DownloadItemViewModel> items, bool deleteFiles)
    {
        if (items.Count == 0) return;

        foreach (var i in items)
        {
            i.IsPendingRemoval = true;
            if (Details != null && ReferenceEquals(Details.Item, i)) CloseDetails();
            _hidden.Add(i.Id);
            if (i.CanPause) _manager.Pause(i.Id);
        }

        View.Refresh();
        UpdateTexts();
        PendingRemovalChanged?.Invoke();

        var cancelled = false;
        var what = items.Count == 1 ? $"“{items[0].FileName}”" : $"{items.Count} downloads";
        var verb = deleteFiles ? "Deleted" : "Removed";

        _toasts.Show($"{verb} {what}", ToastKind.Info, "Undo", () =>
        {
            cancelled = true;
            foreach (var i in items)
            {
                i.IsPendingRemoval = false;
                _hidden.Remove(i.Id);
            }

            View.Refresh();
            UpdateTexts();
            PendingRemovalChanged?.Invoke();
        }, UndoWindow);

        var timer = new DispatcherTimer(DispatcherPriority.Background, _ui) { Interval = UndoWindow + TimeSpan.FromMilliseconds(300) };
        timer.Tick += async (_, _) =>
        {
            timer.Stop();
            if (cancelled) return;
            foreach (var i in items) await _manager.RemoveAsync(i.Id, deleteFiles);
        };
        timer.Start();
    }
}
