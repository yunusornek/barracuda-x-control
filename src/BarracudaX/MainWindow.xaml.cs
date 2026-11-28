using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace BarracudaX;

public partial class MainWindow : Window
{
    private static readonly Brush Muted = new SolidColorBrush(Color.FromRgb(137, 148, 159));
    private static readonly Brush Green = new SolidColorBrush(Color.FromRgb(155, 232, 178));
    private static readonly Brush Warning = new SolidColorBrush(Color.FromRgb(244, 186, 139));
    private readonly bool preview;
    private readonly Func<string?, int[]?, Snapshot> execute;
    private readonly Slider[] sliders = new Slider[10];
    private readonly TextBlock[] bandLabels = new TextBlock[10];
    private Snapshot? current;
    private bool busy, updating, closeRequested;
    private readonly PersonalEqStore personalStore;
    private int[]? personalBands;
    private string? activeEqName;
    private readonly int[] wheelRemainders = new int[10];
    private DeviceMonitor? monitor;
    private readonly DispatcherTimer linkTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private readonly DispatcherTimer batteryTimer = new() { Interval = TimeSpan.FromSeconds(60) };
    private bool probeBusy, telemetryBusy, refreshPending, telemetryPending, stopping;
    private bool? observedLink;
    private long connectionRevision;
    private DateTime? batteryUpdated;
    private Forms.NotifyIcon? trayIcon;
    private System.Drawing.Icon? trayGraphic;
    private System.IO.Stream? trayGraphicStream;
    private readonly DispatcherTimer eqPreviewTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly Func<int[], int[]> previewBands;
    private int[]? pendingPreviewBands;
    private bool liveEqBusy;

