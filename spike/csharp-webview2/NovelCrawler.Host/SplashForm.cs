using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace NovelCrawler.Host;

internal sealed class SplashForm : Form
{
    private static readonly Color Background = Color.FromArgb(23, 24, 26);
    private static readonly Color Accent = Color.FromArgb(95, 179, 159);
    private static readonly Color AccentInk = Color.FromArgb(15, 17, 19);
    private static readonly Color TitleInk = Color.FromArgb(242, 240, 236);
    private static readonly Color StatusInk = Color.FromArgb(185, 182, 176);
    private static readonly Color Border = Color.FromArgb(51, 55, 59);
    private static readonly Color BarTrack = Color.FromArgb(44, 48, 52);

    private readonly System.Windows.Forms.Timer _animation;
    private string _status = "正在启动书源服务…";
    private float _phase;

    public SplashForm()
    {
        Text = "NovelCrawler";
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.CenterScreen;
        ShowInTaskbar = false;
        TopMost = true;
        BackColor = Background;
        DoubleBuffered = true;
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(380, 232);
        Icon = AppIcon.Value;

        _animation = new System.Windows.Forms.Timer { Interval = 30 };
        _animation.Tick += (_, _) =>
        {
            _phase += 0.04f;
            if (_phase > 1f) _phase -= 1f;
            Invalidate();
        };
        Shown += (_, _) => _animation.Start();
    }

    public void SetStatus(string status)
    {
        if (IsDisposed) return;
        if (InvokeRequired)
        {
            try
            {
                BeginInvoke(new Action(() => SetStatus(status)));
            }
            catch (InvalidOperationException)
            {
            }

            return;
        }

        _status = status;
        Invalidate();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        NativeMethods.ApplyWindowChrome(Handle, maximized: false);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var graphics = e.Graphics;
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

        var scale = DeviceDpi / 96f;
        graphics.ScaleTransform(scale, scale);
        var width = ClientSize.Width / scale;
        var height = ClientSize.Height / scale;

        using (var glow = new LinearGradientBrush(
                   new RectangleF(0, 0, width, 120),
                   Color.FromArgb(56, Accent),
                   Color.FromArgb(0, Accent),
                   LinearGradientMode.Vertical))
        {
            graphics.FillRectangle(glow, 0, 0, width, 120);
        }

        using (var border = new Pen(Border))
        using (var frame = RoundedRect(0.5f, 0.5f, width - 1, height - 1, 14))
        {
            graphics.DrawPath(border, frame);
        }

        const float markSize = 46;
        var markX = (width - markSize) / 2;
        const float top = 58;
        using (var markBrush = new SolidBrush(Accent))
        using (var markPath = RoundedRect(markX, top, markSize, markSize, 14))
        {
            graphics.FillPath(markBrush, markPath);
        }

        using (var markFont = new Font("Microsoft YaHei UI", 22, FontStyle.Bold, GraphicsUnit.Pixel))
        using (var ink = new SolidBrush(AccentInk))
        {
            using var format = new StringFormat
            {
                Alignment = StringAlignment.Center,
                LineAlignment = StringAlignment.Center,
            };
            graphics.DrawString("书", markFont, ink, new RectangleF(markX, top, markSize, markSize + 1), format);
        }

        using (var titleFont = new Font("Microsoft YaHei UI", 16, FontStyle.Bold, GraphicsUnit.Pixel))
        using (var titleBrush = new SolidBrush(TitleInk))
        using (var titleFormat = new StringFormat { Alignment = StringAlignment.Center })
        {
            graphics.DrawString("NovelCrawler", titleFont, titleBrush, new RectangleF(0, top + markSize + 12, width, 20), titleFormat);
        }

        using (var statusFont = new Font("Microsoft YaHei UI", 12, FontStyle.Regular, GraphicsUnit.Pixel))
        using (var statusBrush = new SolidBrush(StatusInk))
        using (var statusFormat = new StringFormat { Alignment = StringAlignment.Center })
        {
            graphics.DrawString(_status, statusFont, statusBrush, new RectangleF(0, top + markSize + 38, width, 16), statusFormat);
        }

        const float barWidth = 168;
        const float barHeight = 3;
        var barX = (width - barWidth) / 2;
        var barY = top + markSize + 70;
        using (var track = new SolidBrush(BarTrack))
        using (var trackPath = RoundedRect(barX, barY, barWidth, barHeight, 1.5f))
        {
            graphics.FillPath(track, trackPath);
        }

        var highlightWidth = barWidth * 0.4f;
        var highlightX = barX + (_phase * 3.9f - 1.1f) * barWidth;
        using (var highlight = new SolidBrush(Accent))
        using (var highlightPath = RoundedRect(highlightX, barY, highlightWidth, barHeight, 1.5f))
        using (var clip = RoundedRect(barX, barY, barWidth, barHeight, 1.5f))
        {
            var state = graphics.Save();
            graphics.SetClip(clip);
            graphics.FillPath(highlight, highlightPath);
            graphics.Restore(state);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _animation.Stop();
            _animation.Dispose();
        }

        base.Dispose(disposing);
    }

    private static GraphicsPath RoundedRect(float x, float y, float width, float height, float radius)
    {
        var path = new GraphicsPath();
        var diameter = Math.Min(radius * 2, Math.Min(width, height));
        path.AddArc(x, y, diameter, diameter, 180, 90);
        path.AddArc(x + width - diameter, y, diameter, diameter, 270, 90);
        path.AddArc(x + width - diameter, y + height - diameter, diameter, diameter, 0, 90);
        path.AddArc(x, y + height - diameter, diameter, diameter, 90, 90);
        path.CloseFigure();
        return path;
    }
}