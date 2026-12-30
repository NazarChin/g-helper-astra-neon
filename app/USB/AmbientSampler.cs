using GHelper.Helpers;
using System.Numerics;

namespace GHelper.USB;

internal sealed class AmbientSampler(bool needSingle = true, bool needStrix = false, bool needPerKey = false, bool needPerKey80 = false)
{
    public const int PerKeyCols = 5, PerKeyRows = 3, PerKeyZones = PerKeyCols * PerKeyRows;
    public const int PerKey80Zones = 80;
    private int previousHue = -1;

    // Normalized (u0, v0, u1, v1) physical coordinates of all 80 AULA F75 keys (matches AulaF75.PerKey80Leds).
    private static readonly (float U0, float V0, float U1, float V1)[] Aula80Bounds = BuildAula80Bounds();

    private static (float, float, float, float)[] BuildAula80Bounds()
    {
        ReadOnlySpan<(int X1, int Y1, int X2, int Y2)> raw =
        [
            (30,30,55,57),(107,30,132,57),(144,30,169,57),(183,30,208,57),(222,30,247,57),(269,30,294,57),(305,30,330,57),(343,30,368,57),(388,30,413,57),(439,30,464,57),(477,30,502,57),(516,30,541,57),(555,30,580,57),
            (31,81,56,108),(70,81,95,108),(108,81,133,108),(147,81,172,108),(184,81,209,108),(223,81,248,108),(262,81,287,108),(300,81,325,108),(338,81,363,108),(377,81,402,108),(416,81,441,108),(453,81,478,108),(491,81,516,108),(531,81,591,108),(604,81,629,108),
            (34,120,78,147),(89,119,114,146),(127,119,152,146),(165,119,190,146),(204,119,229,146),(242,119,267,146),(280,119,305,146),(318,119,343,146),(356,119,381,146),(395,119,420,146),(433,119,458,146),(471,119,496,146),(509,119,534,146),(549,119,593,146),(605,120,630,147),
            (33,158,85,185),(98,158,123,185),(136,158,161,185),(174,158,199,185),(213,158,238,185),(252,158,277,185),(290,158,315,185),(327,158,352,185),(366,158,391,185),(405,158,430,185),(443,158,468,185),(481,158,506,185),(521,158,591,185),(604,159,629,186),
            (33,195,105,222),(116,195,141,222),(155,195,180,222),(193,195,218,222),(232,195,257,222),(270,195,295,222),(309,195,334,222),(347,195,372,222),(384,195,409,222),(424,195,449,222),(463,195,488,222),(502,195,558,222),(567,195,592,222),(605,195,630,222),
            (34,234,69,261),(79,234,114,261),(122,234,157,261),(174,234,400,261),(414,234,449,261),(463,234,497,261),(529,234,554,261),(568,234,593,261),(605,234,630,261),
        ];
        const float minX = 30f, spanX = 600f, minY = 30f, spanY = 231f;
        var res = new (float, float, float, float)[raw.Length];
        for (int i = 0; i < raw.Length; i++)
        {
            var r = raw[i];
            res[i] = (
                Math.Clamp((r.X1 - minX) / spanX, 0f, 1f),
                Math.Clamp((r.Y1 - minY) / spanY, 0f, 1f),
                Math.Clamp((r.X2 - minX) / spanX, 0f, 1f),
                Math.Clamp((r.Y2 - minY) / spanY, 0f, 1f));
        }
        return res;
    }

    public static Rectangle ContentArea(Screen screen)
    {
        Rectangle area = screen.WorkingArea;
        area.Y += area.Height / 20; // de-emphasize title bars
        area.Height -= area.Height / 20;
        return area;
    }

    private struct Bucket
    {
        public float Weight;
        public Vector3 Sum;

        public void Add(Vector3 rgb, float weight)
        {
            Weight += weight;
            Sum += rgb * weight;
        }
    }

