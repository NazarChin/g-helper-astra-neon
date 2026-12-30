using HidSharp;
using Microsoft.Win32.SafeHandles;
using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace GHelper.Peripherals.Mouse;

internal sealed class AttackSharkX3Transport : IDisposable
{
    internal const ushort Vendor = 0x1D57, Wireless = 0xFA60, Wired = 0xFA61;
    private const int FeatureSize = 262;
    internal sealed record DevicePaths(ushort Product, string Config, string? Status);

    internal static DevicePaths? FindDevice()
    {
        var devices = DeviceList.Local.GetHidDevices(Vendor)
            .Where(d => d.ProductID is Wireless or Wired).ToArray();
        foreach (var device in devices.OrderByDescending(d => d.ProductID == Wired))
        {
            string path = device.DevicePath;
            if (!path.Contains("mi_02&col04", StringComparison.OrdinalIgnoreCase)) continue;
            // The instance suffix differs only in the collection index.
            string prefix = path[..path.LastIndexOf('&')].Replace("&col04", "&col03", StringComparison.OrdinalIgnoreCase);
            var status = devices.FirstOrDefault(d => d.DevicePath.StartsWith(prefix + "&", StringComparison.OrdinalIgnoreCase));
            return new((ushort)device.ProductID, path, status?.DevicePath);
        }
        return null;
    }

    internal readonly record struct Stage(int Dpi, Color Led, bool Enabled);
    internal sealed record Settings(Stage[] Stages, int Active, int Hz, int Lod, bool Ripple,
        bool AngleSnap, bool MotionSync, int SleepTicks, int DeepMinutes, int DebounceMs);

    // Keep the original replies including the wireless length and trailer.
    internal sealed record Snapshot(byte[] Version, byte[] Poll, byte[] Sensor, byte[] Power, byte[] Buttons)
    {
        internal string Firmware => $"{Version[3]:X2}{Version[4]:X2}";

        internal Settings Decode()
        {
            var stages = new Stage[6];
            for (int i = 0; i < stages.Length; i++)
            {
                int raw = Sensor[8 + i] | Sensor[16 + i] << 8;
                int rgb = 25 + i * 3;
                stages[i] = new((raw + 1) * 50, Color.FromArgb(Sensor[rgb], Sensor[rgb + 1], Sensor[rgb + 2]),
                    (Sensor[5] & (1 << i)) != 0);
            }
            return new(stages, Sensor[24] - 1, 1000 / Poll[3], Sensor[3] + 1, Sensor[4] != 0,
                Sensor[6] != 0, Sensor[7] != 0, Power[9], (Power[4] & 0xf0) | (Power[5] >> 4), Power[10] * 2);
        }

        internal void VerifyMatch(Snapshot other)
        {
            if (!Version.SequenceEqual(other.Version) || !Poll.SequenceEqual(other.Poll)
                || !Sensor.SequenceEqual(other.Sensor) || !Power.SequenceEqual(other.Power)
                || !Buttons.SequenceEqual(other.Buttons))
                throw new InvalidDataException("Mouse settings differ. Refresh before applying again.");
        }

