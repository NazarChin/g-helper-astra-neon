using GHelper.Peripherals.Mouse.Models;
using GHelper.UI;
using X3 = GHelper.Peripherals.Mouse.AttackSharkX3Transport;

namespace GHelper;

public partial class AsusMouseSettings
{
    private readonly CheckBox[] x3Enabled = new CheckBox[6];
    private Panel x3Editor;
    private Label x3Battery, x3Firmware, x3Status;
    private RButton x3Refresh, x3Apply;
    private RComboBox x3Sleep, x3Deep;
    private CheckBox x3Ripple;
    private X3.Snapshot? x3Baseline;
    private X3.Settings? x3Draft;

    private void SetupAttackShark(AttackSharkX3 x3)
    {
        SuspendLayout();
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = MinimizeBox = ShowIcon = ShowInTaskbar = false;
        Text = x3.GetDisplayName();
        ClientSize = new Size(568, 490);

        T Place<T>(Control parent, T control, int x, int y, int width, int height) where T : Control
        {
            control.SetBounds(x, y, width, height);
            parent.Controls.Add(control);
            return control;
        }
        Label Caption(Control parent, string text, int x, int y, int width, int height = 26) =>
            Place(parent, new Label { Text = text, TextAlign = ContentAlignment.MiddleLeft }, x, y, width, height);
        void Header(string text, int y)
        {
            var strip = Place(x3Editor, new Panel { Name = "panelX3Header" }, 0, y, 540, 28);
            var title = Caption(strip, text, 9, 0, 510, 28);
            title.Font = new Font(Font, FontStyle.Bold);
        }
        RComboBox Combo(string name, int x, int y, string[] choices)
        {
            var box = new RComboBox { AccessibleName = name, DropDownStyle = ComboBoxStyle.DropDownList };
            box.Items.AddRange(choices);
            return Place(x3Editor, box, x, y, 126, 24);
        }

        x3Battery = Caption(this, "", 16, 7, 102, 30);
        x3Battery.Font = new Font(Font, FontStyle.Bold);
        x3Firmware = Caption(this, "", 120, 7, 85, 30);
        x3Status = Caption(this, "", 208, 4, 344, 36);
        x3Status.TextAlign = ContentAlignment.MiddleRight;
        x3Status.Cursor = Cursors.Hand;
        x3Status.Click += (_, _) => x3.Refresh();

        x3Editor = Place(this, new Panel(), 14, 44, 540, 388);
        Header("DPI stages", 0);
        for (int i = 0; i < 6; i++)
        {
            int index = i;
            var stage = dpiButtons[i] = Place(x3Editor, new RButton
            {
                Text = $"Stage {i + 1}", AccessibleName = $"DPI stage {i + 1}",
                BorderColor = colorStandard, Padding = new Padding(0, 0, 0, 6)
            }, 90 * i + 2, 36, 86, 54);
            stage.Click += (_, _) => SelectStage(index);
            stage.Paint += (_, e) =>
            {
                if (x3Draft == null) return;
                using var brush = new SolidBrush(x3Draft.Stages[index].Led);
                e.Graphics.FillRectangle(brush, stage.Width / 4, stage.Height * 4 / 5, stage.Width / 2, Math.Max(3, stage.Height / 14));
            };
            var enabled = x3Enabled[i] = Place(x3Editor,
                new CheckBox { Text = "On", AccessibleName = $"Enable stage {i + 1}" }, 90 * i + 21, 91, 62, 24);
            enabled.Click += (_, _) =>
            {
                if (x3Draft == null || index == x3Draft.Active) return;
                x3Draft.Stages[index] = x3Draft.Stages[index] with { Enabled = enabled.Checked };
                stage.Enabled = enabled.Checked;
            };
        }
        Caption(x3Editor, "DPI", 8, 121, 34);
        sliderDPI = Place(x3Editor, new Slider { AccessibleName = "DPI", Min = 50, Max = 26000, Step = 50 }, 45, 121, 279, 26);
        numericUpDownCurrentDPI = Place(x3Editor, new RNumericUpDown
        {
            AccessibleName = "DPI value", Minimum = 50, Maximum = 26000, Increment = 50,
            TextAlign = HorizontalAlignment.Center
        }, 337, 126, 83, 24);
        buttonDPIColor = Place(x3Editor, new RColorButton
        {
            Text = "LED", TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(10, 0, 0, 0)
        }, 434, 118, 104, 32);
        sliderDPI.ValueChanged += (_, _) => SetStageDpi(sliderDPI.Value);
        numericUpDownCurrentDPI.ValueChanged += (_, _) => SetStageDpi((int)numericUpDownCurrentDPI.Value);
        buttonDPIColor.Click += (_, _) =>
        {
            if (x3Draft == null) return;
            int index = x3Draft.Active;
            using var picker = new RColorPicker(x3Draft.Stages[index].Led);
            if (picker.ShowDialog(this) != DialogResult.OK) return;
            x3Draft.Stages[index] = x3Draft.Stages[index] with { Led = picker.Color };
            buttonDPIColor.SwatchColor = picker.Color;
            dpiButtons[index].Invalidate();
        };

        Header("Sensor", 161);
        Caption(x3Editor, "Polling rate", 8, 198, 123);
        comboBoxPollingRate = Combo("Polling rate", 134, 200, ["125 Hz", "250 Hz", "500 Hz", "1000 Hz"]);
        Caption(x3Editor, "Lift-off distance", 279, 198, 125);
        comboBoxLiftOffDistance = Combo("Lift-off distance", 406, 200, ["1 mm", "2 mm"]);
        checkBoxMotionSync = Place(x3Editor, new CheckBox { Text = "Motion Sync" }, 8, 232, 155, 26);
        checkBoxAngleSnapping = Place(x3Editor, new CheckBox { Text = "Angle Snapping" }, 185, 232, 166, 26);
        x3Ripple = Place(x3Editor, new CheckBox { Text = "Ripple Control" }, 375, 232, 157, 26);

        Header("Power and debounce", 268);
        Caption(x3Editor, "Button debounce", 8, 305, 125);
        sliderButtonDebounce = Place(x3Editor, new Slider
        {
            AccessibleName = "Button debounce", Min = 2, Max = 50, Step = 2
        }, 134, 305, 330, 26);
        labelButtonDebounceValue = Caption(x3Editor, "", 470, 305, 62);
        labelButtonDebounceValue.TextAlign = ContentAlignment.MiddleRight;
        sliderButtonDebounce.ValueChanged += (_, _) => labelButtonDebounceValue.Text = $"{sliderButtonDebounce.Value} ms";
        Caption(x3Editor, "Sleep timer", 8, 345, 123);
        x3Sleep = Combo("Sleep timer", 134, 347, Enumerable.Range(1, 60)
            .Select(i => i == 1 ? "30 s" : $"{i / 2.0:g} min").ToArray());
        Caption(x3Editor, "Deep sleep timer", 279, 345, 125);
        x3Deep = Combo("Deep sleep timer", 406, 347, Enumerable.Range(1, 60).Select(i => $"{i} min").ToArray());

        Caption(this, "Select a stage to make it active.", 22, 441, 275, 32);
        x3Refresh = Place(this, new RButton { Text = "Refresh", Secondary = true }, 308, 439, 116, 36);
        x3Apply = Place(this, new RButton { Text = "Apply", Activated = true, BorderColor = colorStandard }, 434, 439, 118, 36);
        x3Refresh.Click += (_, _) => x3.Refresh();
        x3Apply.Click += (_, _) =>
        {
            if (x3Baseline == null || x3Draft == null || x3.Busy || x3.Sleeping) return;
            x3.Apply(x3Baseline, x3Draft with
            {
                Stages = x3Draft.Stages.ToArray(), Hz = 125 << comboBoxPollingRate.SelectedIndex,
                Lod = comboBoxLiftOffDistance.SelectedIndex + 1, MotionSync = checkBoxMotionSync.Checked,
                AngleSnap = checkBoxAngleSnapping.Checked, Ripple = x3Ripple.Checked,
                SleepTicks = x3Sleep.SelectedIndex + 1, DeepMinutes = x3Deep.SelectedIndex + 1,
                DebounceMs = sliderButtonDebounce.Value
            });
            ShowX3(x3);
        };
        ResumeLayout(true);
        InitTheme(true);
        ShowX3(x3);
        x3.SettingsChanged += UpdateX3;
        x3.BatteryUpdated += UpdateX3;
        x3.Disconnect += CloseX3;
        Disposed += (_, _) =>
        {
            x3.SettingsChanged -= UpdateX3;
            x3.BatteryUpdated -= UpdateX3;
            x3.Disconnect -= CloseX3;
        };
        Shown += (_, _) =>
        {
            if (Program.settingsForm is { } main)
            {
                var area = Screen.FromControl(main).WorkingArea;
                Left = Math.Max(area.Left, main.Left - Width - 5);
                Top = Math.Max(area.Top, Math.Min(main.Top, area.Bottom - Height));
            }
            if (x3.Configuration == null || x3.Sleeping) x3.Refresh();
            ShowX3(x3);
        };
    }

