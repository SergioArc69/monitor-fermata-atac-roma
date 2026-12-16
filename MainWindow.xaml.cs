using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Data;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Key = System.Windows.Input.Key;
using MonitorFermataAtacRoma.Models;
using MonitorFermataAtacRoma.Services;
using Forms = System.Windows.Forms;
using Drawing = System.Drawing;

namespace MonitorFermataAtacRoma;

public partial class MainWindow : Window
{
    private const int MaxNameSearchResults = 50;

    private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(30);

    private readonly HttpClient _httpClient = new() { Timeout = TimeSpan.FromSeconds(20) };
    private readonly GtfsStaticData _staticData;
    private readonly GtfsRealtimeService _realtimeService;
    private readonly VehiclePositionsService _vehiclePositionsService;
    private readonly RecentStopsService _recentStops = new();
    private readonly SettingsService _settingsService = new();
    private readonly DispatcherTimer _timer;
    private readonly DispatcherTimer _staticDataTimer;
    private static readonly TimeSpan StaticDataCheckInterval = TimeSpan.FromHours(3);
    private static readonly TimeSpan StaticDataRetryInterval = TimeSpan.FromMinutes(10);
    private readonly Task _staticDataLoadTask;
    private readonly Forms.NotifyIcon _notifyIcon;
    private readonly ObservableCollection<string> _availableLines = new();

    private readonly Forms.NumericUpDown _notifyMinutesUpDown = new() { Minimum = 1, Maximum = 60, Value = 5 };
    private readonly Forms.DateTimePicker _notifyFromPicker = CreateTimePicker();
    private readonly Forms.DateTimePicker _notifyToPicker = CreateTimePicker();

    private static readonly TimeSpan ScheduledFallbackCacheLifetime = TimeSpan.FromMinutes(3);
    private const int MaxScheduledArrivalsPerLine = 10;

    private string? _monitoredStopId;
    private string? _lastNotifiedKey;
    private IReadOnlyList<ArrivalInfo> _lastArrivals = Array.Empty<ArrivalInfo>();
    private List<string>? _pendingLineSelection;
    private bool _isExiting;
    private bool _staticDataNeedsRecovery;

    private string? _scheduledFallbackStopId;
    private IReadOnlyList<ArrivalInfo> _scheduledFallback = Array.Empty<ArrivalInfo>();
    private DateTime _scheduledFallbackFetchedAt = DateTime.MinValue;

    public MainWindow()
    {
        InitializeComponent();

        _staticData = new GtfsStaticData(_httpClient);
        _realtimeService = new GtfsRealtimeService(_httpClient, _staticData);
        _vehiclePositionsService = new VehiclePositionsService(_httpClient);

        _timer = new DispatcherTimer { Interval = RefreshInterval };
        _timer.Tick += async (_, _) => await RefreshArrivalsAsync();

        _staticDataTimer = new DispatcherTimer { Interval = StaticDataCheckInterval };
        _staticDataTimer.Tick += StaticDataTimer_Tick;
        // Fired after any background reload (periodic check, unknown trip, manual refresh).
        _staticData.DataReloaded += () => Dispatcher.BeginInvoke(UpdateStopNameHint);

        _notifyIcon = CreateNotifyIcon();

        NotifyMinutesHost.Child = _notifyMinutesUpDown;
        NotifyFromHost.Child = _notifyFromPicker;
        NotifyToHost.Child = _notifyToPicker;
        _notifyFromPicker.Value = DateTime.Today;
        _notifyToPicker.Value = DateTime.Today.AddHours(23).AddMinutes(59);

        LineFilterListBox.ItemsSource = _availableLines;

        StopIdComboBox.AddHandler(
            System.Windows.Controls.Primitives.TextBoxBase.TextChangedEvent,
            new System.Windows.Controls.TextChangedEventHandler(StopIdComboBox_TextChanged));

        _staticDataLoadTask = LoadStaticDataAsync();
        _ = RestoreLastSessionAsync();
    }

    private static Forms.DateTimePicker CreateTimePicker() => new()
    {
        Format = Forms.DateTimePickerFormat.Custom,
        CustomFormat = "HH:mm",
        ShowUpDown = true,
    };

