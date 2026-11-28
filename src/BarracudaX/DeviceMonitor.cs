using System.IO;
using HidSharp;

namespace BarracudaX;

public enum NoticeKind { AdapterMissing, AdapterReady, Connected, Disconnected, Battery, Cable, Unavailable }
public sealed record DeviceNotice(NoticeKind Kind, int Value = 0);

public sealed class NotificationParser
{
    private readonly Reassembler assembler = new();

    public DeviceNotice? Feed(byte[] report)
    {
        // Validate complete link reports independently of customer telemetry.
        if (report.Length >= 15 && report.AsSpan(0, 6).SequenceEqual(new byte[] { 1, 0x80, 0x0c, 0x50, 0x49, 0x0e }) &&
            report.AsSpan(11, 3).SequenceEqual(new byte[] { 2, 0, 0xe3 }) && report[14] is 0 or 1)
        { assembler.Reset(); return new(report[14] == 1 ? NoticeKind.Connected : NoticeKind.Disconnected); }
        if (report.Length >= 17 && report.AsSpan(0, 5).SequenceEqual(new byte[] { 1, 0x80, 0x0e, 0x50, 0x49 }) &&
            report.AsSpan(11, 5).SequenceEqual(new byte[] { 4, 0, 0x20, 2, 1 }) && report[16] is 0 or 1)
        { assembler.Reset(); return new(report[16] == 1 ? NoticeKind.Connected : NoticeKind.Disconnected); }
        Message? message;
        try { message = assembler.Feed(report); }
        catch (HeadsetException) { assembler.Reset(); return null; }
        if (message?.Family != 8 || message.Data.Length != 4) return null;
        var data = message.Data;
        if (data[1] != 2 || data[2] != 1) return null;
        return data[0] switch
        {
            0x21 when data[3] <= 100 => new(NoticeKind.Battery, data[3]),
            0x2a when data[3] <= 1 => new(NoticeKind.Cable, data[3]),
            _ => null
        };
    }
}

/// <summary>Passive input reports and USB arrival; never sends a command.</summary>
public sealed class DeviceMonitor : IDisposable
{
    private readonly CancellationTokenSource cancellation = new();
    private readonly AutoResetEvent devicesChanged = new(false);
    private readonly Action<DeviceNotice> publish;
    private readonly Task worker;

    public DeviceMonitor(Action<DeviceNotice> publish)
    {
        this.publish = publish;
        DeviceList.Local.Changed += OnDevicesChanged;
        worker = Task.Run(Listen);
    }

    private void OnDevicesChanged(object? sender, DeviceListChangedEventArgs e) => devicesChanged.Set();

    private void Listen()
    {
        NoticeKind? lastAdapterState = null;
        bool? lastLink = null;
        void Adapter(NoticeKind state)
        {
            if (state == lastAdapterState) return;
            lastAdapterState = state;
            lastLink = null;
            if (!cancellation.IsCancellationRequested) publish(new(state));
        }
        while (!cancellation.IsCancellationRequested)
        {
            try
            {
                using var transport = new UsbTransport();
                var parser = new NotificationParser();
                Adapter(NoticeKind.AdapterReady);
                while (!cancellation.IsCancellationRequested)
                {
                    var report = transport.Read();
                    if (report is null) continue;
                    var notice = parser.Feed(report);
                    if (notice is null) continue;
                    if (notice.Kind is NoticeKind.Connected or NoticeKind.Disconnected)
                    {
                        bool connected = notice.Kind == NoticeKind.Connected;
                        if (lastLink == connected) continue;
                        lastLink = connected;
                    }
                    if (!cancellation.IsCancellationRequested) publish(notice);
                }
            }
            catch (HeadsetException ex)
            {
                Adapter(ex.Code == "missing-adapter" ? NoticeKind.AdapterMissing : NoticeKind.Unavailable);
            }
            catch (Exception)
            {
                // An I/O fault is unknown, not proof that the headset is off.
                Adapter(NoticeKind.Unavailable);
            }
            // Windows USB notifications wake this immediately; the timeout is
            // a fallback for a missed arrival notification, not an HID query.
            if (!cancellation.IsCancellationRequested) devicesChanged.WaitOne(1000);
        }
    }

    public void Dispose()
    {
        DeviceList.Local.Changed -= OnDevicesChanged;
        cancellation.Cancel();
        devicesChanged.Set();
        worker.GetAwaiter().GetResult(); // Input reads have a 100 ms timeout.
        // A queued Windows event may still signal the event; leave it for GC.
        cancellation.Dispose();
    }
}