    // Both backends supply a top-down grid. Split chroma between adjacent hue
    // sectors so that tiny shifts across a sector boundary don't change the winner.
    public unsafe void Sample(byte* data, int width, int height, int pitch, bool bgra, Span<Color> colors)
    {
        int offset = 0;
        if (needSingle && offset < colors.Length)
        {
            SampleSingle(data, width, height, pitch, bgra, ref colors[offset]);
            offset += 1;
        }
        if (needStrix && offset + 8 <= colors.Length)
        {
            SampleStrix(data, width, height, pitch, bgra, colors.Slice(offset, 8));
            offset += 8;
        }
        if (needPerKey && offset + PerKeyZones <= colors.Length)
        {
            SampleGrid(data, width, height, pitch, bgra, PerKeyCols, PerKeyRows, colors.Slice(offset, PerKeyZones));
            offset += PerKeyZones;
        }
        if (needPerKey80 && offset + PerKey80Zones <= colors.Length)
        {
            SampleAula80(data, width, height, pitch, bgra, colors.Slice(offset, PerKey80Zones));
            offset += PerKey80Zones;
        }
        if (offset == 0)
        {
            if (colors.Length == 8) SampleStrix(data, width, height, pitch, bgra, colors);
            else if (colors.Length == PerKeyZones) SampleGrid(data, width, height, pitch, bgra, PerKeyCols, PerKeyRows, colors);
            else if (colors.Length == PerKey80Zones) SampleAula80(data, width, height, pitch, bgra, colors);
            else if (colors.Length >= 1) SampleSingle(data, width, height, pitch, bgra, ref colors[0]);
        }
    }

    private static unsafe void SampleStrix(byte* data, int width, int height, int pitch, bool bgra, Span<Color> colors)
    {
        Span<Bucket> bins = stackalloc Bucket[8];
        bins.Clear();
        for (int y = 0; y < height; y++)
        {
            byte* p = data + y * pitch;
            for (int x = 0; x < width; x++, p += 4)
            {
                float r = p[bgra ? 2 : 0], g = p[1], b = p[bgra ? 0 : 2];
                bins[(y * 2 / height) * 4 + x * 4 / width].Add(new Vector3(r, g, b), 1);
            }
        }
        for (int i = 0; i < 8; i++) colors[i] = Saturate(bins[i].Sum / Math.Max(bins[i].Weight, 1));
        // Preserve the existing Strix keyboard and lightbar layout.
        (colors[4], colors[5]) = (colors[5], ColorUtils.GetMidColor(colors[4], colors[5]));
        colors[6] = ColorUtils.GetMidColor(colors[6], colors[7]);
        for (int i = 0; i < 4; i++) colors[i] = Aura.ColorDim(colors[i]);
    }

    private static unsafe void SampleGrid(byte* data, int width, int height, int pitch, bool bgra,
        int cols, int rows, Span<Color> colors)
    {
        int totalZones = cols * rows;
        Span<Bucket> bins = stackalloc Bucket[totalZones];
        Span<float> brightnessSq = stackalloc float[totalZones];
        Span<int> counts = stackalloc int[totalZones];
        bins.Clear();
        brightnessSq.Clear();
        counts.Clear();

        for (int y = 0; y < height; y++)
        {
            int zr = y * rows / height;
            byte* p = data + y * pitch;
            for (int x = 0; x < width; x++, p += 4)
            {
                int z = zr * cols + x * cols / width;
                float r = p[bgra ? 2 : 0], g = p[1], b = p[bgra ? 0 : 2];
                float value = Math.Max(r, Math.Max(g, b));
                float chroma = value - Math.Min(r, Math.Min(g, b));
                brightnessSq[z] += value * value;
                counts[z]++;
                bins[z].Add(new Vector3(r, g, b), 1 + chroma / 20);
            }
        }

        for (int z = 0; z < totalZones; z++)
        {
            if (counts[z] == 0 || bins[z].Weight <= 0) { colors[z] = Color.Black; continue; }
            Vector3 color = bins[z].Sum / bins[z].Weight;
            float level = MathF.Sqrt(brightnessSq[z] / counts[z]);
            float peak = Math.Max(color.X, Math.Max(color.Y, color.Z));
            level *= Math.Clamp((level - 3) / 9, 0, 1);
            colors[z] = Saturate(color * (level / Math.Max(peak, 1)));
        }
    }

