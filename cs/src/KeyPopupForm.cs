using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace GlideKey
{
    // Floating, non-activating magnified key preview bubble shown above the pressed touch key.
    sealed class KeyPopupForm : Form
    {
        static readonly IntPtr HWND_TOPMOST = new(-1);
        const uint SWP_NOACTIVATE = 0x0010;
        const uint SWP_SHOWWINDOW = 0x0040;

        string mainText = "";
        string flickText = "";
        bool flickActive;
        bool holdMode;
        string holdLeft = "";
        string holdRight = "";
        int holdSelection;
        bool darkTheme;

        public KeyPopupForm()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            DoubleBuffered = true;
            Enabled = false;
        }

        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TOPMOST | WS_EX_TRANSPARENT
                cp.ExStyle |= Native.WS_EX_NOACTIVATE | Native.WS_EX_TOOLWINDOW | Native.WS_EX_TOPMOST | 0x20;
                return cp;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Native.DisablePressAndHold(Handle);
        }

        public void ShowKey(Form ownerPane, Rectangle keyRectInPane, string main, string flick, bool flickSelected, bool dark)
        {
            if (ownerPane == null || ownerPane.IsDisposed) return;
            holdMode = false;
            mainText = main ?? "";
            flickText = flick ?? "";
            flickActive = flickSelected && flickText.Length > 0;
            darkTheme = dark;

            float dpi = ownerPane.DeviceDpi / 96f;
            int w = Math.Max(keyRectInPane.Width + (int)(20 * dpi), (int)(62 * dpi));
            int h = Math.Max((int)(keyRectInPane.Height * 1.2f), (int)(70 * dpi));
            var screenTopLeft = ownerPane.PointToScreen(new Point(keyRectInPane.Left + (keyRectInPane.Width - w) / 2, keyRectInPane.Top - h - (int)(6 * dpi)));
            var screen = Screen.FromPoint(screenTopLeft).Bounds;
            int x = Math.Clamp(screenTopLeft.X, screen.Left + 2, screen.Right - w - 2);
            int y = Math.Max(screen.Top + 2, screenTopLeft.Y);

            if (!IsHandleCreated) CreateHandle();
            SetWindowPos(Handle, HWND_TOPMOST, x, y, w, h, SWP_NOACTIVATE | SWP_SHOWWINDOW);
            Invalidate();
        }

        public void ShowHoldChoices(Form ownerPane, Rectangle keyRectInPane, string leftText, string centerText, string rightText, int selection, bool dark)
        {
            if (ownerPane == null || ownerPane.IsDisposed) return;
            holdMode = true;
            holdLeft = leftText ?? "";
            mainText = centerText ?? "";
            holdRight = rightText ?? "";
            holdSelection = Math.Clamp(selection, -1, 1);
            darkTheme = dark;

            float dpi = ownerPane.DeviceDpi / 96f;
            int w = Math.Max(keyRectInPane.Width * 3 + (int)(24 * dpi), (int)(174 * dpi));
            int h = Math.Max((int)(keyRectInPane.Height * 1.18f), (int)(68 * dpi));
            var screenTopLeft = ownerPane.PointToScreen(new Point(keyRectInPane.Left + (keyRectInPane.Width - w) / 2, keyRectInPane.Top - h - (int)(6 * dpi)));
            var screen = Screen.FromPoint(screenTopLeft).Bounds;
            int x = Math.Clamp(screenTopLeft.X, screen.Left + 2, screen.Right - w - 2);
            int y = Math.Max(screen.Top + 2, screenTopLeft.Y);

            if (!IsHandleCreated) CreateHandle();
            SetWindowPos(Handle, HWND_TOPMOST, x, y, w, h, SWP_NOACTIVATE | SWP_SHOWWINDOW);
            Invalidate();
        }

        public void HidePopup()
        {
            if (IsHandleCreated && IsWindowVisible(Handle))
                ShowWindow(Handle, 0);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Color bg = darkTheme ? Color.FromArgb(68, 70, 76) : Color.FromArgb(255, 255, 255);
            Color border = darkTheme ? Color.FromArgb(95, 98, 106) : Color.FromArgb(198, 203, 212);
            Color fg = darkTheme ? Color.FromArgb(245, 247, 250) : Color.FromArgb(24, 26, 31);
            Color accent = Color.FromArgb(0, 122, 255);

            var rect = new Rectangle(1, 1, Width - 3, Height - 3);
            int radius = Math.Max(10, Math.Min(Width, Height) / 6);
            using var path = RoundedRect(rect, radius);
            using var fill = new SolidBrush(!holdMode && flickActive ? accent : bg);
            using var pen = new Pen(!holdMode && flickActive ? accent : border, 1.5f);
            g.FillPath(fill, path);
            g.DrawPath(pen, path);

            if (holdMode)
            {
                var inner = Rectangle.Inflate(rect, -4, -4);
                int cellW = Math.Max(12, inner.Width / 3);
                using var holdFont = new Font("Microsoft JhengHei UI", 22f, FontStyle.Bold);
                using var accentBrush = new SolidBrush(accent);
                var cells = new[]
                {
                    (Idx: -1, Text: holdLeft, Bounds: new Rectangle(inner.Left, inner.Top, cellW, inner.Height)),
                    (Idx: 0, Text: mainText, Bounds: new Rectangle(inner.Left + cellW, inner.Top, cellW, inner.Height)),
                    (Idx: 1, Text: holdRight, Bounds: new Rectangle(inner.Left + cellW * 2, inner.Top, inner.Right - (inner.Left + cellW * 2), inner.Height))
                };
                foreach (var cell in cells)
                {
                    bool selected = cell.Idx == holdSelection && !string.IsNullOrEmpty(cell.Text);
                    if (selected)
                    {
                        var pillRect = Rectangle.Inflate(cell.Bounds, -2, -2);
                        using var pillPath = RoundedRect(pillRect, Math.Max(6, radius - 3));
                        g.FillPath(accentBrush, pillPath);
                    }
                    if (!string.IsNullOrEmpty(cell.Text))
                    {
                        TextRenderer.DrawText(g, cell.Text, holdFont, cell.Bounds, selected ? Color.White : fg,
                            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
                    }
                }
                return;
            }

            string display = flickActive ? flickText : mainText;
            float fontSize = display.Length > 1 ? 18f : 28f;
            string fontName = display.Length > 0 && (char.IsSurrogate(display[0]) || display[0] >= 0x2600)
                ? "Segoe UI Emoji"
                : "Microsoft JhengHei UI";
            using var font = new Font(fontName, fontSize, FontStyle.Bold);
            TextRenderer.DrawText(g, display, font, rect, flickActive ? Color.White : fg,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);

            if (!flickActive && flickText.Length > 0)
            {
                using var subFont = new Font("Segoe UI", 11.5f, FontStyle.Regular);
                var subRect = new Rectangle(rect.Left + 4, rect.Top + 3, rect.Width - 8, 20);
                TextRenderer.DrawText(g, flickText, subFont, subRect, darkTheme ? Color.FromArgb(170, 175, 184) : Color.FromArgb(120, 126, 138),
                    TextFormatFlags.Right | TextFormatFlags.Top | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
            }
        }

        static GraphicsPath RoundedRect(Rectangle r, int radius)
        {
            int d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
            var path = new GraphicsPath();
            path.AddArc(r.Left, r.Top, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Top, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
        [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hWnd);
    }
}
