using System;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace VRMR.App.Controls
{
    /// <summary>
    ///     What a level meter shows, per channel, with OBS's ballistics: the magnitude (RMS) integrated over 300 ms, the
    ///     peak falling 20 dB in 0.85 s, and the highest peak held for 2 s. Levels are in dBFS from <see cref="Floor" />.
    /// </summary>
    public sealed class LevelMeterModel
    {
        public const double Floor = -60, YellowFrom = -20, RedFrom = -9;
        const double Integration = 0.3, PeakFall = 20 / 0.85, Hold = 2;

        readonly double[] _heldFor = new double[2];
        readonly double[] _power = new double[2];

        /// <summary>The magnitude, the falling peak and the held peak of the left (0) and right (1) channel, in dB.</summary>
        public double[] Magnitude { get; } = { Floor, Floor };

        public double[] Peak { get; } = { Floor, Floor };
        public double[] Held { get; } = { Floor, Floor };

        /// <summary>The levels changed.</summary>
        public event Action Changed;

        /// <summary>Takes in a reading covering the last <paramref name="dt" /> seconds; no frames is silence.</summary>
        public void Update(SoundLevel level, double dt)
        {
            Channel(0, level.Frames > 0 ? level.PeakLeft : 0, level.Frames > 0 ? level.RmsLeft : 0, dt);
            Channel(1, level.Frames > 0 ? level.PeakRight : 0, level.Frames > 0 ? level.RmsRight : 0, dt);
            Changed?.Invoke();
        }

        /// <summary>Back to silence.</summary>
        public void Reset()
        {
            for (int c = 0; c < 2; c++)
            {
                _power[c] = 0;
                _heldFor[c] = 0;
                Magnitude[c] = Peak[c] = Held[c] = Floor;
            }

            Changed?.Invoke();
        }

        /// <summary>A linear level in dB, no lower than <see cref="Floor" />.</summary>
        public static double ToDb(double level)
        {
            return level > 0 ? Math.Max(Floor, 20 * Math.Log10(level)) : Floor;
        }

        void Channel(int c, double peak, double rms, double dt)
        {
            _power[c] += (rms * rms - _power[c]) * (1 - Math.Exp(-dt / Integration));
            Magnitude[c] = ToDb(Math.Sqrt(_power[c]));
            double now = ToDb(peak);
            Peak[c] = Math.Max(now, Peak[c] - PeakFall * dt);
            _heldFor[c] += dt;
            if (now >= Held[c] || _heldFor[c] > Hold)
            {
                Held[c] = Math.Max(now, Peak[c]);
                if (now >= Held[c]) _heldFor[c] = 0;
            }
        }
    }

    /// <summary>
    ///     A stereo level meter in OBS's colours: green below -20 dB, yellow to -9 dB, red above. Each channel shows its
    ///     magnitude solid, its peak lighter, and a tick at its held peak; a dB scale runs underneath.
    /// </summary>
    public sealed class LevelMeter : Control
    {
        const double Bar = 4, Gap = 2, ScaleTop = 2 * Bar + Gap + 2;

        public static readonly StyledProperty<LevelMeterModel> ModelProperty =
            AvaloniaProperty.Register<LevelMeter, LevelMeterModel>(nameof(Model));

        static readonly Typeface Face = new("Inter");
        static readonly double[] Labels = { -60, -40, -20, -9, 0 };
        readonly ThemeBrushes _brushes;

        static LevelMeter()
        {
            ModelProperty.Changed.AddClassHandler<LevelMeter>((m, e) =>
            {
                if (e.OldValue is LevelMeterModel old) old.Changed -= m.InvalidateVisual;
                if (e.NewValue is LevelMeterModel now) now.Changed += m.InvalidateVisual;
                m.InvalidateVisual();
            });
        }

        public LevelMeter()
        {
            _brushes = new ThemeBrushes(this);
            Height = ScaleTop + 11;
            IsHitTestVisible = false;
        }

        public LevelMeterModel Model { get => GetValue(ModelProperty); set => SetValue(ModelProperty, value); }

        double X(double db)
        {
            return Math.Clamp((db - LevelMeterModel.Floor) / -LevelMeterModel.Floor, 0, 1) * Bounds.Width;
        }

        static string Zone(double db)
        {
            return db >= LevelMeterModel.RedFrom ? "RecordBrush" :
                db >= LevelMeterModel.YellowFrom ? "WarningBrush" : "SuccessBrush";
        }

        /// <summary>Fills from the bottom of the scale to <paramref name="db" /> in the zone colours.</summary>
        void Fill(DrawingContext c, double y, double db, double opacity)
        {
            double[] edges = { LevelMeterModel.Floor, LevelMeterModel.YellowFrom, LevelMeterModel.RedFrom, 0 };
            for (int i = 0; i < 3 && db > edges[i]; i++)
            {
                double x0 = X(edges[i]), x1 = X(Math.Min(db, edges[i + 1]));
                c.FillRectangle(_brushes.Faded(Zone(edges[i]), opacity), new Rect(x0, y, Math.Max(0, x1 - x0), Bar));
            }
        }

        public override void Render(DrawingContext c)
        {
            var m = Model;
            for (int ch = 0; ch < 2; ch++)
            {
                double y = ch * (Bar + Gap);
                Fill(c, y, 0, 0.18);
                if (m == null) continue;
                Fill(c, y, m.Peak[ch], 0.55);
                Fill(c, y, m.Magnitude[ch], 1);
                if (m.Held[ch] > LevelMeterModel.Floor)
                {
                    double x = Math.Min(Bounds.Width - 2, X(m.Held[ch]));
                    c.FillRectangle(_brushes[Zone(m.Held[ch])], new Rect(x, y, 2, Bar));
                }
            }

            var faint = _brushes["TextFaintBrush"];
            foreach (double db in Labels)
            {
                var text = new FormattedText(db.ToString("0", CultureInfo.InvariantCulture),
                    CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Face, 9, faint);
                double x = X(db);
                c.FillRectangle(faint, new Rect(Math.Min(Bounds.Width - 1, x), ScaleTop - 2, 1, 2));
                c.DrawText(text, new Point(Math.Clamp(x - text.Width / 2, 0, Bounds.Width - text.Width), ScaleTop));
            }
        }
    }
}
