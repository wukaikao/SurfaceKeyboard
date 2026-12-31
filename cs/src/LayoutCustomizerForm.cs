using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;

namespace GlideKey
{
    // Live interactive layout tuning window positioned near top-center so the user can adjust
    // keyboard proportions, split width, spacing, radius, font scale, and window-lift live.
    sealed class LayoutCustomizerForm : Form
    {
        readonly TabletSettings settings;
        readonly Action onSettingsChanged;
        readonly Action<bool, KeyboardPage> onPreviewRequest;
        readonly List<Action> syncUi = new();
        bool updating;

        public LayoutCustomizerForm(
            TabletSettings settings,
            Action onSettingsChanged,
            Action<bool, KeyboardPage> onPreviewRequest = null)
        {
            this.settings = settings;
            this.onSettingsChanged = onSettingsChanged;
            this.onPreviewRequest = onPreviewRequest ?? ((_, _) => { });

            Text = "微調鍵盤布局 — SurfaceKeyboard";
            FormBorderStyle = FormBorderStyle.FixedToolWindow;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.Dpi;
            TopMost = true;
            ShowInTaskbar = false;
            Font = new Font("Segoe UI", 10f);
            ClientSize = new Size(560, 600);

            BuildUi();
            SyncFromSettings();
        }

        public void PositionTopCenter(Rectangle workArea)
        {
            int x = workArea.Left + Math.Max(0, (workArea.Width - Width) / 2);
            int y = workArea.Top + 16;
            Location = new Point(x, y);
        }

        public void SyncFromSettings()
        {
            updating = true;
            try
            {
                foreach (var act in syncUi) act();
            }
            finally { updating = false; }
        }

        void BuildUi()
        {
            var root = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                Padding = new Padding(14),
                ColumnCount = 1,
                RowCount = 4
            };
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            Controls.Add(root);

            var previewFlow = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true, Margin = new Padding(0, 0, 0, 8) };
            previewFlow.Controls.Add(MakePreviewBtn("預覽注音", () => onPreviewRequest(true, KeyboardPage.Letters)));
            previewFlow.Controls.Add(MakePreviewBtn("預覽英文", () => onPreviewRequest(false, KeyboardPage.Letters)));
            previewFlow.Controls.Add(MakePreviewBtn("預覽 123", () => onPreviewRequest(false, KeyboardPage.Symbols1)));
            previewFlow.Controls.Add(MakePreviewBtn("預覽 Emoji", () => onPreviewRequest(false, KeyboardPage.Emoji)));
            previewFlow.Controls.Add(MakePreviewBtn("切換直版分離／全寬", () =>
            {
                settings.PortraitSplit = !settings.PortraitSplit;
                ApplyAndNotify();
            }));
            previewFlow.Controls.Add(MakePreviewBtn("切換深淺主題", () =>
            {
                settings.Theme = settings.Theme switch
                {
                    "auto" => "light",
                    "light" => "dark",
                    _ => "auto"
                };
                ApplyAndNotify();
            }));
            var dockBtn = new Button { AutoSize = true, Padding = new Padding(6, 3, 6, 3), Margin = new Padding(0, 0, 6, 4) };
            dockBtn.Click += (_, _) =>
            {
                settings.DockBottomMode = settings.DockBottomMode switch
                {
                    "auto" => "screen",
                    "screen" => "workarea",
                    _ => "auto"
                };
                SyncFromSettings();
                ApplyAndNotify();
            };
            syncUi.Add(() =>
            {
                dockBtn.Text = settings.DockBottomMode switch
                {
                    "screen" => "底部貼齊：永遠貼齊螢幕底緣",
                    "workarea" => "底部貼齊：永遠留在工作列上方",
                    _ => "底部貼齊：自動偵測工作列／平板"
                };
            });
            previewFlow.Controls.Add(dockBtn);
            root.Controls.Add(previewFlow, 0, 0);