    private static unsafe void SampleAula80(byte* data, int width, int height, int pitch, bool bgra, Span<Color> colors)
    {
        for (int i = 0; i < Aula80Bounds.Length; i++)
        {
            var b = Aula80Bounds[i];
            int x0 = Math.Clamp((int)MathF.Floor(b.U0 * width), 0, width - 1);
            int x1 = Math.Clamp((int)MathF.Ceiling(b.U1 * width), x0 + 1, width);
            int y0 = Math.Clamp((int)MathF.Floor(b.V0 * height), 0, height - 1);
            int y1 = Math.Clamp((int)MathF.Ceiling(b.V1 * height), y0 + 1, height);

            Bucket bucket = default;
            float brightSq = 0;
            int cnt = 0;
            for (int y = y0; y < y1; y++)
            {
                byte* row = data + y * pitch;
                for (int x = x0; x < x1; x++)
                {
                    byte* p = row + x * 4;
                    float r = p[bgra ? 2 : 0], g = p[1], bl = p[bgra ? 0 : 2];
                    float value = Math.Max(r, Math.Max(g, bl));
                    float chroma = value - Math.Min(r, Math.Min(g, bl));
                    brightSq += value * value;
                    cnt++;
                    bucket.Add(new Vector3(r, g, bl), 1 + chroma / 20);
                }
            }
            if (cnt == 0 || bucket.Weight <= 0) { colors[i] = Color.Black; continue; }
            Vector3 color = bucket.Sum / bucket.Weight;
            float level = MathF.Sqrt(brightSq / cnt);
            float peak = Math.Max(color.X, Math.Max(color.Y, color.Z));
            level *= Math.Clamp((level - 3) / 9, 0, 1);
            colors[i] = Saturate(color * (level / Math.Max(peak, 1)));
        }
    }

    private unsafe void SampleSingle(byte* data, int width, int height, int pitch, bool bgra, ref Color result)
    {
        Span<Bucket> bins = stackalloc Bucket[6];
        bins.Clear();
        Bucket average = default;
        float brightnessSquared = 0;
        for (int y = 0; y < height; y++)
        {
            byte* p = data + y * pitch;
            for (int x = 0; x < width; x++, p += 4)
            {
                float r = p[bgra ? 2 : 0], g = p[1], b = p[bgra ? 0 : 2];
                Vector3 rgb = new(r, g, b);
                float value = Math.Max(r, Math.Max(g, b));
                float chroma = value - Math.Min(r, Math.Min(g, b));
                brightnessSquared += value * value;
                average.Add(rgb, 1 + chroma / 32);
                if (chroma <= 5) continue;

                float hue = r == value ? (g - b) / chroma :
                    g == value ? 2 + (b - r) / chroma : 4 + (r - g) / chroma;
                if (hue < 0) hue += 6;
                int i = (int)hue;
                float fraction = hue - i;
                float weight = (chroma - 5) * (0.5f + value / 510);
                bins[i].Add(rgb, weight * (1 - fraction));
                bins[(i + 1) % 6].Add(rgb, weight * fraction);
            }
        }

        int winner = 0;
        for (int i = 1; i < 6; i++)
            if (bins[i].Weight > bins[winner].Weight) winner = i;
        if (previousHue >= 0 && bins[previousHue].Weight >= bins[winner].Weight * 0.85f)
            winner = previousHue;
        previousHue = winner;

        Vector3 color = average.Sum / average.Weight;
        Bucket dominant = bins[winner];
        if (dominant.Weight > 0)
        {
            // A strong hue breaks complementary-color ties. Limit the influence of
            // isolated highlights and preserve the scene's overall light level.
            float strength = Math.Min(0.72f, dominant.Weight / (width * height * 38));
            color = Vector3.Lerp(color, dominant.Sum / dominant.Weight, strength);
        }
        float level = MathF.Sqrt(brightnessSquared / (width * height));
        float peak = Math.Max(color.X, Math.Max(color.Y, color.Z));
        // Fade out near black instead of toggling across a hard cutoff.
        level *= Math.Clamp((level - 3) / 9, 0, 1);
        result = Saturate(color * (level / Math.Max(peak, 1)));
    }

    private static Color Saturate(Vector3 rgb)
    {
        float peak = Math.Max(rgb.X, Math.Max(rgb.Y, rgb.Z));
        Vector3 lifted = Vector3.Clamp(rgb * 1.16f - new Vector3(peak * 0.16f), Vector3.Zero, new Vector3(255));
        return Color.FromArgb((int)MathF.Round(lifted.X), (int)MathF.Round(lifted.Y), (int)MathF.Round(lifted.Z));
    }
}