    private Forms.NotifyIcon CreateNotifyIcon()
    {
        var iconUri = new Uri("pack://application:,,,/Assets/bus.ico");
        var resourceStream = System.Windows.Application.GetResourceStream(iconUri)!.Stream;
        var icon = new Drawing.Icon(resourceStream);

        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Apri", null, (_, _) => ShowFromTray());
        menu.Items.Add("Esci", null, (_, _) => ExitApplication());

        var notifyIcon = new Forms.NotifyIcon
        {
            Icon = icon,
            Text = "Monitor Fermata ATAC Roma",
            Visible = true,
            ContextMenuStrip = menu,
        };
        notifyIcon.DoubleClick += (_, _) => ShowFromTray();
        return notifyIcon;
    }

    private void ShowFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    private void Window_StateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Minimized) Hide();
    }

    // Window.MinWidth/MinHeight alone are unreliable on some DPI setups (a known WPF issue: the OS
    // resize limits end up computed from the wrong DPI scale). Enforcing them directly via the native
    // WM_GETMINMAXINFO message is the standard, DPI-correct workaround.
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        if (PresentationSource.FromVisual(this) is HwndSource hwndSource)
            hwndSource.AddHook(EnforceMinimumSizeHook);
    }

    private IntPtr EnforceMinimumSizeHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WM_GETMINMAXINFO = 0x0024;
        if (msg != WM_GETMINMAXINFO) return IntPtr.Zero;

        var dpiScale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        var minMaxInfo = Marshal.PtrToStructure<MinMaxInfo>(lParam);
        minMaxInfo.PtMinTrackSize.X = (int)Math.Round(MinWidth * dpiScale);
        minMaxInfo.PtMinTrackSize.Y = (int)Math.Round(MinHeight * dpiScale);
        Marshal.StructureToPtr(minMaxInfo, lParam, true);

        handled = true;
        return IntPtr.Zero;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public NativePoint PtReserved;
        public NativePoint PtMaxSize;
        public NativePoint PtMaxPosition;
        public NativePoint PtMinTrackSize;
        public NativePoint PtMaxTrackSize;
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_isExiting)
        {
            _notifyIcon.Dispose();
            return;
        }

        e.Cancel = true;
        Hide();
        _notifyIcon.ShowBalloonTip(3000, "Monitor Fermata ATAC Roma",
            "L'app continua a girare nella system tray. Usa il menu dell'icona per uscire.", Forms.ToolTipIcon.Info);
    }

    private void ExitButton_Click(object sender, RoutedEventArgs e) => ExitApplication();

    private void ExitApplication()
    {
        SaveCurrentSession();
        _isExiting = true;
        System.Windows.Application.Current.Shutdown();
    }

    private void SaveCurrentSession()
    {
        _settingsService.Save(new AppSettings
        {
            WasMonitoring = _monitoredStopId is not null,
            StopId = _monitoredStopId ?? StopIdComboBox.Text.Trim(),
            NotifyEnabled = NotifyCheckBox.IsChecked == true,
            NotifyMinutes = (int)_notifyMinutesUpDown.Value,
            NotifyFrom = _notifyFromPicker.Value.ToString("HH:mm"),
            NotifyTo = _notifyToPicker.Value.ToString("HH:mm"),
            LineFilterEnabled = LineFilterCheckBox.IsChecked == true,
            SelectedLines = LineFilterListBox.SelectedItems.Cast<string>().ToList(),
        });
    }

    private async Task RestoreLastSessionAsync()
    {
        await _staticDataLoadTask;

        var settings = _settingsService.Load();
        if (!settings.WasMonitoring || string.IsNullOrWhiteSpace(settings.StopId)) return;

        NotifyCheckBox.IsChecked = settings.NotifyEnabled;
        _notifyMinutesUpDown.Value = Math.Clamp(settings.NotifyMinutes, (int)_notifyMinutesUpDown.Minimum, (int)_notifyMinutesUpDown.Maximum);
        if (DateTime.TryParseExact(settings.NotifyFrom, "HH:mm", null, System.Globalization.DateTimeStyles.None, out var from))
            _notifyFromPicker.Value = from;
        if (DateTime.TryParseExact(settings.NotifyTo, "HH:mm", null, System.Globalization.DateTimeStyles.None, out var to))
            _notifyToPicker.Value = to;
        LineFilterCheckBox.IsChecked = settings.LineFilterEnabled;
        _pendingLineSelection = settings.SelectedLines;

        StopIdComboBox.Text = settings.StopId;
        await StartMonitoringAsync();
    }

    private async Task LoadStaticDataAsync()
    {
        StatusTextBlock.Text = "Scaricamento dati GTFS statici (linee/fermate)...";
        try
        {
            await _staticData.LoadAsync();
            StatusTextBlock.Text = _staticData.LastRefreshError is null
                ? "Dati caricati. Digita il nome o il codice di una fermata e premi Monitora."
                : $"Aggiornamento non riuscito, uso i dati del {_staticData.DataDate:dd/MM/yyyy}. Riprovo tra poco. Digita il nome o il codice di una fermata e premi Monitora.";
            ScheduleNextStaticDataCheck();
            UpdateStopNameHint();
            UpdateSuggestions();

            // Background, best-effort: a multi-second full scan to learn each stop's transport
            // mode (bus/metro/tram/...), used by the map tooltips and the stop name hint. Nothing
            // waits on this — refresh the hint once it's done in case the user is still looking at
            // the same stop, but the map/hint work fine without it in the meantime.
            _ = Task.Run(_staticData.BuildStopIndexes).ContinueWith(
                _ => UpdateStopNameHint(), TaskScheduler.FromCurrentSynchronizationContext());
        }
        catch (Exception ex)
        {
            StatusTextBlock.Text = $"Errore nel caricamento dei dati statici: {ex.Message}. Riprovo tra poco.";
            _staticDataNeedsRecovery = true;
            ScheduleNextStaticDataCheck();
        }
    }

    /// <summary>
    /// The app can stay in the tray for days, so the static feed is re-checked periodically (a cheap
    /// conditional GET): every few hours normally, soon again after a failed attempt (e.g. no network yet).
    /// </summary>
    private void ScheduleNextStaticDataCheck()
    {
        _staticDataTimer.Interval = _staticData.LastRefreshError is null ? StaticDataCheckInterval : StaticDataRetryInterval;
        _staticDataTimer.Start();
    }

    private async void StaticDataTimer_Tick(object? sender, EventArgs e)
    {
        _staticDataTimer.Stop();
        try
        {
            await _staticData.RefreshAsync(force: true, reparseIfUnchanged: false);
            if (_staticDataNeedsRecovery && _staticData.LastRefreshError is null)
            {
                _staticDataNeedsRecovery = false;
                StatusTextBlock.Text = "Dati caricati. Digita il nome o il codice di una fermata e premi Monitora.";
                UpdateSuggestions();
            }
        }
        catch (Exception)
        {
            // Nothing cached and still offline: keep retrying, the status line already says what's wrong.
        }
        ScheduleNextStaticDataCheck();
    }

    private async void StartButton_Click(object sender, RoutedEventArgs e) => await StartMonitoringAsync();

    private void StopButton_Click(object sender, RoutedEventArgs e)
    {
        _timer.Stop();
        _monitoredStopId = null;
        _lastNotifiedKey = null;
        _lastArrivals = Array.Empty<ArrivalInfo>();
        _availableLines.Clear();
        StartButton.IsEnabled = true;
        StopButton.IsEnabled = false;
        StopIdComboBox.IsEnabled = true;
        Title = "Monitor Fermata ATAC Roma";
        ApplyFilterAndDisplay();
        StatusTextBlock.Text = "Monitoraggio fermato.";
    }

    private async void StopIdComboBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter) await StartMonitoringAsync();
    }

    private void StopIdComboBox_GotFocus(object sender, RoutedEventArgs e) => UpdateSuggestions();

    private void StopIdComboBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        StopIdPlaceholderText.Visibility = StopIdComboBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateStopNameHint();
        UpdateSuggestions();
    }

    private void StopIdComboBox_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (StopIdComboBox.SelectedItem is not StopSuggestion suggestion) return;

        // WPF syncs Text from SelectedItem right after this handler returns, which would
        // overwrite whatever we set here (e.g. back to the item's ToString()). Deferring to
        // the next dispatcher cycle lets our assignment win.
        Dispatcher.BeginInvoke(new Action(() =>
        {
            StopIdComboBox.IsDropDownOpen = false;
            StopIdComboBox.Text = suggestion.StopId;
        }), DispatcherPriority.ContextIdle);
    }

    private async void MapButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_staticDataLoadTask.IsCompleted)
        {
            StatusTextBlock.Text = "Attendo il caricamento dei dati GTFS statici prima di aprire la mappa...";
            await _staticDataLoadTask;
        }

        var dialog = _monitoredStopId is not null
            ? new MapWindow(_staticData, _realtimeService, _vehiclePositionsService, _monitoredStopId,
                availableLines: _availableLines.ToList(),
                lineFilterEnabled: LineFilterCheckBox.IsChecked == true,
                selectedLines: LineFilterListBox.SelectedItems.Cast<string>().ToList())
            : new MapWindow(_staticData, null, null, null, StopIdComboBox.Text.Trim());
        dialog.Owner = this;

        // Mirror "Ferma monitoraggio" from the map into the main window right away: ShowDialog only
        // pumps a nested message loop on this same UI thread, it doesn't block it, so this handler runs
        // (and the main window updates) while the map dialog is still open, not just after it closes.
        dialog.MonitoringStopped += (_, _) => StopButton_Click(this, new RoutedEventArgs());
        dialog.LineFilterChanged += (_, args) => ApplyLineFilterFromMap(args.Enabled, args.SelectedLines);

        var dialogResult = dialog.ShowDialog();
        if (dialogResult == true && dialog.SelectedStopId is not null)
            StopIdComboBox.Text = dialog.SelectedStopId;
    }

    private void SettingsButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SettingsWindow(_staticData) { Owner = this };
        dialog.ShowDialog();

        // Names/routes may have just been refreshed from the dialog.
        UpdateStopNameHint();
        UpdateSuggestions();
    }

    private void LineFilterCheckBox_Changed(object sender, RoutedEventArgs e) => ApplyFilterAndDisplay();

    private void LineFilterListBox_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        UpdateLineFilterEnabledState();
        ApplyFilterAndDisplay();
    }

    /// <summary>The filter only ever does anything with at least one line selected, so keep the master
    /// checkbox disabled (and forcibly unchecked) whenever the selection is empty, rather than letting it
    /// sit checked-but-inert.</summary>
    private void UpdateLineFilterEnabledState()
    {
        var hasSelection = LineFilterListBox.SelectedItems.Count > 0;
        LineFilterCheckBox.IsEnabled = hasSelection;
        if (!hasSelection) LineFilterCheckBox.IsChecked = false;
    }

    /// <summary>Mirrors a line-filter edit made from the map's own header back into the main window
    /// (see MapWindow.LineFilterChanged) — setting these properties re-triggers the Changed/SelectionChanged
    /// handlers above, which call ApplyFilterAndDisplay() same as an edit made directly here would.</summary>
    private void ApplyLineFilterFromMap(bool enabled, IReadOnlyList<string> selectedLines)
    {
        foreach (var line in selectedLines) AddAvailableLine(line);

        LineFilterListBox.SelectedItems.Clear();
        foreach (var line in selectedLines)
            LineFilterListBox.SelectedItems.Add(line);

        // Must come after populating the selection above: Clear() momentarily empties the list,
        // and the SelectionChanged it fires calls UpdateLineFilterEnabledState(), which forces
        // IsChecked back to false while empty — setting it before that point would just be undone.
        if (selectedLines.Count > 0) LineFilterCheckBox.IsChecked = enabled;
    }

    private void UpdateStopNameHint()
    {
        var stopId = StopIdComboBox.Text.Trim();
        if (stopId.Length == 0)
        {
            StopNameHintTextBlock.Text = "";
        }
        else if (!_staticDataLoadTask.IsCompleted)
        {
            StopNameHintTextBlock.Text = "(caricamento nomi fermate...)";
        }
        else if (_staticData.TryGetStopName(stopId, out var stopName))
        {
            StopNameHintTextBlock.Text = _staticData.TryGetStopModes(stopId, out var modes)
                ? $"{stopName} · {modes}"
                : stopName;
        }
        else
        {
            StopNameHintTextBlock.Text = "";
        }
    }

    /// <summary>Refreshes the dropdown: MRU when the field is empty, code-or-name search otherwise.</summary>
    private void UpdateSuggestions()
    {
        var text = StopIdComboBox.Text.Trim();
        List<StopSuggestion> items;

        if (text.Length == 0)
        {
            items = BuildRecentSuggestions();
        }
        else if (_staticDataLoadTask.IsCompleted)
        {
            items = _staticData.SearchStops(text, MaxNameSearchResults).ToList();
        }
        else
        {
            items = new List<StopSuggestion>();
        }

        StopIdComboBox.ItemsSource = items;
        StopIdComboBox.IsDropDownOpen = items.Count > 0 && StopIdComboBox.IsKeyboardFocusWithin;
    }

    private List<StopSuggestion> BuildRecentSuggestions() =>
        _recentStops.StopIds
            .Select(id => new StopSuggestion(id, _staticData.TryGetStopName(id, out var name) ? name : ""))
            .ToList();

    private async Task StartMonitoringAsync()
    {
        var stopId = StopIdComboBox.Text.Trim();
        if (stopId.Length == 0)
        {
            StatusTextBlock.Text = "Inserisci un codice fermata valido.";
            return;
        }

        StartButton.IsEnabled = false;
        StopIdComboBox.IsEnabled = false;
        _monitoredStopId = stopId;
        _lastNotifiedKey = null;
        _availableLines.Clear();
        _recentStops.Touch(stopId);

        if (!_staticDataLoadTask.IsCompleted)
            StatusTextBlock.Text = "Attendo il caricamento dei dati GTFS statici...";
        await _staticDataLoadTask;

        if (_staticData.TryGetStopName(stopId, out var stopName))
            Title = $"Monitor Fermata ATAC Roma — {stopName} ({stopId})";
        else
            StatusTextBlock.Text = $"Attenzione: codice fermata '{stopId}' non trovato nel GTFS statico (proseguo comunque con i dati realtime).";

        StopButton.IsEnabled = true;
        _timer.Start();
        await RefreshArrivalsAsync();
    }

    private async Task RefreshArrivalsAsync()
    {
        if (_monitoredStopId is null) return;

        try
        {
            _lastArrivals = await _realtimeService.GetArrivalsForStopAsync(_monitoredStopId);

            _lastArrivals = _lastArrivals.Count == 0
                ? await GetScheduledFallbackPerLineAsync(_monitoredStopId)
                : await SupplementSparseLinesAsync(_monitoredStopId, _lastArrivals);

            foreach (var line in _lastArrivals.Select(a => a.RouteLabel).Distinct())
                AddAvailableLine(line);

            ApplyPendingLineSelection();
            UpdateLineFilterEnabledState();
            ApplyFilterAndDisplay();
        }
        catch (Exception ex)
        {
            StatusTextBlock.Text = $"Errore durante l'aggiornamento ({DateTime.Now:HH:mm:ss}): {ex.Message}";
        }
    }

    /// <summary>
    /// When a line only has a single realtime arrival, the rider can't yet tell if buses on that line
    /// are still frequent or about to thin out — pad it with the next couple of scheduled (non-live)
    /// arrivals for the same line, clearly marked as such via IsRealtime=false.
    /// </summary>
    /// <summary>
    /// Used when GTFS-RT has nothing at all for the stop. Unlike <see cref="SupplementSparseLinesAsync"/>,
    /// which only tops up lines realtime already partially covers, here every line comes purely from the
    /// static timetable — for a high-frequency line (e.g. a metro) that can mean dozens of runs before end
    /// of service, so cap each line to the next few instead of dumping the whole day.
    /// </summary>
    private async Task<IReadOnlyList<ArrivalInfo>> GetScheduledFallbackPerLineAsync(string stopId)
    {
        var scheduled = await GetScheduledFallbackAsync(stopId);
        return scheduled
            .GroupBy(a => a.RouteLabel)
            .SelectMany(g => g.OrderBy(a => a.ArrivalTime).Take(MaxScheduledArrivalsPerLine))
            .OrderBy(a => a.ArrivalTime)
            .ToList();
    }

    private async Task<IReadOnlyList<ArrivalInfo>> SupplementSparseLinesAsync(string stopId, IReadOnlyList<ArrivalInfo> realtimeArrivals)
    {
        var sparseLines = realtimeArrivals
            .GroupBy(a => a.RouteLabel)
            .Where(g => g.Count() == 1)
            .Select(g => g.Key)
            .ToHashSet();
        if (sparseLines.Count == 0) return realtimeArrivals;

        var scheduled = await GetScheduledFallbackAsync(stopId);
        if (scheduled.Count == 0) return realtimeArrivals;

        var existingTripIds = realtimeArrivals.Select(a => a.TripId).ToHashSet();
        var supplement = scheduled
            .Where(s => sparseLines.Contains(s.RouteLabel) && !existingTripIds.Contains(s.TripId))
            .GroupBy(s => s.RouteLabel)
            .SelectMany(g => g.OrderBy(s => s.ArrivalTime).Take(2));

        return realtimeArrivals.Concat(supplement).OrderBy(a => a.ArrivalTime).ToList();
    }

    /// <summary>
    /// GTFS-RT sometimes has nothing for a stop (quiet periods, feed gaps). Falls back to the static
    /// timetable — a real but non-live schedule — instead of a bare "nessuna corsa". Also reused to pad
    /// sparse lines (see <see cref="SupplementSparseLinesAsync"/>). Cached briefly per stop since the
    /// underlying scan is a multi-second file read, not something to repeat every 30s.
    /// </summary>
    private async Task<IReadOnlyList<ArrivalInfo>> GetScheduledFallbackAsync(string stopId)
    {
        if (_scheduledFallbackStopId == stopId && DateTime.Now - _scheduledFallbackFetchedAt < ScheduledFallbackCacheLifetime)
            return _scheduledFallback;

        // Not filtered by line here (the static scan doesn't know yet which lines will need padding),
        // so cast a wide enough net across all of the stop's lines.
        var scheduled = await Task.Run(() => _staticData.GetScheduledArrivals(stopId, 150));

        _scheduledFallback = scheduled.Select(s => new ArrivalInfo
        {
            TripId = s.TripId,
            RouteLabel = s.RouteLabel,
            Headsign = s.Headsign,
            ArrivalTime = s.ArrivalTime,
            DelaySeconds = 0,
            IsRealtime = false,
        }).ToList();
        _scheduledFallbackStopId = stopId;
        _scheduledFallbackFetchedAt = DateTime.Now;

        return _scheduledFallback;
    }

    /// <summary>Re-selects the line filter saved from the previous session, once its lines show up in the feed.</summary>
    private void ApplyPendingLineSelection()
    {
        if (_pendingLineSelection is null) return;

        foreach (var line in _pendingLineSelection)
            if (_availableLines.Contains(line) && !LineFilterListBox.SelectedItems.Contains(line))
                LineFilterListBox.SelectedItems.Add(line);

        _pendingLineSelection = null;
    }

    private void AddAvailableLine(string label)
    {
        if (_availableLines.Contains(label)) return;
        var index = 0;
        while (index < _availableLines.Count && string.Compare(_availableLines[index], label, StringComparison.OrdinalIgnoreCase) < 0)
            index++;
        _availableLines.Insert(index, label);
    }

    private void ApplyFilterAndDisplay()
    {
        var selectedLines = LineFilterListBox.SelectedItems.Cast<string>().ToHashSet();
        var filterActive = LineFilterCheckBox.IsChecked == true && selectedLines.Count > 0;

        var arrivals = filterActive
            ? _lastArrivals.Where(a => selectedLines.Contains(a.RouteLabel)).ToList()
            : _lastArrivals;

        var view = new ListCollectionView(arrivals.ToList())
        {
            GroupDescriptions = { new PropertyGroupDescription(nameof(ArrivalInfo.RouteLabel)) },
            SortDescriptions =
            {
                new SortDescription(nameof(ArrivalInfo.RouteLabel), ListSortDirection.Ascending),
                new SortDescription(nameof(ArrivalInfo.ArrivalTime), ListSortDirection.Ascending),
            },
        };
        ArrivalsGrid.ItemsSource = view;
        RefreshStarColumnWidths();

        var scheduledCount = arrivals.Count(a => !a.IsRealtime);
        StatusTextBlock.Text = (arrivals.Count, scheduledCount) switch
        {
            (0, _) => $"Ultimo aggiornamento: {DateTime.Now:HH:mm:ss} — nessuna corsa in arrivo trovata per questa fermata.",
            (var total, var sched) when sched == total => $"Ultimo aggiornamento: {DateTime.Now:HH:mm:ss} — nessun dato in tempo reale, mostro {total} corse dall'orario schedulato.",
            (var total, > 0) => $"Ultimo aggiornamento: {DateTime.Now:HH:mm:ss} — {total} corse in arrivo ({scheduledCount} dall'orario schedulato).",
            (var total, _) => $"Ultimo aggiornamento: {DateTime.Now:HH:mm:ss} — {total} corse in arrivo.",
        };

        // The static timetable doesn't reflect real delays, so it's not a reliable enough basis for
        // an "arriving in N minutes" push notification — only notify from live GTFS-RT data.
        if (NotifyCheckBox.IsChecked == true && arrivals.Count > 0 && arrivals[0].IsRealtime)
            MaybeNotifyNextArrival(arrivals[0]);
    }

    /// <summary>
    /// WPF DataGrid quirk: star-sized columns (here "Destinazione") don't redistribute their width
    /// when ItemsSource is assigned for the first time — only a later layout-invalidating event, like
    /// resizing the window, does. Toggling the width forces the recomputation.
    /// </summary>
    /// <remarks>
    /// On a restored session at startup, this can run before the window's very first layout pass has
    /// happened at all (if the GTFS cache is warm, the whole restore chain up to the network call can
    /// complete synchronously, racing ahead of the queued Render-priority layout). Deferring to
    /// ContextIdle — lower priority than layout/render — guarantees the DataGrid has been arranged at
    /// least once before we try to nudge its column widths.
    /// </remarks>
    private void RefreshStarColumnWidths()
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            foreach (var column in ArrivalsGrid.Columns)
            {
                if (!column.Width.IsStar) continue;
                var width = column.Width;
                column.Width = new System.Windows.Controls.DataGridLength(0, System.Windows.Controls.DataGridLengthUnitType.Pixel);
                column.Width = width;
            }
        }), DispatcherPriority.ContextIdle);
    }

    private void MaybeNotifyNextArrival(ArrivalInfo next)
    {
        var notifyThreshold = TimeSpan.FromMinutes((double)_notifyMinutesUpDown.Value);
        if (next.TimeUntilArrival <= TimeSpan.Zero || next.TimeUntilArrival > notifyThreshold) return;
        if (!IsWithinNotifyWindow()) return;

        // Bucketing on the estimated time (rounded down to the previous even minute) means small
        // second-to-second prediction jitter doesn't re-trigger a notification, but a real change
        // in the estimate (e.g. traffic) that crosses into a new bucket still does.
        var bucket = RoundDownToEvenMinute(next.ArrivalTime);
        var key = $"{next.TripId}|{bucket:O}";
        if (key == _lastNotifiedKey) return;

        _lastNotifiedKey = key;
        var minutes = Math.Max(1, (int)Math.Round(next.TimeUntilArrival.TotalMinutes));
        _notifyIcon.ShowBalloonTip(5000, "Autobus in arrivo",
            $"{next.DisplayName} arriva tra {minutes} min ({next.ArrivalTime:HH:mm:ss}).", Forms.ToolTipIcon.Info);
    }

    private static DateTime RoundDownToEvenMinute(DateTime time)
    {
        var evenMinute = time.Minute - (time.Minute % 2);
        return new DateTime(time.Year, time.Month, time.Day, time.Hour, evenMinute, 0);
    }

    private bool IsWithinNotifyWindow()
    {
        var from = _notifyFromPicker.Value.TimeOfDay;
        var to = _notifyToPicker.Value.TimeOfDay;
        var now = DateTime.Now.TimeOfDay;

        return from <= to
            ? now >= from && now <= to
            : now >= from || now <= to; // overnight range, e.g. 22:00-06:00
    }
}
