using GHelper.USB;
using Field = GHelper.Peripherals.Keyboard.AulaF75Transport.Field;

namespace GHelper.Peripherals.Keyboard.Models;

internal sealed class AulaF75(string path) : AsusKeyboard(AulaF75Transport.Vendor, AulaF75Transport.Product, path, 0x13)
{
    internal static readonly Dictionary<byte, string> Effects = new()
    {
        [0] = "Off", [1] = "Static", [2] = "Breathing", [3] = "Spectrum", [4] = "Row Ripple",
        [5] = "Raindrops", [6] = "Wave", [7] = "Ripple", [8] = "Twinkle", [10] = "Snake",
        [11] = "Stream", [12] = "Reactive", [13] = "Center Wave", [15] = "Rainbow Wheel",
        [16] = "Waterfall", [17] = "Center Flash", [32] = "Custom"
    };
    internal static readonly int[] SleepSteps = [2, 3, 4, 6, 8, 10, 20, 30, 40, 0];
    internal static readonly Color[] Presets = [Color.Red, Color.Lime, Color.Blue, Color.Yellow, Color.Magenta, Color.Cyan, Color.White];

    internal sealed class Settings(byte[] data)
    {
        public byte Effect => data[10];
        private int Slot => 58 + 2 * (Effect - 1);
        public int Brightness => Effect is >= 1 and <= 34 ? data[Slot] : 0;
        public int Speed => Effect is >= 1 and <= 34 ? data[Slot + 1] >> 4 : 0;
        public int ColorSlot => Effect is >= 1 and <= 34 ? data[Slot + 1] & 15 : 0;
        public int Sleep => data[24];
        public int Side => data[18];
        public bool Locked => data[15] == 1;
        public int Knob => data[26];
        public int OS => data[27];
        public bool HasColor => Effect is >= 1 and <= 22 and not (3 or 15 or 16);
    }

    internal enum AmbientStyle { Off = 0, SingleZone = 1, PerKey = 2, PerKey80 = 3 }

    // 80 physical LED indices in exact order matching AmbientSampler.Aula80Bounds.
    private static readonly byte[] PerKey80Leds =
    [
        0, 12, 18, 24, 30, 36, 42, 48, 54, 60, 66, 72, 78,
        1, 7, 13, 19, 25, 31, 37, 43, 49, 55, 61, 67, 73, 79, 85,
        2, 8, 14, 20, 26, 32, 38, 44, 50, 56, 62, 68, 74, 80, 86,
        3, 9, 15, 21, 27, 33, 39, 45, 51, 57, 63, 69, 81, 87,
        4, 10, 16, 22, 28, 34, 40, 46, 52, 58, 64, 70, 82, 88,
        5, 11, 17, 35, 53, 59, 77, 83, 89,
    ];

    // 5 columns x 3 rows (15 fixed zones, all 80 physical keys of Aula F75).
    // Fixed membership prevents group-switching flicker; 15*4 + 80 = 140 bytes = exactly 10 HID chunks.
    private static readonly byte[][] PerKeyZones =
    [
        // Top band (F-row + Number row)
        [0, 12, 1, 7, 13],
        [18, 24, 30, 19, 25, 31],
        [36, 42, 48, 37, 43, 49, 55],
        [54, 60, 66, 61, 67, 73],
        [72, 78, 79, 85],
        // Middle band (QWER + ASDF)
        [2, 8, 14, 3, 9, 15],
        [20, 26, 32, 21, 27, 33],
        [38, 44, 50, 39, 45, 51],
        [56, 62, 68, 57, 63, 69],
        [74, 80, 86, 81, 87],
        // Bottom band (ZXCV + Bottom row)
        [4, 10, 5, 11, 17],
        [16, 22, 28],
        [34, 40, 46, 35],
        [52, 58, 64, 53, 59],
        [70, 82, 88, 77, 83, 89],
    ];

    private readonly object state = new();
    private AulaF75Transport? transport;
    private HidStatusReader? listener;
    private AmbientEngine? ambient;
    private System.Threading.Timer? poll;
    private long nextPoll;
    private bool disposed, paused, missedBattery;
    private volatile int brightness = Math.Clamp(AppConfig.Get("aula_ambient_brightness", 9), 0, 9);
    private AuraSpeed speed = (AuraSpeed)Math.Clamp(AppConfig.Get("aula_ambient_speed", 1), 0, 2);
    private AmbientStyle manualAmbient = (AmbientStyle)Math.Clamp(AppConfig.Get("aula_ambient", 0), 0, 3);
    private AmbientStyle syncStyle = (AmbientStyle)Math.Clamp(AppConfig.Get("aula_ambient_sync_style", AppConfig.Is("aula_ambient_perkey") ? 2 : 1), 1, 3);
    private volatile Settings? config;
    private byte[]? palette;

