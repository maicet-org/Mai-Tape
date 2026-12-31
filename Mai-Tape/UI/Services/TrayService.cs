using System.Drawing.Drawing2D;
using MaiTape.Core.Config;
using MaiTape.Core.State;
using MaiTape.Core.System;
using Drawing = System.Drawing;
using WinForms = System.Windows.Forms;

namespace MaiTape.UI.Services;

public sealed class TrayService : IDisposable
{
    private readonly WinForms.NotifyIcon _notifyIcon;
    private readonly WinForms.ContextMenuStrip _menu;
    private readonly WinForms.ToolStripMenuItem _statusItem;
    private readonly WinForms.ToolStripMenuItem _replayItem;

    private Drawing.Icon? _currentIcon;
    private nint _currentHIcon;
    private TrayStatus? _lastIconStatus;
    private bool _disposed;

    public event EventHandler? OpenWindowRequested;
    public event EventHandler? OpenOverlayRequested;
    public event EventHandler? ToggleReplayRequested;
    public event EventHandler? OpenClipsFolderRequested;
    public event EventHandler? ExitRequested;

    public TrayService()
    {
        _menu = new WinForms.ContextMenuStrip
        {
            Renderer = new WinForms.ToolStripProfessionalRenderer(new DarkMenuColorTable()),
            ShowImageMargin = false,
            ForeColor = Drawing.Color.FromArgb(240, 242, 245),
            BackColor = Drawing.Color.FromArgb(22, 26, 33),
            Font = new Drawing.Font("Segoe UI", 9.5f)
        };

        _statusItem = new WinForms.ToolStripMenuItem("Estado: En espera")
        {
            Enabled = false
        };

        _replayItem = new WinForms.ToolStripMenuItem("Clip instantáneo")
        {
            CheckOnClick = false
        };
        _replayItem.Click += (_, _) => ToggleReplayRequested?.Invoke(this, EventArgs.Empty);

        var overlayItem = new WinForms.ToolStripMenuItem("Abrir overlay");
        overlayItem.Click += (_, _) => OpenOverlayRequested?.Invoke(this, EventArgs.Empty);

        var openItem = new WinForms.ToolStripMenuItem("Abrir Mai-Tape");
        openItem.Click += (_, _) => OpenWindowRequested?.Invoke(this, EventArgs.Empty);

        var folderItem = new WinForms.ToolStripMenuItem("Abrir carpeta de clips");
        folderItem.Click += (_, _) => OpenClipsFolderRequested?.Invoke(this, EventArgs.Empty);

        var exitItem = new WinForms.ToolStripMenuItem("Salir");
        exitItem.Click += (_, _) => ExitRequested?.Invoke(this, EventArgs.Empty);

        _menu.Items.Add(_statusItem);
        _menu.Items.Add(new WinForms.ToolStripSeparator());
        _menu.Items.Add(_replayItem);
        _menu.Items.Add(overlayItem);
        _menu.Items.Add(openItem);
        _menu.Items.Add(folderItem);
        _menu.Items.Add(new WinForms.ToolStripSeparator());
        _menu.Items.Add(exitItem);

        _notifyIcon = new WinForms.NotifyIcon
        {
            Text = "Mai-Tape",
            ContextMenuStrip = _menu,
            Visible = true
        };
        _notifyIcon.DoubleClick += (_, _) => OpenWindowRequested?.Invoke(this, EventArgs.Empty);

        UpdateState(new RecorderSnapshot(RecorderMode.Idle, false, "Sin grabación activa", null, false));
    }

    public void UpdateState(RecorderSnapshot snapshot)
    {
        if (_disposed) return;

        TrayStatus status = snapshot.TrayStatus;
        string statusText = status switch
        {
            TrayStatus.Recording => $"Grabando: {Truncate(snapshot.TargetLabel, 34)}",
            TrayStatus.ReplayArmed => "Clip instantáneo listo",
            _ => "En espera"
        };

        _statusItem.Text = statusText;
        _replayItem.Checked = snapshot.IsReplayArmed;
        _replayItem.Text = snapshot.IsReplayArmed ? "Desactivar clip instantáneo" : "Activar clip instantáneo";

        string tooltip = $"Mai-Tape — {statusText}";
        _notifyIcon.Text = tooltip.Length > 63 ? tooltip[..63] : tooltip;

        if (_lastIconStatus != status)
        {
            SwapIcon(status);
            _lastIconStatus = status;
        }
    }

