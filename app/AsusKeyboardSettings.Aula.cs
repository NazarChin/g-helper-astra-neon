using GHelper.Peripherals;
using GHelper.Peripherals.Keyboard.Models;
using GHelper.UI;
using GHelper.USB;
using Field = GHelper.Peripherals.Keyboard.AulaF75Transport.Field;

namespace GHelper;

public partial class AsusKeyboardSettings
{
    private RComboBox aulaColor, aulaSide, aulaKnob, aulaOS;
    private CheckBox aulaLock;
    private Panel aulaHeading;
    private Label aulaStatus, aulaLevel;
    private readonly List<(Label Label, RComboBox Box)> aulaRows = [];

    private void SetupAula(AulaF75 aula)
    {
        RComboBox Combo(string? title, params string[] choices)
        {
            var box = new RComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
            box.Items.AddRange(choices);
            Controls.Add(box);
            if (title != null)
            {
                var label = new Label { Text = title, TextAlign = ContentAlignment.MiddleLeft };
                Controls.Add(label);
                aulaRows.Add((label, box));
            }
            return box;
        }

        BuildTopRow();
        labelEnergy.Text = Properties.Strings.EnergySettings;
        labelAutoPowerOff.Text = "Wireless sleep timer";
        checkBoxSyncAura.Text = "Sync with Aura";
        keyToolTip.SetToolTip(checkBoxSyncAura, "Follow laptop Ambient mode using the primary screen. Otherwise use onboard lighting.");
        sliderBrightness.Max = 9;
        sliderBrightness.Value = 0;
        foreach (var name in AulaF75.Effects.Values) comboBoxLightingMode.Items.Add(name);
        comboBoxLightingMode.Items.Add("Ambient (Primary Screen)");
        comboBoxLightingMode.Items.Add("Ambient 15 Zones (5×3)");
        comboBoxLightingMode.Items.Add("Ambient 80-Key (Per-Key Smart)");
        foreach (int step in AulaF75.SleepSteps)
            comboBoxAutoPowerOff.Items.Add(step == 0 ? Properties.Strings.Never : $"{step / 2.0:g} min");

        aulaColor = Combo(null, "Red", "Green", "Blue", "Yellow", "Purple", "Cyan", "White", "Multicolor", "Custom RGB");
        aulaSide = Combo("Side LED", "Off", "Fill", "Breathing", "Static");
        aulaKnob = Combo("Knob mode", "Media", "Lighting");
        aulaOS = Combo("OS mode", "Windows", "Android", "macOS");
        aulaLock = new CheckBox { Text = "Win key lock", AutoSize = true };
        aulaStatus = new Label { Text = "Reading keyboard...", TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true };
        aulaHeading = new Panel { Name = "panelAulaHeader" };
        aulaHeading.Controls.Add(new Label
        {
            Text = "Aula F75", Font = labelEnergy.Font, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft
        });
        labelBatteryState.Left -= labelBatteryState.Width / 2;
        labelBatteryState.Width += labelBatteryState.Width / 2;
        aulaLevel = new Label { TextAlign = ContentAlignment.MiddleRight };
        panelLightingHeader.Controls.Add(aulaLevel);
        Controls.AddRange([aulaStatus, aulaHeading, aulaLock]);
        buttonLightingColor.Text = "RGB";
        buttonLightingColor2.Visible = buttonLightingColor3.Visible = false;
        LayoutSections();
        InitTheme(true);
        VisualizeBatteryState();
        aula.BatteryUpdated += Keyboard_BatteryUpdated;
        aula.Disconnect += Keyboard_Disconnect;
        Shown += AsusKeyboardSettings_Shown;
        Shown += async (_, _) => await RunAula(aula, () => aula.Refresh(true, settings: true));
        FormClosing += AsusKeyboardSettings_FormClosing;

        // SelectionChangeCommitted is never raised when populating live values.
        comboBoxLightingMode.SelectionChangeCommitted += async (_, _) =>
        {
            int index = comboBoxLightingMode.SelectedIndex;
            if (index < 0) return;
            await RunAula(aula, () =>
            {
                if (PeripheralsProvider.IsKeyboardAuraSync)
                    PeripheralsProvider.SetKeyboardAuraSync(false);
                var style = index == AulaF75.Effects.Count ? AulaF75.AmbientStyle.SingleZone
                    : index == AulaF75.Effects.Count + 1 ? AulaF75.AmbientStyle.PerKey
                    : index == AulaF75.Effects.Count + 2 ? AulaF75.AmbientStyle.PerKey80
                    : AulaF75.AmbientStyle.Off;
                aula.SetAmbient(style, aula.AmbientBrightness, aula.AmbientSpeed);
                if (style != AulaF75.AmbientStyle.Off) return;
                byte effect = AulaF75.Effects.Keys.ElementAt(index);
                if (effect != aula.Configuration?.Effect) aula.Change(Field.Effect, effect, effect);
            });
        };
        checkBoxSyncAura.Click += async (_, _) =>
        {
            bool sync = checkBoxSyncAura.Checked;
            await RunAula(aula, () =>
            {
                PeripheralsProvider.SetKeyboardAuraSync(sync);
                if (sync) PeripheralsProvider.SyncKeyboardsWithAura();
            });
        };
        sliderBrightness.ValueChanged += (_, _) => aulaLevel.Text = $"{sliderBrightness.Value}/9";
        sliderBrightness.MouseUp += (_, _) => AdjustAula(aula, Field.Brightness, sliderBrightness.Value);
        sliderBrightness.KeyUp += (_, _) => AdjustAula(aula, Field.Brightness, sliderBrightness.Value);
        comboBoxAnimationSpeed.SelectionChangeCommitted += (_, _) => AdjustAula(aula, Field.Speed, comboBoxAnimationSpeed.SelectedIndex);
        comboBoxAutoPowerOff.SelectionChangeCommitted += (_, _) => AdjustAula(aula, Field.Sleep, AulaF75.SleepSteps[comboBoxAutoPowerOff.SelectedIndex]);
        aulaSide.SelectionChangeCommitted += (_, _) => AdjustAula(aula, Field.Side, aulaSide.SelectedIndex);
        aulaKnob.SelectionChangeCommitted += (_, _) => AdjustAula(aula, Field.Knob, aulaKnob.SelectedIndex);
        aulaOS.SelectionChangeCommitted += (_, _) => AdjustAula(aula, Field.OS, aulaOS.SelectedIndex);
        aulaLock.Click += (_, _) => AdjustAula(aula, Field.WinLock, aulaLock.Checked ? 1 : 0);
        aulaColor.SelectionChangeCommitted += (_, _) =>
        {
            if (aulaColor.SelectedIndex == 8) PickAulaColor(aula);
            else AdjustAula(aula, Field.ColorSlot, aulaColor.SelectedIndex);
        };
        buttonLightingColor.Click += (_, _) => PickAulaColor(aula);
        aulaStatus.Click += async (_, _) =>
        {
            if (!loadingSettings) await RunAula(aula, () => aula.Refresh(true, settings: true));
        };
        aulaStatus.Cursor = Cursors.Hand;
        keyToolTip.SetToolTip(aulaStatus, "Click to refresh the keyboard");
        ShowAula(aula);
    }

