using System.Buffers.Binary;
using System.IO;
using HidSharp;

namespace BarracudaX;

public sealed class HeadsetException(string code) : Exception(code)
{
    public string Code { get; } = code;
}

public interface IReportTransport : IDisposable
{
    void Write(byte[] report);
    byte[]? Read();
}

public sealed class UsbTransport : IReportTransport
{
    private readonly HidStream stream;

    public UsbTransport()
    {
        var devices = DeviceList.Local.GetHidDevices(0x1532, 0x0552).Where(d =>
            d.DevicePath.Contains("&mi_03", StringComparison.OrdinalIgnoreCase) &&
            d.GetReportDescriptor().DeviceItems.Any(item => item.Usages.GetAllValues().Any(usage => (usage >> 16) == 0xff00)) &&
            d.GetMaxInputReportLength() == 64 && d.GetMaxOutputReportLength() == 64).ToArray();
        if (devices.Length != 1)
            throw new HeadsetException(devices.Length == 0 ? "missing-adapter" : "multiple-adapters");
        stream = devices[0].Open();
        stream.ReadTimeout = 100;
        stream.WriteTimeout = 2000;
    }

    public void Write(byte[] report)
    {
        if (report.Length != 64) throw new HeadsetException("invalid-request");
        stream.Write(report);
    }

    public byte[]? Read()
    {
        var buffer = new byte[64];
        try
        {
            int count = stream.Read(buffer, 0, buffer.Length);
            if (count == 0) throw new IOException("HID connection closed.");
            return buffer[..count];
        }
        catch (TimeoutException) { return null; }
    }

    public void Dispose() => stream.Dispose();
}

public sealed record Message(byte Family, byte[] Data);

public sealed class Reassembler
{
    private readonly List<byte> pending = [];
    private int expected;

    public void Reset() { pending.Clear(); expected = 0; }

    public Message? Feed(byte[] report)
    {
        if (report.Length < 3 || report[0] != 1 || report[1] != 0x80) return null;
        int count = report[2];
        if (count > 61 || report.Length < 3 + count) throw new HeadsetException("invalid-response");
        var chunk = report.AsSpan(3, count);
        if (pending.Count == 0)
        {
            if (count < 10 || chunk[0] != 0x50 || chunk[1] != 0x49) return null;
            expected = 10 + BinaryPrimitives.ReadUInt16LittleEndian(chunk[8..]);
            if (expected > 268) throw new HeadsetException("invalid-response");
        }
        pending.AddRange(chunk[..Math.Min(count, expected - pending.Count)].ToArray());
        if (pending.Count < expected) return null;
        var frame = pending.ToArray();
        pending.Clear();
        return new Message(frame[2], frame[10..]);
    }
}

public sealed record Snapshot(int? Preset, int[]? Bands, bool? Dnd, int? Standby,
                             int? Battery, bool? Cable, string[] Errors);
public sealed record Telemetry(int Battery, bool Cable);

public static class Settings
{
    public static readonly int[] Presets = [0, 7, 8, 9, 255];
    public static readonly int[] StandbyTimes = [0, 5, 15, 30, 45, 60];

    public static byte[] Encode(string feature, int[] values)
    {
        byte selector;
        int[] encoded = values;
        switch (feature)
        {
            case "preset" when values.Length == 1 && Presets.Contains(values[0]): selector = 0x93; break;
            case "standby" when values.Length == 1 && StandbyTimes.Contains(values[0]): selector = 0xac; break;
            case "dnd" when values.Length == 1 && values[0] is 0 or 1: selector = 0xa7; break;
            case "bands" when values.Length == 10 && values.All(v => v is >= -5 and <= 5):
                selector = 0x95; encoded = values.Select(v => v + 5).ToArray(); break;
            default: throw new HeadsetException("invalid-request");
        }
        return [selector, 0, (byte)encoded.Length, .. encoded.Select(v => (byte)v)];
    }
}

