using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace BarracudaX;

public partial class App : Application
{
    private Mutex? instance;
    private EventWaitHandle? showEvent;
    private RegisteredWaitHandle? showRegistration;
    private bool ownsInstance;
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args.Length > 0)
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            try
            {
                if (e.Args is ["--snapshot", var snapshotPath])
                    File.WriteAllText(snapshotPath, JsonSerializer.Serialize(Headset.Execute()));
                else if (e.Args is ["--monitor-check", var reportPath])
                {
                    var notices = new List<DeviceNotice>();
                    using var ready = new ManualResetEventSlim();
                    using (var monitor = new DeviceMonitor(notice =>
                    {
                        lock (notices) notices.Add(notice);
                        if (notice.Kind == NoticeKind.AdapterReady) ready.Set();
                    }))
                    {
                        if (!ready.Wait(3000)) throw new TimeoutException("No supported USB input listener.");
                        var state = Headset.Execute();
                        var battery = Headset.ReadTelemetry();
                        var link = Headset.ProbeLink();
                        Thread.Sleep(200);
                        lock (notices) File.WriteAllText(reportPath, JsonSerializer.Serialize(new { state, battery, link, notices }));
                    }
                }
                else if (e.Args is ["--lifecycle-check", var lifecyclePath])
                {
                    var window = new MainWindow { Opacity = 0, ShowInTaskbar = false };
                    window.Show();
                    var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
                    timer.Tick += (_, _) =>
                    {
                        if (((System.Windows.Controls.ProgressBar)window.FindName("Activity")).Visibility == Visibility.Visible) return;
                        timer.Stop();
                        try
                        {
                            window.HideToTray();
                            bool hidden = !window.IsVisible;
                            window.ShowFromTray();
                            bool reopened = window.IsVisible;
                            window.ExitApplication();
                            File.WriteAllText(lifecyclePath, JsonSerializer.Serialize(new { hidden, reopened, exited = !window.IsVisible }));
                            Shutdown(hidden && reopened ? 0 : 1);
                        }
                        catch (Exception ex) { File.WriteAllText(lifecyclePath, ex.ToString()); Shutdown(1); }
                    };
                    timer.Start();
                    return;
                }
                else if (e.Args is ["--preview", var directory, ..])
                {
                    Directory.CreateDirectory(directory);
                    var snapshot = e.Args.Length == 3 ? JsonSerializer.Deserialize<Snapshot>(File.ReadAllText(e.Args[2]))! :
                        new Snapshot(0, new int[10], false, 15, 41, false, []);
                    var window = new MainWindow(preview: true) { ShowInTaskbar = false, Opacity = 0 };
                    window.Show();
                    window.DisplaySnapshot(snapshot);
                    SavePreview(window, Path.Combine(directory, "compact.png"));
                    window.DisplaySnapshot(snapshot with { Preset = 255, Bands = EqPresets.All[0].Bands.ToArray() });
                    SavePreview(window, Path.Combine(directory, "equalizer.png"));
                    window.Close();
                }
                else throw new ArgumentException("Unknown diagnostic arguments.");
                Shutdown(0);
            }
            catch (Exception ex)
            {
                // Diagnostics opt into a file; normal use never creates logs.
                string path = Path.Combine(Path.GetTempPath(), "barracuda-diagnostic-error.txt");
                File.WriteAllText(path, ex.ToString());
                Shutdown(1);
            }
            return;
        }
        instance = new Mutex(true, @"Local\BarracudaXDesktop", out ownsInstance);
        if (!ownsInstance)
        {
            try { using var existing = EventWaitHandle.OpenExisting(@"Local\BarracudaXDesktopShow"); existing.Set(); }
            catch (WaitHandleCannotBeOpenedException) { }
            Shutdown();
            return;
        }
        showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\BarracudaXDesktopShow");
        showRegistration = ThreadPool.RegisterWaitForSingleObject(showEvent, (_, _) =>
        {
            if (!Dispatcher.HasShutdownStarted)
                Dispatcher.BeginInvoke(new Action(() => (MainWindow as MainWindow)?.ShowFromTray()));
        }, null, Timeout.Infinite, executeOnlyOnce: false);
        MainWindow = new MainWindow();
        MainWindow.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        showRegistration?.Unregister(null);
        showEvent?.Dispose();
        if (ownsInstance) instance?.ReleaseMutex();
        instance?.Dispose();
        base.OnExit(e);
    }

    private static void SavePreview(MainWindow window, string path)
    {
        window.UpdateLayout();
        window.Dispatcher.Invoke(() => { }, DispatcherPriority.Render);
        var visual = (FrameworkElement)window.Content;
        int width = (int)Math.Ceiling(visual.ActualWidth), height = (int)Math.Ceiling(visual.ActualHeight);
        var bitmap = new RenderTargetBitmap(width * 2, height * 2, 192, 192, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }
}