    public Settings? Configuration => config;
    public AmbientStyle ActiveAmbient => PeripheralsProvider.IsKeyboardAuraSync
        ? (Aura.Mode == AuraMode.AMBIENT ? syncStyle : AmbientStyle.Off)
        : manualAmbient;
    public bool IsAmbient => ActiveAmbient != AmbientStyle.Off;
    public int AmbientBrightness => brightness;
    public AuraSpeed AmbientSpeed => speed;
    public string BatteryText => IsDeviceReady ? $"{Battery}%" + (Charging ? " \u26a1" : "") : "Asleep";

    public override string GetDisplayName() => "Aula F75";
    public override bool HasBattery() => true;
    public override bool HasProfiles() => false;
    public override bool HasLowBatteryWarning() => false;
    public override bool HasPerKeyRGB() => false;
    public override bool HasKeyBindings() => false;
    public override int MaxBrightness() => 9;

    // Leave the inherited ASUS provider null for the lifetime of this device.
    public override void SetProvider()
    {
        lock (state)
        {
            if (disposed) return;
            if (!Aura.AmbientPaused) transport ??= new AulaF75Transport(DevicePath!);
            listener ??= new HidStatusReader(DevicePath!, 0xff02, 2, 20, packet =>
            {
                if (AulaF75Transport.ParseStatus(packet) is not { } status) return;
                lock (state)
                {
                    if (disposed || Aura.AmbientPaused) return;
                    if (transport == null) Refresh(true);
                    else Report(status);
                }
            });
        }
    }
    protected override byte[]? WriteForResponse(byte[] packet) => null;
    public override void WriteColorDirect(Color color) { }
    public override bool SyncFromLaptopAura() { UpdateAmbient(); return true; }
    public override void ReadBattery() => Refresh(false);

    public override void Dispose()
    {
        lock (state)
        {
            if (disposed) return;
            disposed = true;
            poll?.Dispose();
            CloseSession();
            base.Dispose();
        }
        listener?.Dispose();
    }

    private void CloseSession()
    {
        ambient?.Dispose();
        ambient = null;
        transport?.Dispose();
        transport = null;
    }

    private void Report(AulaF75Transport.Status status)
    {
        missedBattery = false;
        Battery = status.Battery;
        Charging = status.Charging;
        SetDeviceReady(true);
        NotifyBatteryUpdated();
    }

    private void SchedulePoll()
    {
        int delay = IsDeviceReady ? 120_000 : 300_000;
        nextPoll = Environment.TickCount64 + delay;
        poll ??= new System.Threading.Timer(_ => Refresh(false));
        poll.Change(delay, Timeout.Infinite);
    }

    public void Refresh(bool force, bool settings = false)
    {
        lock (state)
        {
            if (disposed) return;
            if (Aura.AmbientPaused)
            {
                paused = true;
                CloseSession();
                return;
            }
            if (!force && Environment.TickCount64 < nextPoll) return;
            if (!force && IsIdle())
            {
                SchedulePoll();
                return;
            }
            try
            {
                transport ??= new AulaF75Transport(DevicePath!);
                AulaF75Transport.Status status;
                try { status = transport.ReadBattery(); }
                catch (TimeoutException) when (ambient != null && !missedBattery)
                {
                    // A dropped 0x4A reply alone doesn't mean the live stream is dead.
                    missedBattery = true;
                    SchedulePoll();
                    return;
                }
                finally
                {
                    if (IsAmbient) ambient?.Refresh();
                }
                if (settings || config == null || !IsDeviceReady)
                    config = new Settings(transport.ReadConfig());
                if (settings || (!IsDeviceReady && palette != null)) palette = transport.ReadPalette();
                Report(transport.PassiveStatus ?? status);
            }
            catch (Exception ex)
            {
                Logger.WriteLine($"Aula F75: {ex.Message}");
                CloseSession();
                SetDeviceReady(false);
                NotifyBatteryUpdated();
            }
            SchedulePoll();
            UpdateAmbient();
        }
    }

    public Color SlotColor(int index)
    {
        if (config is not { HasColor: true } c || index is < 0 or > 6) return Color.White;
        int start = c.Effect * 21 + index * 3;
        return palette is { } p ? Color.FromArgb(p[start], p[start + 1], p[start + 2]) : Presets[index];
    }

