using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace GHelper.Peripherals;

// A separate input handle gets its own queue, so passive status never consumes
// replies destined for a configuration transaction.
internal sealed unsafe class HidStatusReader : IDisposable
{
    private readonly ManualResetEvent stop = new(false);
    private readonly Thread reader;
    private int disposed;

    public HidStatusReader(string path, ushort page, ushort usage, int size, Action<byte[]> receive)
    {
        reader = new Thread(() => Listen(path, page, usage, size, receive))
            { IsBackground = true, Name = "HID peripheral status" };
        reader.Start();
    }

    private void Listen(string path, ushort page, ushort usage, int size, Action<byte[]> receive)
    {
        try
        {
            using var completed = new ManualResetEvent(false);
            WaitHandle[] signals = [stop, completed];
            byte[] report = new byte[size];
            while (!stop.WaitOne(0))
            {
                try
                {
                    using var file = Open(path, page, usage, size, 0);
                    while (!stop.WaitOne(0))
                    {
                        completed.Reset();
                        NativeOverlapped op = new() { EventHandle = completed.SafeWaitHandle.DangerousGetHandle() };
                        int count;
                        fixed (byte* buffer = report)
                        {
                            if (!ReadFile(file, buffer, size, null, &op))
                            {
                                if (Marshal.GetLastWin32Error() != 997) throw new Win32Exception();
                                if (WaitHandle.WaitAny(signals) == 0) CancelIoEx(file, &op);
                            }
                            // Drain even cancelled requests before unpinning or closing.
                            if (!GetOverlappedResult(file, &op, out count, true)) throw new Win32Exception();
                        }
                        if (count == size && !stop.WaitOne(0)) receive(report);
                    }
                }
                catch (Win32Exception)
                {
                    if (stop.WaitOne(1000)) return; // device reset or resuming
                }
            }
        }
        catch (Exception ex) { Logger.WriteLine($"HID status: {ex.Message}"); }
        finally { stop.Dispose(); }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        try { stop.Set(); } catch (ObjectDisposedException) { }
        if (Thread.CurrentThread != reader) reader.Join();
    }

    internal static SafeFileHandle Open(string path, ushort page, ushort usage, int input, int feature)
    {
        bool reading = feature == 0;
        var file = CreateFileW(path, reading ? 0x80000000u : 0xc0000000u, 3, 0, 3, reading ? 0x40000000u : 0, 0);
        try
        {
            if (file.IsInvalid || !HidD_GetPreparsedData(file, out var data)) throw new Win32Exception();
            try
            {
                if (HidP_GetCaps(data, out var caps) != 0x110000 || caps.Page != page || caps.Usage != usage
                    || (reading ? caps.Input != input : caps.Feature != feature))
                    throw new IOException("Unexpected HID collection.");
            }
            finally { HidD_FreePreparsedData(data); }
            return file;
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    [StructLayout(LayoutKind.Sequential, Size = 64)]
    private struct Caps { public ushort Usage, Page, Input, Output, Feature; }

    [DllImport("hid.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool HidD_GetPreparsedData(SafeFileHandle file, out nint data);
    [DllImport("hid.dll")]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool HidD_FreePreparsedData(nint data);
    [DllImport("hid.dll")] private static extern int HidP_GetCaps(nint data, out Caps caps);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint security, uint disposition, uint flags, nint template);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool ReadFile(SafeFileHandle file, byte* data, int size, int* read, NativeOverlapped* op);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetOverlappedResult(SafeFileHandle file, NativeOverlapped* op, out int count, bool wait);
    [DllImport("kernel32.dll")] private static extern bool CancelIoEx(SafeFileHandle file, NativeOverlapped* op);
}