    private void UpdateX3(object? sender, EventArgs args)
    {
        if (IsDisposed || !IsHandleCreated) return;
        try { BeginInvoke(() => { if (!IsDisposed) ShowX3((AttackSharkX3)mouse); }); }
        catch (InvalidOperationException) { }
    }

    private void CloseX3(object? sender, EventArgs args)
    {
        if (IsDisposed || !IsHandleCreated) return;
        try { BeginInvoke(Close); } catch (InvalidOperationException) { }
    }

    private void ShowX3(AttackSharkX3 x3)
    {
        x3Battery.Text = x3.BatteryText;
        var snapshot = x3.Configuration;
        x3Firmware.Text = snapshot == null ? "" : $"FW {snapshot.Firmware}";
        x3Status.Text = x3.Status;
        x3Status.Enabled = x3Refresh.Enabled = !x3.Busy;
        x3Editor.Enabled = x3Apply.Enabled = !x3.Busy && !x3.Sleeping && snapshot != null;
        if (ReferenceEquals(snapshot, x3Baseline)) return;
        x3Baseline = snapshot;
        x3Draft = snapshot?.Decode();
        if (x3Draft == null) return;
        SelectStage(x3Draft.Active);
        comboBoxPollingRate.SelectedIndex = Array.IndexOf(new[] { 125, 250, 500, 1000 }, x3Draft.Hz);
        comboBoxLiftOffDistance.SelectedIndex = x3Draft.Lod - 1;
        checkBoxMotionSync.Checked = x3Draft.MotionSync;
        checkBoxAngleSnapping.Checked = x3Draft.AngleSnap;
        x3Ripple.Checked = x3Draft.Ripple;
        x3Sleep.SelectedIndex = x3Draft.SleepTicks - 1;
        x3Deep.SelectedIndex = x3Draft.DeepMinutes - 1;
        sliderButtonDebounce.Value = x3Draft.DebounceMs;
        labelButtonDebounceValue.Text = $"{x3Draft.DebounceMs} ms";
    }

    private void SelectStage(int index)
    {
        if (x3Draft == null) return;
        x3Draft = x3Draft with { Active = index };
        for (int i = 0; i < 6; i++)
        {
            var stage = x3Draft.Stages[i];
            dpiButtons[i].Activated = i == index;
            dpiButtons[i].Enabled = x3Enabled[i].Checked = stage.Enabled;
            x3Enabled[i].Enabled = i != index;
            dpiButtons[i].Text = $"Stage {i + 1}\n{stage.Dpi}";
            dpiButtons[i].Invalidate();
        }
        SetStageDpi(x3Draft.Stages[index].Dpi);
        buttonDPIColor.SwatchColor = x3Draft.Stages[index].Led;
    }

    private void SetStageDpi(int dpi)
    {
        if (x3Draft == null) return;
        dpi = Math.Clamp((dpi + 25) / 50, 1, 520) * 50;
        int index = x3Draft.Active;
        x3Draft.Stages[index] = x3Draft.Stages[index] with { Dpi = dpi };
        sliderDPI.Value = dpi;
        numericUpDownCurrentDPI.Value = dpi;
        dpiButtons[index].Text = $"Stage {index + 1}\n{dpi}";
    }
}