    public void PlayFeedback(SoundCue sound, bool playSound, SoundPack soundPack = SoundPack.Classic)
    {
        if (_disposed || !playSound || sound == SoundCue.None) return;
        SoundFeedbackService.Play(sound, soundPack);
    }

    private void SwapIcon(TrayStatus status)
    {
        using var bmp = new Drawing.Bitmap(32, 32);
        using (Drawing.Graphics g = Drawing.Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.CompositingQuality = CompositingQuality.HighQuality;
            g.Clear(Drawing.Color.Transparent);

            using var bgBrush = new Drawing.SolidBrush(Drawing.Color.FromArgb(22, 26, 33));
            using GraphicsPath rectPath = CreateRoundedRect(new Drawing.RectangleF(1f, 1f, 30f, 30f), 7.5f);
            g.FillPath(bgBrush, rectPath);

            // Emblema minimalista de cinta / carrete
            using var reelPen = new Drawing.Pen(Drawing.Color.FromArgb(230, 233, 240), 2.1f)
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round
            };
            g.DrawEllipse(reelPen, 6.25f, 11.5f, 8.5f, 8.5f);
            g.DrawEllipse(reelPen, 17.25f, 11.5f, 8.5f, 8.5f);
            g.DrawLine(reelPen, 10.5f, 20.0f, 21.5f, 20.0f);

            Drawing.Color dotColor = status switch
            {
                TrayStatus.Recording => Drawing.Color.FromArgb(239, 68, 68),
                TrayStatus.ReplayArmed => Drawing.Color.FromArgb(62, 207, 142),
                _ => Drawing.Color.FromArgb(148, 155, 168)
            };

            using var dotBrush = new Drawing.SolidBrush(dotColor);
            g.FillEllipse(dotBrush, 20.75f, 3.75f, 7.0f, 7.0f);
        }

        nint newHIcon = bmp.GetHicon();
        Drawing.Icon newIcon = Drawing.Icon.FromHandle(newHIcon);

        _notifyIcon.Icon = newIcon;
        ReleaseIcon();
        _currentIcon = newIcon;
        _currentHIcon = newHIcon;
    }

    private void ReleaseIcon()
    {
        _currentIcon?.Dispose();
        _currentIcon = null;

        if (_currentHIcon != 0)
        {
            _ = NativeMethods.DestroyIcon(_currentHIcon);
            _currentHIcon = 0;
        }
    }

    private static GraphicsPath CreateRoundedRect(Drawing.RectangleF rect, float radius)
    {
        float d = radius * 2f;
        var path = new GraphicsPath();
        path.AddArc(rect.X, rect.Y, d, d, 180, 90);
        path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
        path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
        path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    private static string Truncate(string text, int maxLen)
        => text.Length <= maxLen ? text : string.Concat(text.AsSpan(0, maxLen - 1), "…");

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _menu.Dispose();
        ReleaseIcon();
    }

    private sealed class DarkMenuColorTable : WinForms.ProfessionalColorTable
    {
        private static readonly Drawing.Color Surface = Drawing.Color.FromArgb(22, 26, 33);
        private static readonly Drawing.Color Hover = Drawing.Color.FromArgb(34, 40, 52);
        private static readonly Drawing.Color Border = Drawing.Color.FromArgb(46, 53, 68);

        public override Drawing.Color MenuBorder => Border;
        public override Drawing.Color MenuItemBorder => Hover;
        public override Drawing.Color MenuItemSelected => Hover;
        public override Drawing.Color MenuStripGradientBegin => Surface;
        public override Drawing.Color MenuStripGradientEnd => Surface;
        public override Drawing.Color ToolStripDropDownBackground => Surface;
        public override Drawing.Color ImageMarginGradientBegin => Surface;
        public override Drawing.Color ImageMarginGradientMiddle => Surface;
        public override Drawing.Color ImageMarginGradientEnd => Surface;
        public override Drawing.Color SeparatorDark => Border;
        public override Drawing.Color SeparatorLight => Border;
        public override Drawing.Color CheckBackground => Hover;
        public override Drawing.Color CheckSelectedBackground => Hover;
    }
}
