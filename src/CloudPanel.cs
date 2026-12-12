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
    private readonly CloudField _field;
    private readonly System.Windows.Forms.Timer _timer;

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

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        using (var bg = new SolidBrush(BackColor))
            e.Graphics.FillRectangle(bg, ClientRectangle);
        _field.Draw(e.Graphics, ClientRectangle, Environment.TickCount64);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        // children paint themselves; nothing else needed
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _timer.Dispose();
        base.Dispose(disposing);
    }
}