public sealed class HeadsetSession(IReportTransport transport, Func<long>? clock = null, Action<int>? sleep = null)
{
    private readonly Func<long> now = clock ?? (() => Environment.TickCount64);
    private readonly Action<int> delay = sleep ?? Thread.Sleep;
    private readonly Reassembler parser = new();
    private byte sequence;
    private bool selected;
    private static readonly byte[] ReadLength = [0x25, 0x34, 0x12, 0x5a, 0x5a, 1, 0, 0, 0, 0xf0, 0, 0, 0];

    private byte NextSequence() => sequence = (byte)(sequence % 127 + 1);

    public static byte[] Report(byte family, byte seq, byte[] data)
    {
        int start = family == 6 ? 9 : 8;
        if (data.Length > 64 - start) throw new HeadsetException("invalid-request");
        var report = new byte[64];
        report[0] = 1; report[1] = 0x80; report[2] = (byte)(start + data.Length - 3);
        report[3] = 0x50; report[4] = 0x41; report[5] = family; report[6] = seq;
        report[7] = (byte)data.Length;
        data.CopyTo(report, start);
        return report;
    }

    private byte[] Request(byte family, byte[] payload, bool linkReply = false)
    {
        parser.Reset();
        byte seq = NextSequence();
        transport.Write(Report(family, seq, payload));
        bool acked = false;
        long deadline = now() + 3000;
        while (now() < deadline)
        {
            byte[]? report = transport.Read();
            if (report is null) continue;
            var message = parser.Feed(report);
            if (message is null) continue;
            var data = message.Data;
            if (message.Family == 1 && data.Length >= 3 && data[0] == family && data[1] == (seq | 0x80))
            {
                if (data[2] != 0) throw new HeadsetException("rejected");
                if (!linkReply) return data[3..];
                acked = true;
            }
            else if (acked && linkReply && message.Family == 14 && data.Length >= 1 && data[0] == payload[0])
                return data[1..];
        }
        throw new HeadsetException("timeout");
    }

    private byte[] Link(byte command, params byte[] args) => Request(14, [command, .. args], command != 0xe1);

    public bool? ReadLink(int attempts = 3)
    {
        for (int attempt = 0; attempt < attempts; attempt++)
        {
            try
            {
                var state = Link(0xe3);
                if (state.SequenceEqual(new byte[] { 0 })) return false;
                if (state.SequenceEqual(new byte[] { 1 })) return true;
            }
            catch (HeadsetException ex) when (ex.Code == "timeout") { }
            if (attempt < attempts - 1) delay(2000);
        }
        return null;
    }

    public void Begin()
    {
        bool? linked = ReadLink();
        if (linked != true) throw new HeadsetException(linked == false ? "disconnected-link" : "unknown-link");
        var status = Link(0xe6);
        if (status.Length != 1 || (status[0] & 8) == 0) throw new HeadsetException("transport-unavailable");
        if (!Link(0xe0).SequenceEqual(new byte[] { 0 })) throw new HeadsetException("route-not-local");
        // Mark before sending: a lost ACK may still have selected the route.
        selected = true;
        Link(0xe1, 1);
        if (!Link(0xe0).SequenceEqual(new byte[] { 1 })) throw new HeadsetException("route-failed");
        var readLength = Request(6, ReadLength);
        if (!readLength.SequenceEqual(new byte[] { 0xf0 }) &&
            !readLength.SequenceEqual(new byte[] { 0xf0, 0, 0, 0 })) throw new HeadsetException("invalid-response");
    }

