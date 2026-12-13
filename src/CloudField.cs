using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace ScreenClipper;

/// <summary>
/// Port of the portfolio's cloud-drift.js ambient effect to GDI+.
/// Seeded puff layout per surface; each puff drifts one way, fades at lane
/// edges, bobs, tumbles and scales with depth — same math as the JS version.
/// </summary>
sealed class CloudField
{
    // RGB triples matching cloud-drift.js PALETTES
    private static readonly int[][] Palettes =
    {
        new[] { 64, 138, 113 },  // bg-[#285A48] green
        new[] { 40, 90, 72 },
        new[] { 40, 90, 72 },
        new[] { 30, 70, 58 },
        new[] { 140, 58, 66 },  // bg-[#662222] red
        new[] { 102, 34, 34 },
        new[] { 102, 34, 34 },
        new[] { 90, 28, 30 },
        new[] { 40, 90, 72 },   // bg-[#091413] dark
        new[] { 9, 20, 19 },
        new[] { 30, 60, 50 },
        new[] { 9, 20, 19 },
    };

    private const int SpriteSize = 256;
    private const int AlphaBuckets = 5;

    private sealed class Puff
    {
        public float BaseX, BaseY, Bx, By, Z, Scale, Angle;
        public float Vx, Range, Phase, Freq, Amp, Spin, Opacity, Pos;
        public int Dir, SpriteIndex;
    }

    private readonly List<Puff> _puffs = new();
    private readonly Func<double> _rngNext;
    private readonly int _paletteOffset;
    private int _width, _height;
    private long _lastMs;
    private bool _built;

    // Sprite cache shared across all fields: (paletteSlot, alphaBucket) -> bitmap
    private static readonly Dictionary<(int, int), Bitmap> SpriteCache = new();
    private static readonly object SpriteLock = new();

    public CloudField(int paletteOffset, int seed)
    {
        // deterministic rng (mulberry32 port)
        uint s = (uint)seed;
        _rngNext = () =>
        {
            unchecked
            {
                s |= 0; s += 0x6D2B79F5;
                uint t = s ^ (s >> 15);
                t *= 1u | s;
                t += (t ^ (t >> 7)) * 61u;
                return ((t ^ (t >> 14)) & 0xFFFFFFFFu) / 4294967296.0;
            }
        };
        _paletteOffset = paletteOffset;
    }

    private double Rnd(double min, double max) => min + _rngNext() * (max - min);

    public void EnsureBuilt(int w, int h)
    {
        if (_built && _width == w && _height == h) return;
        _width = w; _height = h;
        _puffs.Clear();
        _built = true;

        bool small = w < 700;
        int cols = small ? 3 : 5;
        int rows = small ? 2 : 3;
        const int perCluster = 8;

        // palette group for this field: 0=green,1=red,2=dark — offset selects group start
        int group = _paletteOffset; // 0,4,8

        for (int r = 0; r < rows; r++)
        for (int c = 0; c < cols; c++)
        {
            float bx = (float)(((c + 0.5) / (double)cols + Rnd(-0.08, 0.08)) * w);
            float by = (float)(((r + 0.5) / (double)rows + Rnd(-0.10, 0.10)) * h);

            for (int j = 0; j < perCluster; j++)
            {
                int colorSlot = group + (int)(_rngNext() * 4); // one of 4 shades in group
                float alpha = (float)Rnd(0.5, 0.8);
                int alphaBucket = Math.Clamp((int)(alpha * AlphaBuckets), 0, AlphaBuckets - 1);

                _puffs.Add(new Puff
                {
                    BaseX = bx, BaseY = by,
                    Bx = (float)Rnd(-1, 1) * 130,
                    By = (float)Rnd(-1, 1) * 80,
                    Z = (float)Rnd(-110, 130),
                    Scale = (float)Rnd(0.6, 1.25),
                    Angle = (float)Rnd(0, 360),
                    Vx = (float)Rnd(0.025, 0.055),
                    Dir = _rngNext() < 0.5 ? 1 : -1,
                    Pos = (float)_rngNext(),
                    Range = (float)Rnd(520, 860),
                    Phase = (float)_rngNext(),
                    Freq = (float)Rnd(0.1, 0.28),
                    Amp = (float)Rnd(14, 34),
                    Spin = (float)(Rnd(0.08, 0.25) * (_rngNext() < 0.5 ? 1 : -1)),
                    Opacity = (float)Rnd(0.8, 1.0),
                    SpriteIndex = colorSlot * AlphaBuckets + alphaBucket,
                });
            }
        }
        _lastMs = 0;
    }

