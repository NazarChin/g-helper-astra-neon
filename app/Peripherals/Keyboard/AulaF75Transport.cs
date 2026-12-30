using GHelper.USB;
using HidSharp;
using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace GHelper.Peripherals.Keyboard;

// The 2.4 GHz receiver has multiple HID collections. Only open the F75 vendor
// collection, and never route it through an ASUS USB provider.
internal sealed unsafe class AulaF75Transport : IDisposable
{
    internal const ushort Vendor = 0x3554, Product = 0xFA09;
    private const int Size = 20, Chunk = 14, MaxLivePayload = 200;
    private readonly object gate = new();
    private readonly SafeFileHandle handle;
    private readonly ManualResetEvent completed = new(false);
    private readonly ManualResetEvent closed = new(false);
    private readonly PrecisionWait chunkWait;

    public static string? FindPath() => DeviceList.Local.GetHidDevices(Vendor, Product)
        .FirstOrDefault(d => d.DevicePath.Contains("mi_01&col01", StringComparison.OrdinalIgnoreCase))?.DevicePath;

    public AulaF75Transport(string path)
    {
        chunkWait = new PrecisionWait(closed);
        handle = CreateFileW(path, 0xc0000000, 3, 0, 3, 0x40000000, 0);
        try
        {
            if (handle.IsInvalid || !HidD_GetPreparsedData(handle, out var data)) throw Error();
            try
            {
                Caps caps;
                if (HidP_GetCaps(data, out caps) != 0x110000 || caps.Page != 0xff02 || caps.Usage != 2
                    || caps.Input != Size || caps.Output != Size || caps.Feature != 0)
                    throw new IOException("Unexpected F75 HID collection");
            }
            finally { HidD_FreePreparsedData(data); }
            if (!HidD_SetNumInputBuffers(handle, 128)) throw Error();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        closed.Set();
        lock (gate)
        {
            handle.Dispose();
            completed.Dispose();
            chunkWait.Dispose();
            closed.Dispose();
        }
    }

    private static IOException Error() => new("F75 HID I/O failed", new Win32Exception(Marshal.GetLastWin32Error()));

    // All operations use one overlapped request at a time. Even on timeout,
    // drain completion before releasing the pinned buffer or reusing the event.
    private bool Transfer(Span<byte> packet, bool write, int timeout)
    {
        if (write && packet[1] is not (0x4a or 0x44 or 0x49 or 0x04 or 0x09 or 0x88))
            throw new InvalidOperationException("Unsupported F75 command");
        completed.Reset();
        NativeOverlapped request = new() { EventHandle = completed.SafeWaitHandle.DangerousGetHandle() };
        fixed (byte* buffer = packet)
        {
            bool done = write ? WriteFile(handle, buffer, Size, null, &request)
                              : ReadFile(handle, buffer, Size, null, &request);
            if (!done && Marshal.GetLastWin32Error() != 997) throw Error(); // ERROR_IO_PENDING
            bool cancelled = !done && !completed.WaitOne(timeout);
            if (cancelled) CancelIoEx(handle, &request);
            if (!GetOverlappedResult(handle, &request, out int bytes, true))
            {
                if (cancelled && Marshal.GetLastWin32Error() == 995 && !write) return false;
                throw Error();
            }
            if (bytes != Size) throw new IOException("Short F75 report");
            return true;
        }
    }

    private static byte Checksum(ReadOnlySpan<byte> packet)
    {
        int sum = 0;
        foreach (byte b in packet[..19]) sum += b;
        return (byte)sum;
    }

    private static void MakePacket(Span<byte> packet, byte command, int count, int index, ReadOnlySpan<byte> payload, byte sub = 0)
    {
        packet.Clear();
        packet[0] = 0x13;
        packet[1] = command;
        packet[2] = (byte)count;
        packet[3] = (byte)index;
        packet[4] = (byte)((sub << 4) | payload.Length);
        payload.CopyTo(packet[5..19]);
        packet[19] = Checksum(packet);
    }

    // Drop a frame instead of waiting behind a battery or settings transaction.
    public bool TryStream(Color color)
    {
        if (!Monitor.TryEnter(gate)) return false;
        try
        {
            if (handle.IsClosed) return false;
            Span<byte> packet = stackalloc byte[Size];
            MakePacket(packet, 0x88, 1, 0, [color.R, color.G, color.B], sub: 2);
            return Transfer(packet, true, 100);
        }
        finally { Monitor.Exit(gate); }
    }

    // RAM-only per-key group frame (cmd 0x88, sub=1: [R, G, B, count, led...], <= 200 bytes).
    public bool TryStreamZones(ReadOnlySpan<byte> payload, int chunkGapMs)
    {
        if (payload.IsEmpty || payload.Length > MaxLivePayload) return false;
        if (!Monitor.TryEnter(gate)) return false;
        try
        {
            if (handle.IsClosed) return false;
            Span<byte> packet = stackalloc byte[Size];
            int count = (payload.Length + Chunk - 1) / Chunk;
            for (int i = 0; i < count; i++)
            {
                if (closed.WaitOne(0)) return false;
                int offset = i * Chunk;
                MakePacket(packet, 0x88, count, i, payload.Slice(offset, Math.Min(Chunk, payload.Length - offset)), sub: 1);
                if (!Transfer(packet, true, 100)) return false;
                if (i + 1 < count && chunkGapMs > 0) chunkWait.Wait(chunkGapMs);
            }
            return true;
        }
        finally { Monitor.Exit(gate); }
    }

    internal readonly record struct Status(int Battery, bool Charging);
    public Status? PassiveStatus { get; private set; }

    public static Status? ParseStatus(ReadOnlySpan<byte> packet)
        => packet is [0x13, 0x0a, < 0x80, _, >= 3 and <= 14, 5, <= 100, ..]
            && packet.Length == Size && Checksum(packet) == packet[19]
            ? new(packet[6], (packet[7] & 0x10) != 0) : null;

    private bool Validate(Span<byte> packet)
    {
        if (packet[0] != 0x13 || Checksum(packet) != packet[19] || (packet[2] & 0x80) != 0) return false;
        if (ParseStatus(packet) is { } status) PassiveStatus = status;
        return true;
    }

    private bool Receive(Span<byte> packet, byte command, long until)
    {
        while (Environment.TickCount64 < until)
        {
            if (!Transfer(packet, false, (int)Math.Max(0, until - Environment.TickCount64))) break;
            if (Validate(packet) && packet[1] == command) return true;
        }
        return false;
    }

    private byte[] ReadBlock(byte command, int size)
    {
        int count = (size + Chunk - 1) / Chunk, remaining = count;
        byte[] data = new byte[size];
        Span<bool> received = stackalloc bool[count];
        received.Clear();
        Span<byte> packet = stackalloc byte[Size];
        // An earlier retry can leave trailing chunks queued. Never merge those
        // into a new read-modify-write transaction.
        for (int i = 0; i < 128 && Transfer(packet, false, 0); i++) Validate(packet);
        for (int attempt = 0; attempt < (count == 1 ? 1 : 5); attempt++)
        {
            MakePacket(packet, command, 1, 0, []);
            Transfer(packet, true, 200);
            long until = Environment.TickCount64 + 350;
            while (Receive(packet, command, until))
            {
                int index = packet[3], offset = index * Chunk;
                if (packet[2] != count || index >= count || packet[4] != Math.Min(size - offset, Chunk)) continue;
                packet.Slice(5, packet[4]).CopyTo(data.AsSpan(offset));
                if (!received[index]) remaining--;
                received[index] = true;
                if (remaining == 0) return data;
            }
        }
        throw new TimeoutException($"F75 {command:X2}: missing {remaining}/{count} packets");
    }

    public Status ReadBattery()
    {
        lock (gate)
        {
            PassiveStatus = null;
            var data = ReadBlock(0x4a, 2);
            if (data[0] > 100) throw new InvalidDataException("Invalid F75 battery level");
            // A queued passive report from before this response is older.
            PassiveStatus = null;
            return new(data[0], (data[1] & 0x10) != 0);
        }
    }

    public byte[] ReadConfig()
    {
        lock (gate)
        {
            var data = ReadBlock(0x44, 128);
            if (data is not { Length: 128 } || data[126] != 0x5a || data[127] != 0xa5)
                throw new InvalidDataException("Invalid F75 configuration signature");
            return data;
        }
    }

    public byte[] ReadPalette()
    {
        lock (gate) return ReadBlock(0x49, 490);
    }

    private static void WaitForRelease()
    {
        long deadline = Environment.TickCount64 + 3000;
        int quiet = 0;
        while (Environment.TickCount64 < deadline)
        {
            bool down = false;
            for (int key = 8; key < 255; key++)
                if (GetAsyncKeyState(key) < 0) { down = true; break; }
            if (down) quiet = 0;
            else if (++quiet >= 5) return;
            Thread.Sleep(40);
        }
        throw new TimeoutException("Release held keys before changing F75 settings");
    }

    private void WriteBlock(byte command, byte[] data)
    {
        WaitForRelease();
        Span<byte> packet = stackalloc byte[Size], echo = stackalloc byte[Size];
        int count = (data.Length + Chunk - 1) / Chunk;
        for (int i = 0; i < count; i++)
        {
            int offset = i * Chunk;
            MakePacket(packet, command, count, i, data.AsSpan(offset, Math.Min(Chunk, data.Length - offset)));
            bool ack = false;
            for (int attempt = 0; !ack && attempt < 3; attempt++)
            {
                Transfer(packet, true, 200);
                long until = Environment.TickCount64 + 250;
                while (Receive(echo, command, until))
                    if (echo.SequenceEqual(packet)) { ack = true; break; }
            }
            if (!ack) throw new IOException($"F75 {command:X2}: no echo for packet {i}");
            Thread.Sleep(15);
        }
    }

    internal enum Field { Effect, Brightness, Speed, ColorSlot, Sleep, Side, Knob, OS, WinLock }

    // No public raw block write. Merge one user action into the current device
    // state, retaining unknown bytes and the other nibble of the effect slot.
    public byte[] Change(Field field, int value, byte expectedEffect, Color? custom = null)
    {
        lock (gate)
        {
            byte[] data = ReadConfig();
            int hw = data[10], slot = 58 + 2 * (hw - 1);
            if (field is Field.Brightness or Field.Speed or Field.ColorSlot &&
                (hw != expectedEffect || hw is < 1 or > 34))
                throw new IOException("F75 effect changed on the keyboard. Refresh and try again.");

            switch (field)
            {
                case Field.Effect when value is >= 0 and <= 8 or >= 10 and <= 13 or >= 15 and <= 17 or 32:
                    data[10] = (byte)value;
                    break;
                case Field.Sleep when value is 0 or 2 or 3 or 4 or 6 or 8 or 10 or 20 or 30 or 40:
                    data[24] = (byte)value;
                    break;
                case Field.Side when value is >= 0 and <= 3: data[18] = (byte)value; break;
                case Field.Knob when value is 0 or 1: data[26] = (byte)value; break;
                case Field.OS when value is >= 0 and <= 2: data[27] = (byte)value; break;
                case Field.WinLock when value is 0 or 1: data[15] = (byte)value; break;
                case Field.Brightness when value is >= 0 and <= 9: data[slot] = (byte)value; break;
                case Field.Speed when value is >= 0 and <= 4:
                    data[slot + 1] = (byte)((value << 4) | (data[slot + 1] & 15));
                    break;
                case Field.ColorSlot when hw <= 22 && value is >= 0 and <= 7:
                    if (custom is Color rgb && value < 7)
                    {
                        var palette = ReadPalette();
                        int index = hw * 21 + value * 3;
                        palette[index] = rgb.R;
                        palette[index + 1] = rgb.G;
                        palette[index + 2] = rgb.B;
                        WriteBlock(0x09, palette);
                        data = ReadConfig();
                        if (data[10] != hw) throw new IOException("F75 effect changed during palette update");
                    }
                    data[slot + 1] = (byte)((data[slot + 1] & 0xf0) | value);
                    break;
                default: throw new ArgumentOutOfRangeException(nameof(value));
            }
            WriteBlock(0x04, data);
            return data;
        }
    }

    [StructLayout(LayoutKind.Sequential, Size = 64)]
    private struct Caps { public ushort Usage, Page, Input, Output, Feature; }

    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("hid.dll", SetLastError = true)] private static extern bool HidD_GetPreparsedData(SafeFileHandle handle, out nint data);
    [DllImport("hid.dll")] private static extern bool HidD_FreePreparsedData(nint data);
    [DllImport("hid.dll")] private static extern int HidP_GetCaps(nint data, out Caps caps);
    [DllImport("hid.dll", SetLastError = true)] private static extern bool HidD_SetNumInputBuffers(SafeFileHandle handle, int count);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint security, uint disposition, uint flags, nint template);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool ReadFile(SafeFileHandle h, byte* data, int count, int* read, NativeOverlapped* op);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool WriteFile(SafeFileHandle h, byte* data, int count, int* written, NativeOverlapped* op);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetOverlappedResult(SafeFileHandle h, NativeOverlapped* op, out int count, bool wait);
    [DllImport("kernel32.dll")] private static extern bool CancelIoEx(SafeFileHandle h, NativeOverlapped* op);
}
