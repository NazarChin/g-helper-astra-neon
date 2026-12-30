using X3 = GHelper.Peripherals.Mouse.AttackSharkX3Transport;

namespace GHelper.Peripherals.Mouse.Models;

internal sealed class AttackSharkX3(X3.DevicePaths paths)
    : AsusMouse(X3.Vendor, paths.Product, paths.Config, paths.Product == X3.Wireless)
{
    private readonly object state = new();
    private X3? transport;
    private bool disposed;
    internal X3.DevicePaths Paths => paths;
    internal bool HasLiveBattery { get; private set; }
    internal bool Sleeping => Wireless && HasLiveBattery && !IsDeviceReady;
    internal string BatteryText => !Wireless ? "Wired" : Sleeping ? "Asleep"
        : Battery > 0 ? $"{Battery}%" : "Waiting...";
    internal string BatteryTip => $"{GetDisplayName()} — {BatteryText}" +
        (Wireless ? HasLiveBattery || Battery < 0 ? " (2.4G)" : " (2.4G, last known)" : " (USB)");
    internal X3.Snapshot? Configuration { get; private set; }
    internal string Status { get; private set; } = "Click to refresh";
    internal bool Busy { get; private set; }
    internal event EventHandler? SettingsChanged;

    public override string GetDisplayName() => "Attack Shark X3";
    public override bool HasBattery() => true;
    public override bool HasRGB() => false;
    public override bool HasProfiles() => false;
    public override bool HasButtonBindings() => false;
    public override bool CanExport() => false;
    public override int ProfileCount() => 0;
    public override int DPIProfileCount() => 6;
    public override PollingRate[] SupportedPollingrates() =>
        [PollingRate.PR125Hz, PollingRate.PR250Hz, PollingRate.PR500Hz, PollingRate.PR1000Hz];
    public override LightingZone[] SupportedLightingZones() => [];

    // No ASUS provider, polling, profile listener or command path on this receiver.
    // Never touch the 0xA0 mailbox in the background — battery is read passively via COL03.
    protected override byte[]? WriteForResponse(byte[] packet, int matchLength = 3) => null;
    public override void ReadBattery() { }
    public override void SynchronizeDevice() { }

    public override void SetProvider()
    {
        lock (state)
        {
            if (disposed || transport != null) return;
            Battery = AppConfig.Get("x3_last_battery", -1);
            Charging = !Wireless;
            SetDeviceReady(!Wireless);
            transport = new X3(paths, Report);
        }
    }

    private void Report(bool awake, int percent)
    {
        lock (state)
        {
            if (disposed) return;
            HasLiveBattery = true;
            if (Battery != percent)
            {
                Battery = percent;
                AppConfig.Set("x3_last_battery", percent);
            }
            SetDeviceReady(!Wireless || awake);
            NotifyBatteryUpdated();
        }
    }

    internal void Refresh() => Run(null, null);
    internal void Apply(X3.Snapshot baseline, X3.Settings edits) => Run(baseline, edits);

    private void Run(X3.Snapshot? baseline, X3.Settings? edits)
    {
        lock (state)
        {
            if (disposed || Busy || transport == null) return;
            Busy = true;
            Status = edits == null ? "Reading settings..." : "Applying and verifying settings...";
            SettingsChanged?.Invoke(this, EventArgs.Empty);
            Task.Run(() =>
            {
                X3.Snapshot? read = null;
                string result;
                try
                {
                    read = edits == null ? transport.ReadSnapshot() : transport.ApplyBurst(baseline!, edits);
                    result = edits == null ? "Click to refresh" : "Verified. Click to refresh";
                }
                catch (Exception ex)
                {
                    Logger.WriteLine($"Attack Shark X3: {ex.Message}");
                    result = edits == null ? "Read failed. Wake mouse and refresh." : "Apply unverified. Refresh to check.";
                    if (ex is InvalidDataException) result = ex.Message;
                }
                lock (state)
                {
                    if (disposed) return;
                    Busy = false;
                    Configuration = read;
                    if (read != null && !HasLiveBattery) SetDeviceReady(true);
                    Status = result;
                    SettingsChanged?.Invoke(this, EventArgs.Empty);
                }
            });
        }
    }

    internal void Detach() => OnDisconnect();

    public override void Dispose()
    {
        lock (state)
        {
            if (disposed) return;
            disposed = true;
        }
        transport?.Dispose();
        base.Dispose();
    }
}