    public void Change(Field field, int value, byte effect, Color? rgb = null)
    {
        lock (state)
        {
            if (disposed || !IsDeviceReady || transport == null || Aura.AmbientPaused)
                throw new IOException("Aula F75 is unavailable.");
            bool deviceSetting = field is Field.Sleep or Field.Side or Field.Knob or Field.OS or Field.WinLock;
            if (!deviceSetting && (IsAmbient || ambient != null))
                throw new InvalidOperationException("Select an onboard mode before changing lighting settings.");

            bool resumeAmbient = ambient != null;
            if (resumeAmbient)
            {
                ambient!.Dispose();
                ambient = null;
            }
            try
            {
                if (field == Field.ColorSlot && value < 7 && rgb == null && SlotColor(value).ToArgb() != Presets[value].ToArgb())
                    rgb = Presets[value]; // a previous custom color replaced this preset
                config = new Settings(transport.Change(field, value, effect, rgb));
                if (rgb.HasValue) palette = transport.ReadPalette();
                if (transport.PassiveStatus is { } status) Report(status);
            }
            finally
            {
                if (resumeAmbient)
                {
                    UpdateAmbient();
                    ambient?.Refresh();
                }
            }
        }
    }

    public void SetAmbient(AmbientStyle style, int level, AuraSpeed responsiveness)
    {
        lock (state)
        {
            if (disposed) return;
            if (!PeripheralsProvider.IsKeyboardAuraSync)
            {
                manualAmbient = style;
                AppConfig.Set("aula_ambient", (int)style);
            }
            if (style != AmbientStyle.Off)
            {
                syncStyle = style;
                AppConfig.Set("aula_ambient_sync_style", (int)style);
            }
            brightness = Math.Clamp(level, 0, 9);
            AppConfig.Set("aula_ambient_brightness", brightness);
            AppConfig.Set("aula_ambient_speed", (int)responsiveness);
            if (speed != responsiveness)
            {
                speed = responsiveness;
                ambient?.Dispose();
                ambient = null;
            }
            UpdateAmbient();
            ambient?.Refresh();
        }
    }

    public void UpdateAmbient()
    {
        lock (state)
        {
            if (disposed) return;
            if (Aura.AmbientPaused)
            {
                paused = true;
                CloseSession();
                return;
            }
            if (paused)
            {
                paused = false;
                Task.Run(() => Refresh(true));
                return;
            }
            AmbientStyle style = ActiveAmbient;
            if (style == AmbientStyle.Off || brightness == 0 || !IsDeviceReady || transport == null)
            {
                ambient?.Dispose();
                ambient = null;
                return;
            }
            int zones = style switch
            {
                AmbientStyle.PerKey80 => AmbientSampler.PerKey80Zones,
                AmbientStyle.PerKey => AmbientSampler.PerKeyZones,
                _ => 1,
            };
            if (ambient != null && ambient.Zones != zones)
            {
                ambient.Dispose();
                ambient = null;
            }
            ambient ??= new AmbientEngine(speed, 0, false, zones, Active, WriteFrame, primary: true);
        }
    }

    private bool IsIdle()
    {
        int units = config?.Sleep ?? 6;
        return units != 0 && NativeMethods.GetIdleTime().TotalSeconds >= Math.Max(60, units * 30);
    }

    private bool Active() => !Aura.AmbientPaused && IsAmbient && brightness > 0 && !IsIdle();

    private void WriteFrame(Color[] colors, bool init)
    {
        if (!Active()) return;
        int level = brightness;
        int gapMs = speed switch { AuraSpeed.Fast => 7, AuraSpeed.Slow => 11, _ => 9 };
        bool? sent;
        if (colors.Length == AmbientSampler.PerKey80Zones)
        {
            Span<byte> payload = stackalloc byte[PerKeyBudget];
            int length = EncodePerKey80(colors, level, payload);
            sent = transport?.TryStreamZones(payload[..length], gapMs);
        }
        else if (colors.Length == AmbientSampler.PerKeyZones)
        {
            Span<byte> payload = stackalloc byte[140];
            int length = 0;
            for (int z = 0; z < PerKeyZones.Length; z++)
            {
                Color c = colors[z];
                byte r = (byte)(c.R * level / 9);
                byte g = (byte)(c.G * level / 9);
                byte b = (byte)(c.B * level / 9);
                if ((r | g | b) == 0) continue;
                byte[] keys = PerKeyZones[z];
                payload[length++] = r;
                payload[length++] = g;
                payload[length++] = b;
                payload[length++] = (byte)keys.Length;
                keys.CopyTo(payload[length..]);
                length += keys.Length;
            }
            if (length == 0)
            {
                payload[0] = 0; payload[1] = 0; payload[2] = 0; payload[3] = 1; payload[4] = 0;
                length = 5;
            }
            sent = transport?.TryStreamZones(payload[..length], gapMs);
        }
        else
        {
            var c = colors[0];
            sent = transport?.TryStream(Color.FromArgb(c.R * level / 9, c.G * level / 9, c.B * level / 9));
        }
        if (sent == false)
            ambient?.Refresh(); // retry on the next writer tick if a read owns the handle
    }