    public MainWindow(bool preview = false, Func<string?, int[]?, Snapshot>? execute = null,
                      PersonalEqStore? personalStore = null, Func<int[], int[]>? previewBands = null)
    {
        this.preview = preview;
        this.previewBands = previewBands ?? (preview ? bands => bands.ToArray() : Headset.PreviewBands);
        this.execute = execute ?? ((feature, values) => Headset.Execute(feature, values));
        this.personalStore = personalStore ?? (preview ? new PersonalEqStore() : PersonalEqStore.ForCurrentUser());
        var saved = this.personalStore.Load();
        personalBands = saved?.Bands;
        activeEqName = saved?.ActivePreset;
        InitializeComponent();
        foreach (var eq in EqPresets.All)
        {
            var radio = new RadioButton
            {
                Content = eq.Name, Tag = eq, GroupName = "CustomEq", Height = 30,
                FontSize = 11, ToolTip = eq.Description, Style = (Style)FindResource("Profile")
            };
            radio.Click += async (_, _) =>
            {
                if (!updating && !busy && current?.Preset == 255 && current.Bands is not null)
                    await ApplyCurveAsync(activeEqName == eq.Name ? null : eq);
            };
            EqChoices.Children.Add(radio);
        }
        string[] frequencies = ["31", "63", "125", "250", "500", "1k", "2k", "4k", "8k", "16k"];
        for (int i = 0; i < 10; i++)
        {
            var column = new StackPanel();
            bandLabels[i] = new TextBlock { Text = "—", FontSize = 12, Foreground = Green,
                                          HorizontalAlignment = HorizontalAlignment.Center, Margin = new(0, 0, 0, 6) };
            sliders[i] = new Slider { Style = (Style)FindResource("Band"),
                                      HorizontalAlignment = HorizontalAlignment.Center };
            AutomationProperties.SetName(sliders[i], $"{frequencies[i]} Hz ekolayzır bandı");
            int index = i;
            sliders[i].ValueChanged += (_, _) =>
            {
                if (updating) return;
                activeEqName = null;
                bandLabels[index].Text = sliders[index].Value.ToString("+0;-0;0");
                if (current?.Preset == 255)
                {
                    pendingPreviewBands = BandValues();
                    if (!eqPreviewTimer.IsEnabled) eqPreviewTimer.Start();
                }
                UpdateAvailability();
            };
            column.PreviewMouseWheel += (_, e) =>
            {
                if (!sliders[index].IsEnabled) return;
                wheelRemainders[index] += e.Delta;
                int steps = wheelRemainders[index] / 120;
                wheelRemainders[index] %= 120;
                sliders[index].Value = Math.Clamp(sliders[index].Value + steps, -5, 5);
                e.Handled = true;
            };
            column.Children.Add(bandLabels[i]);
            column.Children.Add(sliders[i]);
            column.Children.Add(new TextBlock { Text = frequencies[i], Foreground = Muted, FontSize = 11,
                                               HorizontalAlignment = HorizontalAlignment.Center, Margin = new(0, 7, 0, 0) });
            BandPanel.Children.Add(column);
        }
        UpdateAvailability();
        linkTimer.Tick += async (_, _) => await ProbeLinkAsync();
        batteryTimer.Tick += async (_, _) => await RefreshTelemetryAsync();
        eqPreviewTimer.Tick += async (_, _) => { eqPreviewTimer.Stop(); await FlushPreviewAsync(); };
        Closed += (_, _) =>
        {
            stopping = true;
            linkTimer.Stop(); batteryTimer.Stop(); eqPreviewTimer.Stop();
            monitor?.Dispose();
            if (trayIcon is not null)
            {
                trayIcon.Visible = false;
                trayIcon.ContextMenuStrip?.Dispose();
                trayIcon.Dispose();
            }
            trayGraphic?.Dispose(); trayGraphicStream?.Dispose();
        };
        SourceInitialized += (_, _) =>
        {
            int corner = 2;
            DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, 33, ref corner, sizeof(int));
        };
        PreviewKeyDown += async (_, e) =>
        {
            if (e.Key == Key.F5) { e.Handled = true; await RunAsync(); }
        };
        SizeChanged += (_, _) =>
        {
            if (preview || !IsLoaded || WindowState != WindowState.Normal) return;
            var area = SystemParameters.WorkArea;
            if (Top + ActualHeight > area.Bottom) Top = Math.Max(area.Top, area.Bottom - ActualHeight);
        };
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (preview) return;
        InitializeTray();
        monitor = new DeviceMonitor(notice =>
        {
            if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!stopping) HandleNotice(notice);
            }));
        });
        linkTimer.Start(); batteryTimer.Start();
        await RunAsync();
    }

    public void DisplaySnapshot(Snapshot snapshot)
    {
        current = snapshot;
        if (observedLink != true) { observedLink = true; connectionRevision++; }
        personalBands ??= snapshot.Bands?.ToArray();
        var active = EqPresets.All.FirstOrDefault(p => p.Name == activeEqName);
        if (active is not null && (snapshot.Bands is null || !snapshot.Bands.SequenceEqual(active.Bands))) activeEqName = null;
        updating = true;
        try
        {
            ConnectionDot.Fill = Green;
            ConnectionText.Text = "Bağlı · 2.4 GHz";
            UpdateBattery(snapshot.Battery, snapshot.Cable);
            foreach (RadioButton radio in Profiles.Children)
                radio.IsChecked = snapshot.Preset == int.Parse((string)radio.Tag);
            DndSwitch.IsChecked = snapshot.Dnd == true;
            DndHint.Text = snapshot.Dnd is null ? "Durum okunamadı" : "Bluetooth bağlantısı için";
            StandbyBox.SelectedItem = StandbyBox.Items.Cast<ComboBoxItem>().FirstOrDefault(
                item => int.Parse((string)item.Tag) == snapshot.Standby);
            for (int i = 0; i < sliders.Length; i++)
            {
                sliders[i].Value = snapshot.Bands?[i] ?? 0;
                bandLabels[i].Text = snapshot.Bands is null ? "—" : snapshot.Bands[i].ToString("+0;-0;0");
            }
            StatusText.Text = snapshot.Errors.Length == 0 ? "Hazır. Değişiklikler kulaklığa kaydedilir." :
                "Okunamadı: " + string.Join(", ", snapshot.Errors) + ". Yenileyebilirsin.";
            StatusText.Foreground = snapshot.Errors.Length == 0 ? Muted : Warning;
        }
        finally { updating = false; }
        UpdateAvailability();
    }

    private void DisplayError(Exception error)
    {
        current = null;
        pendingPreviewBands = null;
        eqPreviewTimer.Stop();
        bool? link = (error as HeadsetException)?.Code is "missing-adapter" or "disconnected-link" ? false : null;
        if (observedLink != link) { observedLink = link; connectionRevision++; }
        updating = true;
        try
        {
            foreach (RadioButton radio in Profiles.Children) radio.IsChecked = false;
            StandbyBox.SelectedIndex = -1;
            DndSwitch.IsChecked = false;
            DndHint.Text = "Durum bilinmiyor";
            foreach (var label in bandLabels) label.Text = "—";
        }
        finally { updating = false; }
        string code = (error as HeadsetException)?.Code ?? "device-error";
        ConnectionDot.Fill = Warning;
        ConnectionText.Text = code switch
        {
            "missing-adapter" => "USB alıcısı bulunamadı",
            "disconnected-link" => "Kulaklık kapalı veya bağlı değil",
            _ => "Bağlantı doğrulanamadı"
        };
        UpdateBattery(null, null);
        StatusText.Foreground = Warning;
        StatusText.Text = code switch
        {
            "missing-adapter" => "USB alıcısını takıp sağ üstten yenile.",
            "disconnected-link" => "Kulaklığı açıp yeniden dene.",
            "unknown-link" => "Kulaklıktan yanıt alınamadı. Bağlantıyı kontrol edip yenile.",
            "multiple-adapters" => "Tek bir Barracuda X USB alıcısı bağla.",
            "busy" => "Başka bir kulaklık işlemi sürüyor. Bitince yenileyebilirsin.",
            "timeout" or "unconfirmed" => "İşlem doğrulanamadı. Tekrar değiştirmeden önce yenile.",
            "route-restore-failed" or "route-not-local" or "route-failed" =>
                "Diğer kulaklık araçlarını kapatıp USB alıcısını çıkar ve yeniden tak.",
            "rejected" => "Kulaklık bu ayarı kabul etmedi. Yenileyip tekrar kontrol et.",
            "invalid-response" => "Kulaklıktan beklenmeyen bir yanıt geldi. Yeniden dene.",
            _ => "Kulaklığa erişilemedi. USB bağlantısını kontrol edip yenile."
        };
        UpdateAvailability();
    }

    private int[] BandValues() => sliders.Select(s => (int)Math.Round(s.Value)).ToArray();

    private void UpdateBattery(int? percent, bool? cable, bool fresh = true)
    {
        bool known = percent is >= 0 and <= 100;
        bool low = known && percent <= 15;
        BatteryText.Text = known ? percent!.Value.ToString() : "—";
        BatteryText.Foreground = known ? Brushes.White : Muted;
        BatteryFill.Width = known ? 44 * percent!.Value / 100.0 : 0;
        BatteryFill.Background = new SolidColorBrush(low ? Color.FromRgb(104, 69, 45) : Color.FromRgb(54, 88, 65));
        BatteryOutline.BorderBrush = known ? (low ? Warning : Green) : Muted;
        BatteryTerminal.Background = BatteryOutline.BorderBrush;
        string description = known ? $"Pil %{percent}" : "Pil durumu bilinmiyor";
        if (cable == true) description += " · Şarj kablosu bağlı";
        if (known && fresh) batteryUpdated = DateTime.Now;
        if (!known) batteryUpdated = null;
        if (batteryUpdated is DateTime updated) description += $"\nSon güncelleme: {updated:HH:mm:ss} · 60 saniyede bir kontrol";
        BatteryIndicator.ToolTip = description;
        AutomationProperties.SetName(BatteryIndicator, description);
        if (trayIcon is not null) trayIcon.Text = known ? $"Barracuda X · %{percent}" : "Barracuda X · Pil bilinmiyor";
    }

    private void UpdateAvailability()
    {
        bool available = !busy && !probeBusy && !telemetryBusy && !liveEqBusy && pendingPreviewBands is null && !closeRequested;
        bool custom = current?.Preset == 255;
        EqPanel.Visibility = custom ? Visibility.Visible : Visibility.Collapsed;
        RefreshButton.IsEnabled = available;
        Profiles.IsEnabled = available && current?.Preset is not null;
        DndSwitch.IsEnabled = available && current?.Dnd is not null;
        StandbyBox.IsEnabled = available && current?.Standby is not null;
        BandPanel.IsEnabled = !busy && !probeBusy && !telemetryBusy && !closeRequested && custom && current?.Bands is not null;
        EqChoices.IsEnabled = available && custom && current?.Bands is not null;
        ResetBands.IsEnabled = EqChoices.IsEnabled;
        PersonalButton.IsEnabled = EqChoices.IsEnabled && personalBands is not null;
        var bands = BandValues();
        bool dirty = personalBands is not null && !bands.SequenceEqual(personalBands);
        SaveBands.IsEnabled = EqChoices.IsEnabled && dirty;
        EqPreset? matching = null;
        foreach (RadioButton radio in EqChoices.Children)
        {
            var eq = (EqPreset)radio.Tag;
            radio.IsChecked = eq.Name == activeEqName && bands.SequenceEqual(eq.Bands);
            if (radio.IsChecked == true) matching = eq;
        }
        EqDescription.Text = matching is not null ? matching.Description : dirty ?
            "Canlı önizleme · Saklamak için Kişisel kaydet." : "Benim ayarım · Kaydettiğin kişisel ekolayzır.";
        bool personal = !dirty && activeEqName is null && personalBands is not null && bands.SequenceEqual(personalBands);
        PersonalButton.Background = new SolidColorBrush(personal ? Color.FromRgb(48, 70, 56) : Color.FromRgb(37, 44, 52));
        PersonalButton.Foreground = personal ? Green : Muted;
    }

    public async Task RunAsync(string? feature = null, int[]? values = null, Action? onSuccess = null)
    {
        if (busy || stopping || closeRequested) return;
        if (feature is null && pendingPreviewBands is not null) { refreshPending = true; return; }
        if (probeBusy || telemetryBusy || liveEqBusy) { if (feature is null) refreshPending = true; return; }
        busy = true;
        long revision = connectionRevision;
        Activity.Visibility = Visibility.Visible;
        StatusText.Text = feature is null ? "Kulaklık okunuyor…" : "Kaydediliyor…";
        StatusText.Foreground = Muted;
        UpdateAvailability();
        try
        {
            var snapshot = await Task.Run(() => execute(feature, values));
            if (revision == connectionRevision)
            {
                DisplaySnapshot(snapshot);
                onSuccess?.Invoke();
            }
            else if (observedLink == true) refreshPending = true;
        }
        catch (Exception ex) { if (revision == connectionRevision) DisplayError(ex); }
        finally
        {
            busy = false;
            Activity.Visibility = Visibility.Hidden;
            UpdateAvailability();
            DrainPending();
        }
    }

    private async void RefreshClick(object sender, RoutedEventArgs e) => await RunAsync();
    private void TrayHideClick(object sender, RoutedEventArgs e) => HideToTray();
    private void CloseClick(object sender, RoutedEventArgs e) => ExitApplication();

    private async void ProfileClick(object sender, RoutedEventArgs e)
    {
        if (updating || busy || current?.Preset is null) return;
        int preset = int.Parse((string)((RadioButton)sender).Tag);
        eqPreviewTimer.Stop(); pendingPreviewBands = null;
        if (preset != current.Preset) await RunAsync("preset", [preset]);
    }

    private async void DndClick(object sender, RoutedEventArgs e)
    {
        if (!updating && !busy && current?.Dnd is not null)
            await RunAsync("dnd", [DndSwitch.IsChecked == true ? 1 : 0]);
    }

    private async void StandbyChanged(object sender, SelectionChangedEventArgs e)
    {
        if (updating || busy || current?.Standby is null || StandbyBox.SelectedItem is not ComboBoxItem item) return;
        int value = int.Parse((string)item.Tag);
        if (value != current.Standby) await RunAsync("standby", [value]);
    }

    private void ResetBandsClick(object sender, RoutedEventArgs e)
    {
        foreach (var slider in sliders) slider.Value = 0;
    }

    private async void SaveBandsClick(object sender, RoutedEventArgs e)
    {
        if (busy || current?.Preset != 255 || current.Bands is null) return;
        var bands = BandValues();
        eqPreviewTimer.Stop(); pendingPreviewBands = null;
        void SavePersonal()
        {
            personalBands = bands.ToArray(); activeEqName = null;
            if (PersistPersonal()) StatusText.Text = "Kişisel ekolayzırın kaydedildi.";
            UpdateAvailability();
        }
        if (bands.SequenceEqual(current.Bands)) SavePersonal();
        else await RunAsync("bands", bands, SavePersonal);
    }

    private bool PersistPersonal()
    {
        if (personalBands is null) return false;
        try { personalStore.Save(personalBands, activeEqName); return true; }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            StatusText.Text = "Kişisel ayar dosyası kaydedilemedi. Disk erişimini kontrol et.";
            StatusText.Foreground = Warning;
            return false;
        }
    }

    private async Task ApplyCurveAsync(EqPreset? preset)
    {
        if (busy || current?.Preset != 255 || current.Bands is null || personalBands is null) return;
        eqPreviewTimer.Stop(); pendingPreviewBands = null;
        // Preserve the personal curve before replacing the headset's single slot.
        if (!PersistPersonal()) return;
        var bands = preset?.Bands.ToArray() ?? personalBands.ToArray();
        await RunAsync("bands", bands, () =>
        {
            activeEqName = preset?.Name;
            PersistPersonal(); UpdateAvailability();
        });
    }

    private async void PersonalClick(object sender, RoutedEventArgs e) => await ApplyCurveAsync(null);

    private void DrainPending()
    {
        if (busy || probeBusy || telemetryBusy || liveEqBusy || stopping) return;
        if (closeRequested) { Close(); return; }
        if (pendingPreviewBands is not null)
        {
            if (!eqPreviewTimer.IsEnabled) _ = FlushPreviewAsync();
            return;
        }
        if (refreshPending) { refreshPending = false; _ = RunAsync(); }
        else if (telemetryPending) { telemetryPending = false; _ = RefreshTelemetryAsync(); }
    }

    private void RequestRefresh()
    {
        if (stopping || closeRequested) return;
        refreshPending = true;
        DrainPending();
    }

    public void HandleNotice(DeviceNotice notice)
    {
        if (stopping || closeRequested) return;
        switch (notice.Kind)
        {
            case NoticeKind.AdapterReady:
                if (current is null) RequestRefresh();
                break;
            case NoticeKind.AdapterMissing:
                DisplayError(new HeadsetException("missing-adapter"));
                refreshPending = telemetryPending = false;
                break;
            case NoticeKind.Unavailable:
                if (observedLink is not null || current is not null)
                    DisplayError(new HeadsetException("device-error"));
                break;
            case NoticeKind.Connected:
                if (observedLink != true)
                {
                    observedLink = true; connectionRevision++;
                    RequestRefresh();
                }
                break;
            case NoticeKind.Disconnected:
                if (observedLink != false || current is not null)
                    DisplayError(new HeadsetException("disconnected-link"));
                refreshPending = telemetryPending = false;
                break;
            case NoticeKind.Battery when current is not null && observedLink == true && notice.Value is >= 0 and <= 100:
                current = current with { Battery = notice.Value };
                UpdateBattery(current.Battery, current.Cable);
                break;
            case NoticeKind.Cable when current is not null && observedLink == true && notice.Value is 0 or 1:
                current = current with { Cable = notice.Value == 1 };
                UpdateBattery(current.Battery, current.Cable, fresh: false);
                telemetryPending = true;
                if (!preview) DrainPending();
                break;
        }
    }

    private async Task ProbeLinkAsync()
    {
        if (stopping || closeRequested || busy || probeBusy || telemetryBusy || liveEqBusy || pendingPreviewBands is not null) return;
        probeBusy = true;
        long revision = connectionRevision;
        UpdateAvailability();
        try
        {
            bool? connected = await Task.Run(Headset.ProbeLink);
            if (revision == connectionRevision && connected is not null)
                HandleNotice(new(connected == true ? NoticeKind.Connected : NoticeKind.Disconnected));
        }
        catch (HeadsetException ex) when (ex.Code == "busy") { }
        catch (HeadsetException ex) when (ex.Code == "missing-adapter")
        { if (revision == connectionRevision) HandleNotice(new(NoticeKind.AdapterMissing)); }
        catch (Exception)
        {
            if (revision == connectionRevision) HandleNotice(new(NoticeKind.Unavailable));
        }
        finally { probeBusy = false; UpdateAvailability(); DrainPending(); }
    }

    private async Task RefreshTelemetryAsync()
    {
        if (stopping || closeRequested || current is null || observedLink != true) return;
        if (busy || probeBusy || telemetryBusy || liveEqBusy || pendingPreviewBands is not null) { telemetryPending = true; return; }
        telemetryPending = false;
        telemetryBusy = true;
        long revision = connectionRevision;
        UpdateAvailability();
        try
        {
            var telemetry = await Task.Run(Headset.ReadTelemetry);
            if (revision == connectionRevision && current is not null && observedLink == true)
            {
                current = current with { Battery = telemetry.Battery, Cable = telemetry.Cable };
                UpdateBattery(telemetry.Battery, telemetry.Cable);
            }
        }
        catch (HeadsetException ex) when (ex.Code == "disconnected-link")
        { if (revision == connectionRevision) HandleNotice(new(NoticeKind.Disconnected)); }
        catch (HeadsetException ex) when (ex.Code == "missing-adapter")
        { if (revision == connectionRevision) HandleNotice(new(NoticeKind.AdapterMissing)); }
        catch (Exception)
        {
            // Keep the last valid percentage and its actual sample timestamp.
            if (revision == connectionRevision)
                BatteryIndicator.ToolTip = $"{BatteryIndicator.ToolTip}\nSon kontrol yanıtlanmadı; son bilinen değer gösteriliyor.";
        }
        finally { telemetryBusy = false; UpdateAvailability(); DrainPending(); }
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (!busy && !probeBusy && !telemetryBusy && !liveEqBusy) return;
        e.Cancel = true;
        closeRequested = true;
        StatusText.Text = "İşlem tamamlanıyor; ardından kapatılacak…";
    }

    public void ShowFromTray()
    {
        if (stopping || closeRequested) return;
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    public void HideToTray()
    {
        if (!stopping && !closeRequested) Hide();
    }

    private async Task FlushPreviewAsync()
    {
        if (pendingPreviewBands is null || stopping || closeRequested || current?.Preset != 255) return;
        if (busy || probeBusy || telemetryBusy || liveEqBusy) return;
        var bands = pendingPreviewBands;
        pendingPreviewBands = null;
        if (current.Bands is not null && bands.SequenceEqual(current.Bands)) { UpdateAvailability(); DrainPending(); return; }
        liveEqBusy = true;
        long revision = connectionRevision;
        UpdateAvailability();
        try
        {
            var confirmed = await Task.Run(() => previewBands(bands));
            if (revision == connectionRevision && current?.Preset == 255)
            {
                current = current with { Bands = confirmed };
                StatusText.Text = "Canlı EQ uygulanıyor · Kişisel kaydet ile saklayabilirsin.";
                StatusText.Foreground = Muted;
            }
        }
        catch (Exception ex)
        {
            // A timeout may have applied the SET. Stop and require a fresh read,
            // rather than replaying either this setter or a queued successor.
            if (revision == connectionRevision) DisplayError(ex);
        }
        finally { liveEqBusy = false; UpdateAvailability(); DrainPending(); }
    }

    public void ExitApplication()
    {
        if (stopping) return;
        Close();
    }

    private void InitializeTray()
    {
        trayGraphicStream = System.Windows.Application.GetResourceStream(
            new Uri("pack://application:,,,/Assets/BarracudaX.ico"))!.Stream;
        trayGraphic = new System.Drawing.Icon(trayGraphicStream);
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Aç", null, (_, _) => Dispatcher.BeginInvoke(new Action(ShowFromTray)));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Tamamen kapat", null, (_, _) => Dispatcher.BeginInvoke(new Action(ExitApplication)));
        trayIcon = new Forms.NotifyIcon
        {
            Icon = trayGraphic, Text = "Barracuda X", Visible = true, ContextMenuStrip = menu
        };
        trayIcon.DoubleClick += (_, _) => Dispatcher.BeginInvoke(new Action(ShowFromTray));
    }
}