    private int LayoutAula(int top, int gap)
    {
        int left = labelLightingMode.Left, right = comboBoxLightingMode.Left;
        int height = comboBoxLightingMode.Height;
        int width = comboBoxLightingMode.Width;
        aulaStatus.SetBounds(left, labelBatteryState.Top, labelBatteryState.Left - 2 * left, labelBatteryState.Height);
        aulaLevel.SetBounds(sliderBrightness.Left - height * 2, 0, height * 2, sliderBrightness.Height);
        int swatch = width / 3;
        aulaColor.SetBounds(right, buttonLightingColor.Top, width - swatch - gap / 2, height);
        buttonLightingColor.SetBounds(right + width - swatch, aulaColor.Top, swatch, height);
        aulaHeading.SetBounds(panelEnergyHeader.Left, top, panelEnergyHeader.Width, panelEnergyHeader.Height);
        aulaHeading.Padding = new Padding(left - panelEnergyHeader.Left, 0, 0, 0);
        top = aulaHeading.Bottom + gap;
        foreach (var (label, box) in aulaRows)
        {
            label.SetBounds(left, top, right - left, height);
            box.SetBounds(right, top, width, height);
            top = box.Bottom + gap / 2;
        }
        aulaLock.Location = new Point(left, top + gap / 2);
        return aulaLock.Bottom + gap;
    }

    private void PickAulaColor(AulaF75 aula)
    {
        using var picker = new RColorPicker(buttonLightingColor.SwatchColor ?? Color.Red);
        if (picker.ShowDialog(this) != DialogResult.OK) { ShowAula(aula); return; }
        int preset = Array.FindIndex(AulaF75.Presets, c => c.ToArgb() == picker.Color.ToArgb());
        if (preset >= 0) AdjustAula(aula, Field.ColorSlot, preset);
        else AdjustAula(aula, Field.ColorSlot, 0, picker.Color);
    }

