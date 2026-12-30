using Microsoft.Win32.SafeHandles;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;

namespace GHelper.USB;

internal sealed class AmbientEngine : IDisposable
{
    internal readonly int Interval;
    internal readonly bool Primary;
    internal readonly AuraSpeed Speed;
    internal readonly int RefreshSetting;
    internal int Zones => latest.Length;
    private readonly int tau;
    private readonly bool acpi;
    private readonly Func<bool> active;
    private readonly Action<Color[], bool> write;
    private readonly Thread writer;
    private readonly AutoResetEvent ready = new(false);
    private readonly ManualResetEvent stop = new(false);
    private readonly Color[] latest;
    private bool valid, initialize;

    public AmbientEngine(AuraSpeed speed, int refresh, bool acpi, int zones, Func<bool> active,
        Action<Color[], bool> write, bool primary = false)
    {
        Primary = primary;
        Speed = speed;
        RefreshSetting = refresh;
        this.acpi = acpi;
        this.active = active;
        this.write = write;
        latest = new Color[zones];
        bool perKey15 = primary && zones == AmbientSampler.PerKeyZones;
        bool perKey80 = primary && zones == AmbientSampler.PerKey80Zones;
        (Interval, tau) = speed switch
        {
            AuraSpeed.Fast => perKey80 ? (130, 70) : perKey15 ? (115, 65) : (primary ? 28 : 23, 25),
            AuraSpeed.Slow => perKey80 ? (220, 175) : perKey15 ? (200, 170) : primary ? (83, 110) : (60, 120),
            _ => perKey80 ? (165, 105) : perKey15 ? (145, 100) : (primary ? 40 : 33, 45)
        };
        if (refresh > 0) Interval = Math.Max(acpi ? 20 : 10, refresh);
        writer = new Thread(WriteLoop) { IsBackground = true, Name = primary ? "Ambient Aula" : "Ambient laptop" };
        writer.Start();
        AmbientHub.Attach(this);
    }

    internal void Reset()
    {
        lock (latest) valid = false;
    }

    internal void Publish(ReadOnlySpan<Color> frame)
    {
        lock (latest)
        {
            frame[..Zones].CopyTo(latest);
            initialize |= !valid;
            valid = true;
        }
        ready.Set();
    }

    internal void Refresh()
    {
        lock (latest) initialize = true;
        ready.Set();
    }

    public void Dispose()
    {
        stop.Set();
        ready.Set();
        AmbientHub.Detach(this);
        writer.Join();
        ready.Dispose();
        stop.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GuiThreadInfo
    {
        public int Size, Flags;
        public nint Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        public Rectangle CaretRect;
    }

    [DllImport("user32.dll")]
    private static extern bool GetGUIThreadInfo(uint thread, ref GuiThreadInfo info);

    internal bool CanRun()
    {
        if (stop.WaitOne(0) || !active()) return false;
        if (Primary) return true;
        GuiThreadInfo info = new() { Size = Marshal.SizeOf<GuiThreadInfo>() };
        return !GetGUIThreadInfo(0, ref info) || (info.Flags & 2) == 0; // GUI_INMOVESIZE
    }

    // Take only the latest target. Smoothing, cadence and device I/O belong to
    // this writer, so even a blocked EC call cannot hold up another consumer.
    private void WriteLoop()
    {
        using var clock = new PrecisionWait(stop);
        var target = new Color[Zones];
        var current = new Vector3[Zones];
        var last = new Color[Zones];
        var colors = new Color[Zones];
        bool moving = false, failed = false;
        long completed = 0, lastUpdate = 0;
        while (!stop.WaitOne(0))
        {
            if (!moving && !failed)
            {
                int wait = Timeout.Infinite;
                if (Primary)
                {
                    lock (latest)
                        if (valid) wait = (int)Math.Clamp(380 - Stopwatch.GetElapsedTime(completed).TotalMilliseconds, 0, 380);
                }
                ready.WaitOne(wait);
            }
            if (stop.WaitOne(0)) break;
            double delay = Interval - Stopwatch.GetElapsedTime(lastUpdate).TotalMilliseconds;
            if (acpi) delay = Math.Max(delay, 5 - Stopwatch.GetElapsedTime(completed).TotalMilliseconds);
            clock.Wait(delay);
            if (!CanRun())
            {
                Reset();
                moving = failed = false;
                continue;
            }

            bool init;
            lock (latest)
            {
                if (!valid)
                {
                    moving = failed = false;
                    continue;
                }
                latest.CopyTo(target, 0);
                init = initialize;
                initialize = false;
            }

            long now = Stopwatch.GetTimestamp();
            double dt = Stopwatch.GetElapsedTime(lastUpdate, now).TotalMilliseconds;
            if (!moving) dt = Math.Min(dt, Interval);
            float alpha = init ? 1 : (float)(1 - Math.Exp(-dt / tau));
            lastUpdate = now;
            bool settling = moving;
            moving = false;
            int delta = 0;
            for (int i = 0; i < target.Length; i++)
            {
                Color c = target[i];
                Vector3 goal = new(c.R, c.G, c.B);
                current[i] = init ? goal : current[i] + (goal - current[i]) * alpha;
                Vector3 rounded = Vector3.Round(current[i]);
                if (rounded == goal) current[i] = goal;
                else moving = true;
                Color a = last[i], b = colors[i] = Color.FromArgb((int)rounded.X, (int)rounded.Y, (int)rounded.Z);
                delta = Math.Max(delta, Math.Abs(a.R - b.R) + Math.Abs(a.G - b.G) + Math.Abs(a.B - b.B));
            }
            bool keepAlive = Primary && Stopwatch.GetElapsedTime(completed).TotalMilliseconds >= 360;
            if (!init && !failed && !keepAlive && (delta == 0 || (delta <= 2 && !(settling && !moving)))) continue;
            try
            {
                write(colors, init || failed);
                completed = Stopwatch.GetTimestamp();
                (last, colors) = (colors, last);
                failed = false;
            }
            catch (Exception ex)
            {
                if (!failed) Logger.WriteLine($"Ambient keyboard: {ex.Message}");
                failed = true;
                stop.WaitOne(500);
            }
        }
    }
}

// A normal Windows timeout can turn a 5 ms gap into an entire 15.6 ms tick.
// Use a local high-resolution timer without changing system timer resolution.
internal sealed class PrecisionWait : WaitHandle
{
    [DllImport("kernel32.dll")]
    private static extern SafeWaitHandle CreateWaitableTimerExW(nint attributes, nint name, uint flags, uint access);
    [DllImport("kernel32.dll")]
    private static extern bool SetWaitableTimer(SafeWaitHandle timer, in long due, int period, nint callback, nint arg, bool resume);

    private readonly WaitHandle[] handles;

    public PrecisionWait(WaitHandle interrupt)
    {
        SafeWaitHandle = CreateWaitableTimerExW(0, 0, 2, 0x100002);
        handles = [interrupt, this];
    }

    public void Wait(double ms)
    {
        if (ms <= 0) return;
        long due = -(long)Math.Ceiling(ms * 10000);
        if (!SafeWaitHandle.IsInvalid && SetWaitableTimer(SafeWaitHandle, due, 0, 0, 0, false))
            WaitAny(handles);
        else handles[0].WaitOne((int)Math.Ceiling(ms));
    }
}
