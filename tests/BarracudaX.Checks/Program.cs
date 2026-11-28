using System.Buffers.Binary;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using System.Windows.Input;
using System.IO;
using BarracudaX;

internal static class Program
{
    private static int passed;
    private static void Check(bool value, string name)
    {
        if (!value) throw new Exception("FAIL: " + name);
        passed++;
        Console.WriteLine("PASS: " + name);
    }

    private static void Error(string code, Action action)
    {
        try { action(); throw new Exception("Expected " + code); }
        catch (HeadsetException error) { Check(error.Code == code, code); }
    }

    private static HeadsetSession Session(FakeDongle fake) => new(fake, () => fake.Time, ms => fake.Time += ms);

    private static void PumpUntil(Func<bool> done)
    {
        var frame = new DispatcherFrame();
        long deadline = Environment.TickCount64 + 5000;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(10) };
        timer.Tick += (_, _) => { if (done() || Environment.TickCount64 > deadline) frame.Continue = false; };
        timer.Start(); Dispatcher.PushFrame(frame); timer.Stop();
        if (!done()) throw new Exception("Timed out waiting for UI completion");
    }

    private static DeviceNotice? Notice(byte family, byte[] payload)
    {
        var parser = new NotificationParser();
        DeviceNotice? result = null;
        foreach (var report in FakeDongle.Replies(family, payload)) result = parser.Feed(report) ?? result;
        return result;
    }

    [STAThread]
    private static int Main()
    {
        try
        {
            foreach (int preset in Settings.Presets)
                Check(Settings.Encode("preset", [preset]).SequenceEqual(new byte[] { 0x93, 0, 1, (byte)preset }), "preset bounds");
            foreach (var (feature, values) in new (string, int[])[] { ("firmware", [0]), ("gaming", [1]),
                         ("standby", [10]), ("dnd", [2]), ("bands", new int[9]), ("bands", Enumerable.Repeat(6, 10).ToArray()) })
                Error("invalid-request", () => Settings.Encode(feature, values));

            var fake = new FakeDongle();
            var session = Session(fake);
            session.Begin();
            var snapshot = session.ReadSnapshot();
            Check(snapshot.Errors.Length == 0 && snapshot.Battery == 41 && snapshot.Bands!.All(v => v == 0),
                  "fragmented replies, unsolicited data, foreign ACKs");
            Check(!fake.Commands.Any(c => c.Family == 8 && c.Data[0] >= 0x80), "snapshot never changes settings");
            foreach (var (feature, values) in new (string, int[])[] { ("preset", [7]), ("standby", [0]),
                         ("dnd", [1]), ("bands", [-5, -4, -3, -2, -1, 0, 1, 2, 4, 5]) })
                session.Set(feature, values);
            Check(session.ReadSnapshot().Preset == 7, "all four setters verify readback");
            foreach (var eq in EqPresets.All)
            {
                session.Set("bands", eq.Bands.ToArray());
                Check(session.ReadSnapshot().Bands!.SequenceEqual(eq.Bands), $"{eq.Name} EQ writes ten valid bands and verifies");
            }
            session.Restore();
            Check(fake.Route == 0, "successful transaction restores route");

            fake = new FakeDongle { LostSelector = 0x93 };
            session = Session(fake);
            session.Begin();
            Error("timeout", () => session.Set("preset", [7]));
            session.Restore();
            Check(fake.Commands.Count(c => c.Family == 8 && c.Data[0] == 0x93) == 1 && fake.Route == 0,
                  "lost SET reply never retries and route restores");

            fake = new FakeDongle { LostRouteAck = true };
            session = Session(fake);
            Error("timeout", session.Begin);
            fake.LostRouteAck = false;
            session.Restore();
            Check(fake.Route == 0, "lost selection ACK still restores");

            fake = new FakeDongle { RefuseRestore = true };
            session = Session(fake);
            session.Begin();
            Error("route-restore-failed", session.Restore);
            Check(fake.Commands.Count(c => c.Family == 14 && c.Data.SequenceEqual(new byte[] { 0xe1, 0 })) == 2,
                  "restore retry is bounded");

            fake = new FakeDongle { Linked = 0 };
            session = Session(fake);
            Error("disconnected-link", session.Begin);
            Check(!fake.Commands.Any(c => c.Data[0] == 0xe1), "disconnected never selects route");
            fake = new FakeDongle { IgnoreLink = true };
            session = Session(fake);
            Error("unknown-link", session.Begin);
            Check(fake.Commands.Count == 3, "unknown link is bounded and distinct from disconnected");

            fake = new FakeDongle { BadReadback = true };
            session = Session(fake);
            session.Begin();
            Error("unconfirmed", () => session.Set("preset", [7]));
            session.Restore();

            var malformed = new byte[64]; malformed[0] = 1; malformed[1] = 0x80; malformed[2] = 62;
            Error("invalid-response", () => new Reassembler().Feed(malformed));
            var oversized = FakeDongle.Replies(8, new byte[300]).First();
            Error("invalid-response", () => new Reassembler().Feed(oversized));

            Check(Notice(14, [0xe3, 1])?.Kind == NoticeKind.Connected, "validated E3 notification connects");
            Check(Notice(14, [0xe3, 0])?.Kind == NoticeKind.Disconnected, "E3 disconnect uses correct byte");
            Check(Notice(14, [0xe6, 0x1b]) is null, "transport response is not link evidence");
            Check(Notice(8, [0x21, 2, 1, 40]) is { Kind: NoticeKind.Battery, Value: 40 }, "fragmented battery notification");
            Check(Notice(8, [0x21, 2, 1, 101]) is null && Notice(8, [0x21, 1, 1, 40]) is null,
                  "invalid battery and solicited reply ignored by passive parser");
            Check(Notice(8, [0x2a, 2, 1, 1]) is { Kind: NoticeKind.Cable, Value: 1 }, "charging cable notification");
            var transition = new byte[64];
            Convert.FromHexString("01800E504908F70D326900040020020101").CopyTo(transition, 0);
            Check(new NotificationParser().Feed(transition)?.Kind == NoticeKind.Connected, "validated passive link transition");
            transition[16] = 2;
            Check(new NotificationParser().Feed(transition) is null, "unknown transition value never implies link");
            fake = new FakeDongle(); session = Session(fake); session.Begin();
            int beforeTelemetry = fake.Commands.Count;
            Check(session.ReadTelemetry() == new Telemetry(41, false), "battery-only refresh reads telemetry");
            Check(fake.Commands.Skip(beforeTelemetry).Where(c => c.Family == 8).Select(c => c.Data[0]).SequenceEqual(new byte[] { 0x21, 0x2a }),
                  "periodic battery refresh never reads or writes EQ");
            session.Restore();

            var temporary = Directory.CreateTempSubdirectory("barracuda-personal-eq-");
            try
            {
                string path = Path.Combine(temporary.FullName, "personal.json");
                var store = new PersonalEqStore(path);
                int[] personal = [-2, -1, 0, 1, 2, 1, 0, -1, -2, -3];
                store.Save(personal, "Vokal");
                Check(new PersonalEqStore(path).Load()!.Bands.SequenceEqual(personal), "personal curve survives reopening");
                Check(new PersonalEqStore(path).Load()!.ActivePreset == "Vokal", "preset selection saved separately from personal curve");
                File.WriteAllText(path, "{\"Bands\":null}");
                Check(store.Load() is null, "invalid personal file cannot crash startup");
            }
            finally
            {
                if (!Path.GetFullPath(temporary.FullName).StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase))
                    throw new Exception("Unexpected test directory");
                temporary.Delete(recursive: true);
            }

            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            int calls = 0;
            string? writtenFeature = null;
            int[]? writtenBands = null;
            var liveWrites = new System.Collections.Concurrent.ConcurrentQueue<int[]>();
            var window = new MainWindow(preview: true, (feature, values) =>
            {
                calls++;
                writtenFeature = feature;
                writtenBands = values;
                return snapshot with { Preset = 255, Bands = values };
            }, previewBands: bands => { liveWrites.Enqueue(bands.ToArray()); return bands.ToArray(); });
            window.DisplaySnapshot(snapshot);
            var profiles = (UniformGrid)window.FindName("Profiles");
            var standby = (ComboBox)window.FindName("StandbyBox");
            Check(calls == 0 && profiles.IsEnabled && standby.IsEnabled,
                  "displaying snapshot never sends a setting");
            Check(((ComboBoxItem)standby.SelectedItem).Content.ToString() == "15 dakika", "Turkish standby label");
            Check(((StackPanel)window.FindName("EqPanel")).Visibility == Visibility.Collapsed, "native presets hide equalizer");
            Check(window.FindName("EqToggle") is null, "equalizer disclosure removed");
            window.DisplaySnapshot(snapshot with { Preset = 255 });
            Check(((StackPanel)window.FindName("EqPanel")).Visibility == Visibility.Visible, "custom profile shows equalizer");
            var eqChoices = (UniformGrid)window.FindName("EqChoices");
            Check(eqChoices.Children.Count == 5 && eqChoices.IsEnabled, "five custom EQ presets available");
            Check(calls == 0, "reading custom profile never applies a curve");
            ((RadioButton)eqChoices.Children[1]).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            var frame = new DispatcherFrame();
            long deadline = Environment.TickCount64 + 5000;
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(10) };
            timer.Tick += (_, _) =>
            {
                if (((ProgressBar)window.FindName("Activity")).Visibility == Visibility.Hidden || Environment.TickCount64 > deadline)
                    frame.Continue = false;
            };
            timer.Start();
            Dispatcher.PushFrame(frame);
            timer.Stop();
            Check(calls == 1 && writtenFeature == "bands" && writtenBands!.SequenceEqual(EqPresets.All[1].Bands),
                  "clicking a custom preset sends its actual curve exactly once");
            Check(((RadioButton)eqChoices.Children[1]).IsChecked == true, "applied ready curve stays selected");
            ((RadioButton)eqChoices.Children[1]).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            PumpUntil(() => ((ProgressBar)window.FindName("Activity")).Visibility == Visibility.Hidden);
            Check(calls == 2 && writtenBands!.SequenceEqual(snapshot.Bands!), "clicking selected curve restores personal bands");
            Check(eqChoices.Children.Cast<RadioButton>().All(r => r.IsChecked == false), "restoring personal deactivates ready curves");
            var bandPanel = (UniformGrid)window.FindName("BandPanel");
            var firstSlider = (Slider)((StackPanel)bandPanel.Children[0]).Children[1];
            firstSlider.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, 120)
                { RoutedEvent = Mouse.PreviewMouseWheelEvent });
            Check(firstSlider.Value == snapshot.Bands![0] + 1, "mouse wheel changes hovered EQ band by one step");
            for (int step = 0; step < 20; step++)
                firstSlider.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, 120)
                    { RoutedEvent = Mouse.PreviewMouseWheelEvent });
            Check(firstSlider.Value == 5, "mouse wheel respects headset bounds");
            window.HandleNotice(new(NoticeKind.Battery, 38));
            Check(((TextBlock)window.FindName("BatteryText")).Text == "38" && firstSlider.Value == 5,
                  "live battery update preserves edited EQ");
            PumpUntil(() => ((TextBlock)window.FindName("StatusText")).Text.StartsWith("Canlı EQ uygulanıyor"));
            Check(((Button)window.FindName("SaveBands")).IsEnabled, "live audio preview still offers personal saving");
            Check(calls == 2, "live slider preview uses separate verified path, not full settings refresh");
            Check(liveWrites.Count == 1 && liveWrites.Last()[0] == 5, "rapid wheel changes apply latest curve without Save");
            ((Button)window.FindName("SaveBands")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Check(calls == 2 && !((Button)window.FindName("SaveBands")).IsEnabled,
                  "saving already-previewed curve only persists personal settings");
            ((RadioButton)eqChoices.Children[1]).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            PumpUntil(() => ((ProgressBar)window.FindName("Activity")).Visibility == Visibility.Hidden);
            ((RadioButton)eqChoices.Children[1]).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            PumpUntil(() => ((ProgressBar)window.FindName("Activity")).Visibility == Visibility.Hidden);
            Check(calls == 4 && writtenBands![0] == 5, "preset toggle returns to newly saved personal curve");
            window.HandleNotice(new(NoticeKind.Disconnected));
            Check(!profiles.IsEnabled && ((StackPanel)window.FindName("EqPanel")).Visibility == Visibility.Collapsed,
                  "disconnect immediately clears active controls");
            window.DisplaySnapshot(snapshot with { Preset = null, Dnd = null, Bands = null, Standby = null });
            Check(!profiles.IsEnabled && !standby.IsEnabled && !((CheckBox)window.FindName("DndSwitch")).IsEnabled,
                  "unavailable values disable controls instead of assuming defaults");
            Check(calls == 4 && !eqChoices.IsEnabled && ((StackPanel)window.FindName("EqPanel")).Visibility == Visibility.Collapsed,
                  "unknown profile hides and disables EQ without writing");
            window.Close();
            var trayWindow = new MainWindow(preview: true, execute: (_, _) => snapshot, personalStore: new PersonalEqStore())
                { Opacity = 0, ShowInTaskbar = false };
            bool closed = false;
            trayWindow.Closed += (_, _) => closed = true;
            trayWindow.Show();
            ((Button)trayWindow.FindName("TrayButton")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Check(!closed && !trayWindow.IsVisible, "dedicated tray button hides without exiting");
            trayWindow.ShowFromTray();
            Check(trayWindow.IsVisible, "tray restore shows the same window");
            ((Button)trayWindow.FindName("CloseButton")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Check(closed, "X button completely closes application");
            app.Shutdown();
            Console.WriteLine($"{passed} checks passed; no physical hardware commands sent.");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }
}

internal sealed class FakeDongle : IReportTransport
{
    public long Time;
    public int Route;
    public byte Linked = 1;
    public byte? LostSelector;
    public bool LostRouteAck, RefuseRestore, IgnoreLink, BadReadback;
    public readonly List<(byte Family, byte[] Data)> Commands = [];
    private readonly Queue<byte[]> queue = new();
    private readonly Dictionary<byte, byte[]> values = new()
    {
        [0x13] = [0], [0x15] = [5, 5, 5, 5, 5, 5, 5, 5, 5, 5],
        [0x27] = [0], [0x2c] = [15], [0x21] = [41], [0x2a] = [0]
    };

    public static IEnumerable<byte[]> Replies(byte family, byte[] payload)
    {
        byte[] message = [0x50, 0x49, family, 0xc5, 0, 0, 0, 0, (byte)payload.Length, (byte)(payload.Length >> 8), .. payload];
        int offset = 0;
        foreach (int size in new[] { 12, 3 }.Concat(Enumerable.Repeat(61, 8)))
        {
            if (offset == message.Length) break;
            int count = Math.Min(size, message.Length - offset);
            var report = new byte[64]; report[0] = 1; report[1] = 0x80; report[2] = (byte)count;
            message.AsSpan(offset, count).CopyTo(report.AsSpan(3));
            offset += count;
            yield return report;
        }
    }

    private void Send(byte family, byte[] data)
    {
        foreach (var report in Replies(family, data)) queue.Enqueue(report);
    }

    public void Write(byte[] report)
    {
        if (report.Length != 64) throw new Exception("Wrong report size");
        byte family = report[5], seq = report[6];
        int start = family == 6 ? 9 : 8;
        var data = report[start..(start + report[7])];
        Commands.Add((family, data));
        if (family == 8)
        {
            byte selector = data[0];
            byte[] result;
            if (selector >= 0x80)
            {
                if (!BadReadback) values[(byte)(selector & 0x7f)] = data[3..];
                result = [0];
            }
            else result = values[selector];
            if (selector == LostSelector) return;
            Send(8, [selector, 2, (byte)result.Length, .. result]);
            Send(8, [0x7f, 1, 1, 0]);
            Send(8, [selector, 1, (byte)result.Length, .. result]);
            return;
        }
        if (data[0] == 0xe3 && IgnoreLink) return;
        if (data[0] == 0xe1)
        {
            if (!(RefuseRestore && data[1] == 0)) Route = data[1];
            if (LostRouteAck) return;
        }
        Send(1, [family, 0xff, 0]);
        Send(1, [family, (byte)(seq | 0x80), 0, .. family == 6 ? new byte[] { 0xf0, 0, 0, 0 } : []]);
        if (family == 14 && data[0] is 0xe0 or 0xe3 or 0xe6)
            Send(14, [data[0], data[0] switch { 0xe0 => (byte)Route, 0xe3 => Linked, _ => 0x1b }]);
    }

    public byte[]? Read()
    {
        if (queue.TryDequeue(out var report)) return report;
        Time += 100;
        return null;
    }

    public void Dispose() { }
}
