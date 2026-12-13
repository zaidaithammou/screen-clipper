using System;
using System.Drawing;
using System.Windows.Forms;

namespace ScreenClipper;

/// <summary>
/// Panel that paints the ambient cloud field as its background.
/// Child controls with BackColor = Transparent reveal the animation.
/// </summary>
sealed class CloudPanel : Panel
{
    // Clouds are soft radial gradients — rendering the field at half
    // resolution and stretching it back is visually identical and ~4x faster.
    private const int BufferScale = 2;

    private readonly CloudField _field;
    private readonly System.Windows.Forms.Timer _timer;
    private Bitmap _buffer;
    private Graphics _bufferGraphics;
    private Size _bufferSize;
    private Font _titleFont;

    /// <summary>Optional caption drawn over the clouds (e.g. the tab name).</summary>
    public string Title { get; set; }

    public CloudPanel(int paletteGroup, int seed)
    {
        SetStyle(ControlStyles.OptimizedDoubleBuffer
               | ControlStyles.AllPaintingInWmPaint
               | ControlStyles.UserPaint
               | ControlStyles.ResizeRedraw, true);
        BackColor = Color.FromArgb(13, 18, 16);
        _field = new CloudField(paletteGroup * 4, seed);
        _timer = new System.Windows.Forms.Timer { Interval = 33 };
        _timer.Tick += (s, e) => { if (Visible) Invalidate(); };
        _timer.Start();
    }

    private void EnsureBuffer()
    {
        int w = Math.Max(1, ClientSize.Width / BufferScale);
        int h = Math.Max(1, ClientSize.Height / BufferScale);
        if (_buffer != null && _bufferSize.Width == w && _bufferSize.Height == h) return;
        _bufferGraphics?.Dispose();
        _buffer?.Dispose();
        _bufferSize = new Size(w, h);
        _buffer = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        _bufferGraphics = Graphics.FromImage(_buffer);
        _bufferGraphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.HighSpeed;
        _field.EnsureBuilt(w, h);
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        EnsureBuffer();
        using (var bg = new SolidBrush(BackColor))
            _bufferGraphics.FillRectangle(bg, new Rectangle(0, 0, _bufferSize.Width, _bufferSize.Height));
        _field.Draw(_bufferGraphics, new Rectangle(0, 0, _bufferSize.Width, _bufferSize.Height), Environment.TickCount64);

        var prev = e.Graphics.InterpolationMode;
        e.Graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBilinear;
        e.Graphics.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
        e.Graphics.DrawImage(_buffer, ClientRectangle);
        e.Graphics.InterpolationMode = prev;

        if (!string.IsNullOrEmpty(Title))
        {
            _titleFont ??= new Font("Segoe UI Semibold", 13f, FontStyle.Regular);
            using var brush = new SolidBrush(Color.FromArgb(215, 255, 255, 255));
            e.Graphics.DrawString(Title, _titleFont, brush, 18, 16);
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        // children paint themselves; nothing else needed
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _timer.Dispose();
            _bufferGraphics?.Dispose();
            _buffer?.Dispose();
            _titleFont?.Dispose();
        }
        base.Dispose(disposing);
    }
}