    /// <summary>Draw all puffs. nowMs = Environment.TickCount64.</summary>
    public void Draw(Graphics g, Rectangle bounds, long nowMs)
    {
        EnsureBuilt(bounds.Width, bounds.Height);
        if (_puffs.Count == 0) return;

        double dt = _lastMs == 0 ? 0.016 : Math.Min(0.1, (nowMs - _lastMs) / 1000.0);
        _lastMs = nowMs;
        double t = nowMs / 1000.0;

        var outer = g.Save();
        g.SmoothingMode = SmoothingMode.HighSpeed;
        g.InterpolationMode = InterpolationMode.HighQualityBilinear;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;

        foreach (var p in _puffs)
        {
            // advance lane position, wrapped to [0,1) — unbounded growth breaks float precision over long sessions.
            // dir=-1 decreases pos -> x decreases -> drifts left; dir=+1 drifts right.
            p.Pos += (float)(p.Vx * p.Dir * dt);
            p.Pos -= (float)Math.Floor(p.Pos);
            double frac = p.Pos;

            float x = p.BaseX + p.Bx + (float)((frac - 0.5) * p.Range);
            float y = p.BaseY + p.By + (float)(Math.Sin(t * p.Freq + p.Phase * Math.PI * 2) * p.Amp);
            p.Angle = (p.Angle + p.Spin * (float)dt * 60f) % 360f;

            double fade = Math.Pow(Math.Sin(Math.PI * frac), 0.8);
            float alpha = (float)(fade * p.Opacity);
            if (alpha <= 0.01f) continue;

            float depth = Math.Max(0.3f, p.Scale * (1f + p.Z / 600f));
            var sprite = GetSprite(p.SpriteIndex / AlphaBuckets, p.SpriteIndex % AlphaBuckets);
            if (sprite == null) continue;

            // destination parallelogram: translate + rotate + uniform scale
            float h = SpriteSize / 2f * depth;
            double rad = p.Angle * Math.PI / 180.0;
            float cos = (float)Math.Cos(rad), sin = (float)Math.Sin(rad);
            float rx = -h * cos - (-h) * sin, ry = -h * sin + (-h) * cos;
            float ux = h * cos - (-h) * sin, uy = h * sin + (-h) * cos;
            var pts = _pointBuf;
            pts[0] = new PointF(x + rx, y + ry);
            pts[1] = new PointF(x + ux, y + uy);
            pts[2] = new PointF(x + (-h * cos - h * sin), y + (-h * sin + h * cos));

            var src = new RectangleF(0, 0, SpriteSize, SpriteSize);
            g.DrawImage(sprite, pts, src, GraphicsUnit.Pixel, ImgAttrFor(alpha));
        }

        g.Restore(outer);
    }

    private readonly PointF[] _pointBuf = new PointF[3];

    // Alpha is quantized to 16 buckets so the per-puff ColorMatrix is built once, not per frame.
    private static readonly ImageAttributes[] Attrs = new ImageAttributes[17];
    private static readonly object AttrLock = new();

    private static ImageAttributes ImgAttrFor(float alpha)
    {
        int bucket = Math.Clamp((int)(alpha * 16f), 0, 16);
        var cached = Attrs[bucket];
        if (cached != null) return cached;
        lock (AttrLock)
        {
            if (Attrs[bucket] != null) return Attrs[bucket];
            float a = bucket / 16f;
            var attr = new ImageAttributes();
            var m = new ColorMatrix(new[]
            {
                new[] { 1f,0,0,0,0 },
                new[] { 0,1f,0,0,0 },
                new[] { 0,0,1f,0,0 },
                new[] { 0,0,0,a,0 },
                new[] { 0,0,0,0,1f },
            });
            attr.SetColorMatrix(m);
            Attrs[bucket] = attr;
            return attr;
        }
    }

    private static Bitmap GetSprite(int colorSlot, int alphaBucket)
    {
        var key = (colorSlot, alphaBucket);
        lock (SpriteLock)
        {
            if (SpriteCache.TryGetValue(key, out var bmp)) return bmp;
            bmp = RenderSprite(colorSlot, alphaBucket);
            SpriteCache[key] = bmp;
            return bmp;
        }
    }

    /// <summary>Render one cloud puff: 5 soft radial blobs, matching cloudSprite().</summary>
    private static Bitmap RenderSprite(int colorSlot, int alphaBucket)
    {
        var c = Palettes[Math.Clamp(colorSlot, 0, Palettes.Length - 1)];
        // alpha buckets cover a boosted range — site bands are colored, our bg is near-black
        float alpha = 0.5f + (alphaBucket + 0.5f) / AlphaBuckets * 0.3f;

        var bmp = new Bitmap(SpriteSize, SpriteSize, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float s = SpriteSize;
            // (cx%, cy%, rx%, ry%) approximating the CSS radial-gradient blobs
            Blob(g, 0.30f * s, 0.60f * s, 0.26f * s, 0.26f * s, c, alpha, s);
            Blob(g, 0.48f * s, 0.38f * s, 0.34f * s, 0.34f * s, c, alpha, s);
            Blob(g, 0.68f * s, 0.58f * s, 0.30f * s, 0.30f * s, c, alpha, s);
            Blob(g, 0.50f * s, 0.72f * s, 0.38f * s, 0.38f * s, c, alpha, s);
            Blob(g, 0.50f * s, 0.78f * s, 0.46f * s, 0.26f * s, c, alpha * 0.65f, s);
        }
        return bmp;
    }

    private static void Blob(Graphics g, float cx, float cy, float rx, float ry, int[] c, float alpha, float size)
    {
        var path = new GraphicsPath();
        path.AddEllipse(cx - rx, cy - ry, rx * 2, ry * 2);
        using var brush = new PathGradientBrush(path)
        {
            CenterColor = Color.FromArgb((int)(alpha * 255), c[0], c[1], c[2]),
            SurroundColors = new[] { Color.FromArgb(0, c[0], c[1], c[2]) }
        };
        // soften: blend center toward edge over the blob radius
        brush.FocusScales = new PointF(0.35f, 0.35f);
        g.FillPath(brush, path);
        path.Dispose();
    }
}