    // At most 11 wireless chunks. With 130 ms between frames this stays below 90 chunks/s.
    private const int PerKeyBudget = 11 * 14;
    private static int EncodePerKey80(Color[] colors, int level, Span<byte> payload)
    {
        Span<int> scaled = stackalloc int[PerKey80Leds.Length];
        var lit = new List<int>(PerKey80Leds.Length);
        for (int i = 0; i < PerKey80Leds.Length; i++)
        {
            Color c = colors[i];
            int r = c.R * level / 9;
            int g = c.G * level / 9;
            int b = c.B * level / 9;
            scaled[i] = (r << 16) | (g << 8) | b;
            if ((r | g | b) > 2) lit.Add(i);
        }
        if (lit.Count == 0)
        {
            payload[0] = 0; payload[1] = 0; payload[2] = 0; payload[3] = 1; payload[4] = 0;
            return 5;
        }

        int budget = Math.Min(payload.Length, PerKeyBudget);
        int maxGroups = Math.Max(1, (budget - lit.Count) / 4);
        var boxes = new List<List<int>>(maxGroups) { lit };

        while (boxes.Count < maxGroups)
        {
            int bestIdx = -1, bestSpread = 12, bestChan = 0;
            for (int b = 0; b < boxes.Count; b++)
            {
                var box = boxes[b];
                if (box.Count < 2) continue;
                int minR = 255, maxR = 0, minG = 255, maxG = 0, minB = 255, maxB = 0;
                foreach (int k in box)
                {
                    int rgb = scaled[k];
                    int r = (rgb >> 16) & 255, g = (rgb >> 8) & 255, bl = rgb & 255;
                    if (r < minR) minR = r; if (r > maxR) maxR = r;
                    if (g < minG) minG = g; if (g > maxG) maxG = g;
                    if (bl < minB) minB = bl; if (bl > maxB) maxB = bl;
                }
                int sr = maxR - minR, sg = maxG - minG, sb = maxB - minB;
                int spread = sr, chan = 0;
                if (sg > spread) { spread = sg; chan = 1; }
                if (sb > spread) { spread = sb; chan = 2; }
                if (spread > bestSpread) { bestSpread = spread; bestIdx = b; bestChan = chan; }
            }
            if (bestIdx < 0) break;

            var target = boxes[bestIdx];
            var keysForSort = new (int Key, byte Val)[target.Count];
            int shift = bestChan == 0 ? 16 : bestChan == 1 ? 8 : 0;
            for (int j = 0; j < target.Count; j++)
            {
                int k = target[j];
                keysForSort[j] = (k, (byte)((scaled[k] >> shift) & 255));
            }
            Array.Sort(keysForSort, static (a, b) => a.Val.CompareTo(b.Val));
            int mid = keysForSort.Length / 2;
            var left = new List<int>(mid);
            var right = new List<int>(keysForSort.Length - mid);
            for (int j = 0; j < mid; j++) left.Add(keysForSort[j].Key);
            for (int j = mid; j < keysForSort.Length; j++) right.Add(keysForSort[j].Key);
            boxes[bestIdx] = left;
            boxes.Add(right);
        }

        int pos = 0;
        foreach (var box in boxes)
        {
            if (box.Count == 0 || pos + 4 + box.Count > budget) continue;
            int sr = 0, sg = 0, sb = 0;
            foreach (int k in box)
            {
                int rgb = scaled[k];
                sr += (rgb >> 16) & 255;
                sg += (rgb >> 8) & 255;
                sb += rgb & 255;
            }
            payload[pos++] = (byte)(sr / box.Count);
            payload[pos++] = (byte)(sg / box.Count);
            payload[pos++] = (byte)(sb / box.Count);
            payload[pos++] = (byte)box.Count;
            foreach (int k in box) payload[pos++] = PerKey80Leds[k];
        }
        if (pos == 0)
        {
            payload[0] = 0; payload[1] = 0; payload[2] = 0; payload[3] = 1; payload[4] = 0;
            return 5;
        }
        return pos;
    }
}