    public void Restore()
    {
        if (!selected) return;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                Link(0xe1, 0);
                if (Link(0xe0).SequenceEqual(new byte[] { 0 })) { selected = false; return; }
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or HeadsetException) { }
        }
        throw new HeadsetException("route-restore-failed");
    }

    private byte[] Customer(byte[] request)
    {
        parser.Reset();
        transport.Write(Report(8, NextSequence(), request));
        long deadline = now() + 3000;
        while (now() < deadline)
        {
            var report = transport.Read();
            if (report is null) continue;
            var message = parser.Feed(report);
            if (message is null || message.Family != 8) continue;
            var data = message.Data;
            if (data.Length < 3 || data[0] != request[0] || data[1] != 1) continue;
            if (data[2] != data.Length - 3) throw new HeadsetException("invalid-response");
            return data[3..];
        }
        throw new HeadsetException("timeout");
    }

    private int Scalar(byte selector, Func<int, bool> valid)
    {
        var data = Customer([selector, 0, 0]);
        if (data.Length != 1 || !valid(data[0])) throw new HeadsetException("invalid-response");
        return data[0];
    }

    private int[] Bands()
    {
        var data = Customer([0x15, 0, 0]);
        if (data.Length != 10 || data.Any(v => v > 10)) throw new HeadsetException("invalid-response");
        return data.Select(v => v - 5).ToArray();
    }

    public void Set(string feature, int[] values)
    {
        var command = Settings.Encode(feature, values);
        // Never retry a setter: a lost response does not prove it wasn't applied.
        if (!Customer(command).SequenceEqual(new byte[] { 0 })) throw new HeadsetException("rejected");
        int[] actual = feature switch
        {
            "preset" => [Scalar(0x13, Settings.Presets.Contains)],
            "standby" => [Scalar(0x2c, Settings.StandbyTimes.Contains)],
            "dnd" => [Scalar(0x27, v => v is 0 or 1)],
            "bands" => Bands(),
            _ => throw new HeadsetException("invalid-request")
        };
        if (!actual.SequenceEqual(values)) throw new HeadsetException("unconfirmed");
    }

    public Snapshot ReadSnapshot()
    {
        var errors = new List<string>();
        int? Get(string name, byte selector, Func<int, bool> valid)
        {
            try { return Scalar(selector, valid); }
            catch (HeadsetException) { errors.Add(name); return null; }
        }
        int? preset = Get("Ses profili", 0x13, Settings.Presets.Contains);
        int[]? bands = null;
        try { bands = Bands(); } catch (HeadsetException) { errors.Add("Ekolayzır"); }
        int? dnd = Get("Rahatsız etmeyin", 0x27, v => v is 0 or 1);
        int? standby = Get("Otomatik kapanma", 0x2c, Settings.StandbyTimes.Contains);
        int? battery = Get("Pil", 0x21, v => v is >= 0 and <= 100);
        int? cable = Get("Şarj kablosu", 0x2a, v => v is 0 or 1);
        return new(preset, bands, dnd is null ? null : dnd == 1, standby, battery,
                   cable is null ? null : cable == 1, errors.ToArray());
    }

    public Telemetry ReadTelemetry() => new(Scalar(0x21, v => v is >= 0 and <= 100),
                                            Scalar(0x2a, v => v is 0 or 1) == 1);
}

public static class Headset
{
    public static Snapshot Execute(string? feature = null, int[]? values = null,
                                   Func<IReportTransport>? factory = null)
    {
        if (feature is not null) Settings.Encode(feature, values ?? []);
        return WithSession(session =>
        {
            session.Begin();
            if (feature is not null) session.Set(feature, values!);
            return session.ReadSnapshot();
        }, factory);
    }

    public static bool? ProbeLink() => WithSession(session => session.ReadLink(attempts: 1));

    public static Telemetry ReadTelemetry() => WithSession(session =>
    {
        session.Begin();
        return session.ReadTelemetry();
    });

    public static int[] PreviewBands(int[] bands)
    {
        Settings.Encode("bands", bands);
        return WithSession(session =>
        {
            session.Begin();
            session.Set("bands", bands);
            return bands.ToArray();
        });
    }

    private static T WithSession<T>(Func<HeadsetSession, T> action, Func<IReportTransport>? factory = null)
    {
        using var mutex = new Mutex(false, @"Local\BarracudaX0552Control");
        bool acquired;
        try { acquired = mutex.WaitOne(0); } catch (AbandonedMutexException) { acquired = true; }
        if (!acquired) throw new HeadsetException("busy");
        try
        {
            using var transport = factory?.Invoke() ?? new UsbTransport();
            var session = new HeadsetSession(transport);
            try
            {
                return action(session);
            }
            finally { session.Restore(); }
        }
        finally { mutex.ReleaseMutex(); }
    }
}
