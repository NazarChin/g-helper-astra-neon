using GHelper.Display;
using System.Diagnostics;

namespace GHelper.USB;

internal static class AmbientHub
{
    private static readonly List<AmbientEngine> consumers = [];
    private static readonly List<CaptureRunner> runners = [];

    public static void Attach(AmbientEngine consumer)
    {
        lock (consumers)
        {
            consumers.Add(consumer);
            Rebind(false);
        }
    }

    public static void Detach(AmbientEngine consumer)
    {
        lock (consumers)
        {
            consumers.Remove(consumer);
            Rebind(false);
        }
    }

    public static void Rebind(bool topologyChanged = true)
    {
        lock (consumers)
        {
            var previous = runners.ToList();
            runners.Clear();
            try
            {
                var panel = consumers.Any(c => !c.Primary) ? ScreenCCD.GetInternalScreen() : null;
                var groups = consumers.Select(c => (Sink: c, Screen: c.Primary ? Screen.PrimaryScreen : panel))
                    .Where(pair => pair.Screen != null)
                    .GroupBy(pair => pair.Screen!.DeviceName, StringComparer.OrdinalIgnoreCase);
                var pending = new List<(Screen, AmbientEngine[])>();
                foreach (var group in groups)
                {
                    var sinks = group.Select(p => p.Sink).ToArray();
                    var runner = topologyChanged ? null : previous.FirstOrDefault(r => r.Matches(group.Key, sinks));
                    if (runner != null)
                    {
                        runners.Add(runner);
                        previous.Remove(runner);
                    }
                    else pending.Add((group.First().Screen!, sinks));
                }

                // Release old duplications before opening replacements on the same adapter.
                foreach (var old in previous) old.Dispose();
                previous.Clear();
                foreach (var (screen, sinks) in pending)
                    runners.Add(new CaptureRunner(screen, sinks));
            }
            catch (Exception ex)
            {
                foreach (var old in previous) old.Dispose();
                Logger.WriteLine($"Ambient display change: {ex.Message}");
            }
        }
    }

    // Membership is immutable until the next topology or subscription change.
    private sealed class CaptureRunner : IDisposable
    {
        private readonly ManualResetEvent stop = new(false);
        private readonly Thread thread;
        private readonly Screen screen;
        private readonly AmbientEngine[] sinks;
        private readonly int[] sinkOffsets;
        private readonly bool needSingle, needStrix, needPerKey, needPerKey80;
        private readonly Color[] target;

        public CaptureRunner(Screen screen, AmbientEngine[] sinks)
        {
            this.screen = screen;
            this.sinks = sinks;
            needSingle = sinks.Any(c => c.Zones == 1);
            needStrix = sinks.Any(c => c.Zones == 8);
            needPerKey = sinks.Any(c => c.Zones == AmbientSampler.PerKeyZones);
            needPerKey80 = sinks.Any(c => c.Zones == AmbientSampler.PerKey80Zones);
            int off1 = 0;
            int off8 = needSingle ? 1 : 0;
            int off15 = off8 + (needStrix ? 8 : 0);
            int off80 = off15 + (needPerKey ? AmbientSampler.PerKeyZones : 0);
            target = new Color[off80 + (needPerKey80 ? AmbientSampler.PerKey80Zones : 0)];
            sinkOffsets = sinks.Select(c => c.Zones == AmbientSampler.PerKey80Zones ? off80
                : c.Zones == AmbientSampler.PerKeyZones ? off15
                : c.Zones == 8 ? off8 : off1).ToArray();
            thread = new Thread(Run) { IsBackground = true, Name = $"Ambient {screen.DeviceName}" };
            thread.Start();
        }

        public bool Matches(string name, AmbientEngine[] consumers) =>
            screen.DeviceName == name && sinks.AsSpan().SequenceEqual(consumers);

        public void Dispose()
        {
            stop.Set();
            thread.Join();
            stop.Dispose();
        }

        private void Run()
        {
            using var clock = new PrecisionWait(stop);
            while (!stop.WaitOne(0))
            {
                bool active = false;
                foreach (var sink in sinks) active |= sink.CanRun();
                if (!active)
                {
                    stop.WaitOne(100);
                    continue;
                }
                try { Capture(clock); }
                catch (Exception ex)
                {
                    Logger.WriteLine($"Ambient capture paused: {ex.Message}");
                    stop.WaitOne(1000);
                }
                finally { foreach (var sink in sinks) sink.Reset(); }
                stop.WaitOne(100);
            }
        }

        private void Capture(PrecisionWait clock)
        {
            var sampler = new AmbientSampler(needSingle, needStrix, needPerKey, needPerKey80);
            DxgiCapture? dxgi = null;
            GdiCapture? gdi = null;
            long retry = 0;
            bool logged = false, hasFrame = false;
            var running = new bool[sinks.Length];
            try
            {
                while (!stop.WaitOne(0))
                {
                    int interval = int.MaxValue;
                    for (int i = 0; i < sinks.Length; i++)
                    {
                        var sink = sinks[i];
                        bool active = sink.CanRun();
                        if (running[i] != active)
                        {
                            sink.Reset();
                            if (active && hasFrame) sink.Publish(target.AsSpan(sinkOffsets[i], sink.Zones));
                            running[i] = active;
                        }
                        if (active) interval = Math.Min(interval, sink.Interval);
                    }
                    if (interval == int.MaxValue) return;
                    long start = Stopwatch.GetTimestamp();
                    bool frame = false;
                    if (dxgi != null || start >= retry)
                    {
                        try
                        {
                            dxgi ??= new DxgiCapture(screen);
                            frame = dxgi.Capture(60, sampler, target);
                            if (frame && !logged)
                            {
                                Logger.WriteLine($"Ambient DXGI: {dxgi.Description}");
                                logged = true;
                                gdi?.Dispose();
                                gdi = null;
                            }
                        }
                        catch (Exception ex)
                        {
                            // Includes access lost, invalid call, device removal and unsupported surfaces.
                            dxgi?.Dispose();
                            dxgi = null;
                            logged = false;
                            retry = Stopwatch.GetTimestamp() + 5 * Stopwatch.Frequency;
                            if (gdi == null)
                                Logger.WriteLine($"Ambient GDI fallback: {screen.DeviceName}, {ex.HResult:X8} {ex.Message}");
                        }
                    }
                    if (dxgi == null)
                    {
                        gdi ??= new GdiCapture(screen);
                        gdi.Capture(sampler, target);
                        frame = true;
                    }
                    if (!frame) continue;
                    hasFrame = true;
                    for (int i = 0; i < sinks.Length; i++)
                        if (running[i]) sinks[i].Publish(target.AsSpan(sinkOffsets[i], sinks[i].Zones));
                    clock.Wait(interval - Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                }
            }
            finally
            {
                if (logged) Logger.WriteLine($"Ambient DXGI stopped: {screen.DeviceName}");
                dxgi?.Dispose();
                gdi?.Dispose();
            }
        }
    }
}