        // Patch only known fields. Preserve unused slots, reserved bytes and the entire button table.
        internal Snapshot WithSettings(Settings value)
        {
            if (value.Stages.Length != 6 || value.Active is < 0 or > 5 || !value.Stages[value.Active].Enabled
                || value.Lod is not (1 or 2) || value.Hz is not (125 or 250 or 500 or 1000)
                || value.SleepTicks is < 1 or > 60 || value.DeepMinutes is < 1 or > 60
                || value.DebounceMs is < 2 or > 50 || value.DebounceMs % 2 != 0)
                throw new InvalidDataException("Invalid X3 settings.");

            byte[] sensor = Sensor.ToArray(), power = Power.ToArray(), poll = Poll.ToArray();
            sensor[3] = (byte)(value.Lod - 1);
            sensor[4] = Convert.ToByte(value.Ripple);
            sensor[5] = 0;
            sensor[6] = Convert.ToByte(value.AngleSnap);
            sensor[7] = Convert.ToByte(value.MotionSync);
            sensor[24] = (byte)(value.Active + 1);
            for (int i = 0; i < 6; i++)
            {
                var stage = value.Stages[i];
                if (stage.Dpi is < 50 or > 26000 || stage.Dpi % 50 != 0)
                    throw new InvalidDataException("Invalid X3 DPI.");
                if (stage.Enabled) sensor[5] |= (byte)(1 << i);
                int raw = stage.Dpi / 50 - 1;
                sensor[8 + i] = (byte)raw;
                sensor[16 + i] = (byte)(raw >> 8);
                sensor[25 + i * 3] = stage.Led.R;
                sensor[26 + i * 3] = stage.Led.G;
                sensor[27 + i * 3] = stage.Led.B;
            }
            power[4] = (byte)((value.DeepMinutes & 0xf0) | 3);
            power[5] = (byte)((value.DeepMinutes << 4) | 8);
            power[9] = (byte)value.SleepTicks;
            power[10] = (byte)(value.DebounceMs / 2);
            poll[3] = (byte)(1000 / value.Hz);
            poll[4] = (byte)~poll[3];
            BinaryPrimitives.WriteUInt16BigEndian(sensor.AsSpan(50), Sum(sensor, 50));
            BinaryPrimitives.WriteUInt16BigEndian(power.AsSpan(11), Sum(power, 11));
            return this with { Sensor = sensor, Power = power, Poll = poll };
        }
    }

    private static ushort Sum(byte[] data, int offset)
    {
        ushort sum = 0;
        for (int i = 3; i < offset; i++) sum += data[i];
        return sum;
    }