    private async void AdjustAula(AulaF75 aula, Field field, int value, Color? rgb = null)
    {
        if (loadingSettings || aula.Configuration is not { } config || value < 0) return;
        bool live = aula.IsAmbient;
        if (rgb == null && field switch
        {
            Field.Brightness => !live && value == config.Brightness,
            Field.Speed => !live && value == config.Speed,
            Field.Sleep => value == config.Sleep,
            Field.Side => value == config.Side,
            Field.Knob => value == config.Knob,
            Field.OS => value == config.OS,
            _ => false
        }) return;
        await RunAula(aula, () =>
        {
            if (live && field is Field.Brightness or Field.Speed)
                aula.SetAmbient(aula.ActiveAmbient, field == Field.Brightness ? value : aula.AmbientBrightness,
                    field == Field.Speed ? (AuraSpeed)value : aula.AmbientSpeed);
            else aula.Change(field, value, config.Effect, rgb);
        });
    }

    private async Task RunAula(AulaF75 aula, Action operation)
    {
        loadingSettings = true;
        Enabled = false;
        try { await Task.Run(operation); }
        catch (Exception ex)
        {
            Logger.WriteLine($"Aula F75: {ex.Message}");
            await Task.Run(() => aula.Refresh(true, settings: true));
            if (!IsDisposed) MessageBox.Show(this, ex.Message, "Aula F75", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            if (!IsDisposed)
            {
                Enabled = true;
                loadingSettings = false;
                ShowAula(aula);
            }
        }
    }

    private void ShowAula(AulaF75 aula)
    {
        static void SelectItem(ComboBox box, int index) => box.SelectedIndex = index < box.Items.Count ? index : -1;

        var c = aula.Configuration;
        bool ready = aula.IsDeviceReady && c != null && !loadingSettings;
        var ambientStyle = aula.ActiveAmbient;
        bool live = ambientStyle != AulaF75.AmbientStyle.Off;
        bool onboard = ready && !live;
        bool effect = onboard && c!.Effect > 0 && AulaF75.Effects.ContainsKey(c.Effect);
        checkBoxSyncAura.Checked = PeripheralsProvider.IsKeyboardAuraSync;
        checkBoxSyncAura.Enabled = ready;
        comboBoxLightingMode.Enabled = ready;
        sliderBrightness.Enabled = ready && (live || effect);
        comboBoxAnimationSpeed.Enabled = ready && (live || (effect && c!.Effect is not (1 or 32)));
        comboBoxAutoPowerOff.Enabled = aulaSide.Enabled = aulaKnob.Enabled = aulaOS.Enabled = aulaLock.Enabled = ready;
        aulaColor.Visible = buttonLightingColor.Visible = effect && c!.HasColor;
        if (loadingSettings) return;
        aulaStatus.Text = !ready ? "Asleep - click to retry"
            : ambientStyle == AulaF75.AmbientStyle.PerKey80 ? "Ambient 80-Key Per-Key (Primary) - click to refresh"
            : ambientStyle == AulaF75.AmbientStyle.PerKey ? "Ambient 15 Zones (Primary) - click to refresh"
            : live ? "Ambient (Primary screen) - click to refresh"
            : "Onboard settings - click to refresh";
        if (!ready) return;
        comboBoxLightingMode.SelectedIndex = ambientStyle switch
        {
            AulaF75.AmbientStyle.SingleZone => AulaF75.Effects.Count,
            AulaF75.AmbientStyle.PerKey => AulaF75.Effects.Count + 1,
            AulaF75.AmbientStyle.PerKey80 => AulaF75.Effects.Count + 2,
            _ => AulaF75.Effects.Keys.ToList().IndexOf(c!.Effect)
        };
        comboBoxAnimationSpeed.Items.Clear();
        comboBoxAnimationSpeed.Items.AddRange(live ? ["Slow", "Normal", "Fast"] : ["Slowest", "Slow", "Normal", "Fast", "Fastest"]);
        SelectItem(comboBoxAnimationSpeed, live ? (int)aula.AmbientSpeed : c.Speed);
        sliderBrightness.Value = live ? aula.AmbientBrightness : Math.Min(9, c.Brightness);
        aulaLevel.Text = $"{sliderBrightness.Value}/9";
        SelectItem(comboBoxAutoPowerOff, Array.IndexOf(AulaF75.SleepSteps, c.Sleep));
        SelectItem(aulaSide, c.Side);
        SelectItem(aulaKnob, c.Knob);
        SelectItem(aulaOS, c.OS);
        aulaLock.Checked = c.Locked;
        var color = aula.SlotColor(c.ColorSlot);
        buttonLightingColor.SwatchColor = color;
        SelectItem(aulaColor, c.ColorSlot < 7 && color.ToArgb() != AulaF75.Presets[c.ColorSlot].ToArgb() ? 8 : c.ColorSlot);
    }
}