            var sliders = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 3,
                AutoScroll = true
            };
            sliders.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 155));
            sliders.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            sliders.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 68));

            AddSlider(sliders, "橫版高度比例", 28, 55, () => (int)Math.Round(settings.LandscapeHeightRatio * 100), v => settings.LandscapeHeightRatio = v / 100f, v => $"{v}%");
            AddSlider(sliders, "直版高度比例", 24, 48, () => (int)Math.Round(settings.PortraitHeightRatio * 100), v => settings.PortraitHeightRatio = v / 100f, v => $"{v}%");
            AddSlider(sliders, "直版分離單側寬度", 38, 49, () => (int)Math.Round(settings.PortraitSplitWidthRatio * 100), v => settings.PortraitSplitWidthRatio = v / 100f, v => $"{v}%");
            AddSlider(sliders, "頂部工具列高度", 40, 76, () => settings.TopBarHeightDp, v => settings.TopBarHeightDp = v, v => $"{v} dp");
            AddSlider(sliders, "按鍵間距", 2, 12, () => settings.KeyGapDp, v => settings.KeyGapDp = v, v => $"{v} dp");
            AddSlider(sliders, "按鍵圓角", 2, 16, () => settings.KeyRadiusDp, v => settings.KeyRadiusDp = v, v => $"{v} dp");
            AddSlider(sliders, "按鍵字體大小", 80, 160, () => (int)Math.Round(settings.KeyFontScale * 100), v => settings.KeyFontScale = v / 100f, v => $"{v}%");
            AddSlider(sliders, "底部安全留白", 0, 36, () => settings.BottomInsetDp, v => settings.BottomInsetDp = v, v => $"{v} dp");
            AddSlider(sliders, "長按觸發延遲", 300, 900, () => settings.HoldDelayMs, v => settings.HoldDelayMs = v, v => $"{v} ms");
            root.Controls.Add(sliders, 0, 1);

            var liftCheck = new CheckBox
            {
                Text = "全寬模式自動將使用中視窗下緣向上抬升（不遮擋輸入區）",
                AutoSize = true,
                Margin = new Padding(2, 6, 2, 6)
            };
            liftCheck.CheckedChanged += (_, _) =>
            {
                if (updating) return;
                settings.LiftWindowInFullWidth = liftCheck.Checked;
                ApplyAndNotify();
            };
            syncUi.Add(() => liftCheck.Checked = settings.LiftWindowInFullWidth);
            root.Controls.Add(liftCheck, 0, 2);

            var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Margin = new Padding(0, 4, 0, 0) };
            var closeBtn = new Button { Text = "關閉", AutoSize = true, Padding = new Padding(10, 4, 10, 4) };
            closeBtn.Click += (_, _) => Hide();

            var winSettingsBtn = new Button { Text = "開啟 Windows 觸控鍵盤設定（設為永不）", AutoSize = true, Padding = new Padding(8, 4, 8, 4) };
            winSettingsBtn.Click += (_, _) => OpenWindowsTypingSettings();

            var resetBtn = new Button { Text = "恢復預設值", AutoSize = true, Padding = new Padding(8, 4, 8, 4) };
            resetBtn.Click += (_, _) =>
            {
                settings.ResetLayoutDefaults();
                SyncFromSettings();
                ApplyAndNotify();
            };

            actions.Controls.Add(closeBtn);
            actions.Controls.Add(winSettingsBtn);
            actions.Controls.Add(resetBtn);
            root.Controls.Add(actions, 0, 3);
        }

        Button MakePreviewBtn(string text, Action onClick)
        {
            var btn = new Button { Text = text, AutoSize = true, Padding = new Padding(6, 3, 6, 3), Margin = new Padding(0, 0, 6, 4) };
            btn.Click += (_, _) => onClick();
            return btn;
        }

        void AddSlider(TableLayoutPanel panel, string caption, int min, int max, Func<int> getter, Action<int> setter, Func<int, string> format)
        {
            int row = panel.RowCount++;
            panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            var nameLbl = new Label { Text = caption, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, 8, 6, 8) };
            var valLbl = new Label { AutoSize = true, Anchor = AnchorStyles.Right, Margin = new Padding(6, 8, 0, 8) };
            var bar = new TrackBar
            {
                Minimum = min,
                Maximum = max,
                TickFrequency = Math.Max(1, (max - min) / 6),
                Dock = DockStyle.Fill,
                AutoSize = false,
                Height = 32
            };

            bar.ValueChanged += (_, _) =>
            {
                valLbl.Text = format(bar.Value);
                if (updating) return;
                setter(bar.Value);
                ApplyAndNotify();
            };

            syncUi.Add(() =>
            {
                int val = Math.Clamp(getter(), min, max);
                bar.Value = val;
                valLbl.Text = format(val);
            });

            panel.Controls.Add(nameLbl, 0, row);
            panel.Controls.Add(bar, 1, row);
            panel.Controls.Add(valLbl, 2, row);
        }

        void ApplyAndNotify()
        {
            settings.Normalize();
            TabletSettingsStore.Save(settings);
            onSettingsChanged();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                Hide();
                return;
            }
            base.OnFormClosing(e);
        }

        public static void OpenWindowsTypingSettings()
        {
            try
            {
                Process.Start(new ProcessStartInfo("ms-settings:typing") { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                Debug.Log("SurfaceKeyboard: failed to open ms-settings:typing: " + ex.Message);
            }
        }
    }
}