    private static void Check(byte[] data, int offset)
    {
        if (Sum(data, offset) != BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(offset)))
            throw new InvalidDataException($"Invalid X3 checksum for 0x{data[0]:X2}.");
    }

    private readonly DevicePaths paths;
    private readonly object gate = new();
    private readonly HidStatusReader? listener;
    private volatile bool disposed;
    private bool IsWired => paths.Product == Wired;
    internal event Action<bool, int>? BatteryEvent;

    internal AttackSharkX3Transport(DevicePaths device, Action<bool, int>? onBattery = null)
    {
        paths = device;
        if (device.Product is not (Wireless or Wired) ||
            !device.Config.Contains($"vid_{Vendor:x4}&pid_{device.Product:x4}&mi_02&col04", StringComparison.OrdinalIgnoreCase))
            throw new IOException("Unexpected X3 configuration path.");
        BatteryEvent += onBattery;
        if (device.Status != null) listener = new HidStatusReader(device.Status, 0x0a, 0, 5, OnReport);
    }

    private void OnReport(byte[] report)
    {
        if (!disposed && report is [3, 0x10, 0x40, _, >= 1 and <= 10])
            BatteryEvent?.Invoke(report[3] != 0, report[4] * 10);
    }

    public void Dispose()
    {
        disposed = true;
        listener?.Dispose();
        lock (gate) { } // Let a started commit finish before shutdown.
    }

    private SafeFileHandle Open()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        return HidStatusReader.Open(paths.Config, 0x0b, 0, 0, FeatureSize);
    }

    private static void Send(SafeFileHandle file, ReadOnlySpan<byte> packet)
    {
        byte[] buffer = new byte[FeatureSize];
        packet.CopyTo(buffer);
        for (int attempt = 0; ; attempt++)
        {
            if (HidD_SetFeature(file, buffer, buffer.Length)) return;
            int error = Marshal.GetLastWin32Error();
            // ERROR_GEN_FAILURE is common on the first SetFeature after a read.
            // Never retry a payload inside a partially transmitted burst.
            bool transient = error == 31 || (error == 121 && packet[0] == 0xa0);
            if (!transient || attempt >= 2 || packet[0] is not (0xa0 or 0x0c))
                throw new IOException($"X3 SetFeature 0x{packet[0]:X2} failed ({error}).", new Win32Exception(error));
            Thread.Sleep(attempt == 0 ? 100 : 400);
        }
    }

    private static byte[] Get(SafeFileHandle file, byte id)
    {
        var buffer = new byte[FeatureSize];
        buffer[0] = id;
        if (!HidD_GetFeature(file, buffer, buffer.Length)) throw new Win32Exception();
        return buffer;
    }

    private byte[] Request(SafeFileHandle file, byte id, byte length)
    {
        // Report 0x05 is prone to freezing the shared 2.4G Beken radio when retried aggressively.
        if (id == 0x05) return Query(file, id, length);
        try { return Query(file, id, length); }
        catch (Exception ex) when (ex is TimeoutException or Win32Exception { NativeErrorCode: 31 or 121 })
        {
            // A timed-out GetFeature invalidates the exchange. Only repeat
            // the read-only mailbox query, never a settings write.
            Thread.Sleep(100);
            return Query(file, id, length);
        }
    }

    private byte[] Query(SafeFileHandle file, byte id, byte length)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        Send(file, [0xa0, id, length, 0, 1]);
        int expected = IsWired ? length : length + 2;
        for (int i = 0; i < 12; i++)
        {
            Thread.Sleep(i == 0 ? 450 : 100);
            ObjectDisposedException.ThrowIf(disposed, this);
            if (Get(file, 0xa0) is not [0xa0, 1, ..]) continue;
            var reply = Get(file, id);
            if (reply[0] == id && reply[1] == expected && reply[2] == 1) return reply[..expected];
        }
        throw new TimeoutException($"No valid X3 reply for 0x{id:X2}. Wake the mouse and refresh.");
    }

    internal Snapshot ReadSnapshot()
    {
        lock (gate)
        {
            using var file = Open();
            return ReadSnapshot(file);
        }
    }

    private Snapshot ReadSnapshot(SafeFileHandle file)
    {
        var version = Request(file, 0x0b, 8);
        if (version[3] != 0x10) throw new InvalidDataException("Unsupported X3 firmware.");
        var poll = Request(file, 6, 9);
        if (poll[3] is not (1 or 2 or 4 or 8) || poll[4] != (byte)~poll[3])
            throw new InvalidDataException("Invalid X3 polling rate.");
        var sensor = Request(file, 4, 56);
        Check(sensor, 50);
        if (sensor[49] != 1 || sensor[5] > 0x3f)
            throw new InvalidDataException("Unsupported X3 stage layout.");
        var power = Request(file, 5, 15);
        Check(power, 11);
        var buttons = Request(file, 8, 59);
        Check(buttons, 57);
        Snapshot snapshot = new(version, poll, sensor, power, buttons);
        snapshot.VerifyMatch(snapshot.WithSettings(snapshot.Decode()));
        return snapshot;
    }

    internal Snapshot ApplyBurst(Snapshot baseline, Settings edits)
    {
        lock (gate)
        {
            using var file = Open();
            var live = ReadSnapshot(file);
            live.VerifyMatch(baseline);
            var expected = live.WithSettings(edits);
            int gap = IsWired ? 15 : 500;

            void WriteReport(byte[] reply, byte logicalLength)
            {
                var packet = reply[..logicalLength];
                packet[1] = logicalLength;
                Thread.Sleep(gap);
                Send(file, packet);
            }

            ObjectDisposedException.ThrowIf(disposed, this);
            Send(file, [0x0c, 10, 1, 0xfe, 1, 0xfe, 0, 0, 0, 0]);
            WriteReport(expected.Sensor, 56);
            WriteReport(expected.Power, 15);
            WriteReport(expected.Poll, 9);
            WriteReport(live.Buttons, 59);
            Thread.Sleep(gap);
            var actual = ReadSnapshot(file);
            expected.VerifyMatch(actual);
            return actual;
        }
    }

    [DllImport("hid.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool HidD_SetFeature(SafeFileHandle file, byte[] data, int length);
    [DllImport("hid.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool HidD_GetFeature(SafeFileHandle file, [In, Out] byte[] data, int length);
}
