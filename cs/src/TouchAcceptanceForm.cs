using System.Drawing;
using System.Windows.Forms;

namespace GlideKey
{
    // Live Surface Go 2 hardware acceptance & diagnostic console showing environment mode,
    // 5 interactive touch/mouse acceptance checks, and real-time TouchInvocation trace output.
    sealed class TouchAcceptanceForm : Form
    {
        readonly TabletSettings settings;
        readonly TabletModeMonitor tabletMonitor;
        readonly Func<bool> getKeyboardVisible;
        readonly Action<bool> setKeyboardVisible;
        readonly Action onForceTabletMode;

        Label statusLabel;
        Button forceTabletBtn;
        RichTextBox articleBox;
        Button nonInputBtn;
        Label nonInputLbl;
        TextBox editableBox;
        Button hideForRetapBtn;
        TextBox logBox;
        Label step1Status, step2Status, step3Status, step4Status, step5Status;

        bool s1SawScroll, s1OpenedKb;
        bool s2TappedBtn, s2OpenedKb;
        bool s3TappedEdit, s3OpenedKb;
        bool s4AwaitRetap, s4OpenedKb;
        bool s5MouseTested, s5OpenedKb;
        readonly List<string> logLines = new();

        public TouchAcceptanceForm(
            TabletSettings settings,
            TabletModeMonitor tabletMonitor,
            Func<bool> getKeyboardVisible,
            Action<bool> setKeyboardVisible,
            Action onForceTabletMode)
        {
            this.settings = settings;
            this.tabletMonitor = tabletMonitor;
            this.getKeyboardVisible = getKeyboardVisible;
            this.setKeyboardVisible = setKeyboardVisible;
            this.onForceTabletMode = onForceTabletMode;

            Text = "SurfaceKeyboard — 實機觸控驗收與診斷中心";
            StartPosition = FormStartPosition.CenterScreen;
            AutoScaleMode = AutoScaleMode.Dpi;
            Font = new Font("Microsoft JhengHei UI", 10f);
            ClientSize = new Size(760, 680);

            BuildUi();
            RefreshEnvironmentStatus();
        }

        void BuildUi()
        {
            var root = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                Padding = new Padding(12),
                ColumnCount = 1,
                RowCount = 4
            };
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            Controls.Add(root);

            // Row 0: Live tablet/auto-show environment banner
            var statusPanel = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true, Margin = new Padding(0, 0, 0, 8) };
            statusLabel = new Label { AutoSize = true, Margin = new Padding(0, 5, 10, 5), Font = new Font("Microsoft JhengHei UI", 9.5f, FontStyle.Bold) };
            forceTabletBtn = new Button { Text = "切換為「永遠視為平板模式」", AutoSize = true, Padding = new Padding(6, 2, 6, 2), Visible = false };
            forceTabletBtn.Click += (_, _) =>
            {
                onForceTabletMode();
                RefreshEnvironmentStatus();
            };
            statusPanel.Controls.Add(statusLabel);
            statusPanel.Controls.Add(forceTabletBtn);
            root.Controls.Add(statusPanel, 0, 0);

            // Row 1: 5 Acceptance checklist items
            var testsTable = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                AutoSize = true,
                ColumnCount = 2,
                CellBorderStyle = TableLayoutPanelCellBorderStyle.Single,
                Margin = new Padding(0, 0, 0, 8)
            };
            testsTable.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 74f));
            testsTable.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 26f));

            // 1. Scrollable article box
            var p1 = new Panel { Dock = DockStyle.Fill, Height = 82, Padding = new Padding(6) };
            articleBox = new RichTextBox
            {
                Dock = DockStyle.Fill,
                Multiline = true,
                ReadOnly = true,
                ScrollBars = RichTextBoxScrollBars.Vertical,
                Text = "【項目 1：滑動／捲動不觸發】請用手指在這裡上下滑動捲動文章內容，確認不會意外跳出鍵盤。\r\n" +
                       string.Join("\r\n", Enumerable.Range(1, 20).Select(i => $"第 {i} 行：手指滑動、瀏覽捲動與長按都不應該呼叫螢幕鍵盤。"))
            };
            articleBox.VScroll += (_, _) =>
            {
                if (!s1SawScroll)
                {
                    s1SawScroll = true;
                    UpdateStepLabels();
                }
            };
            p1.Controls.Add(articleBox);
            step1Status = MakeStatusLabel("1. 待測：請滑動捲動");
            testsTable.Controls.Add(p1, 0, 0);
            testsTable.Controls.Add(step1Status, 1, 0);

            // 2. Non-input controls
            var p2 = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, Padding = new Padding(6) };
            nonInputBtn = new Button { Text = "項目 2：用手指點擊此按鈕（應不彈出鍵盤）", AutoSize = true, Padding = new Padding(6, 4, 6, 4) };
            nonInputLbl = new Label { Text = "或點這段一般文字標籤", AutoSize = true, Margin = new Padding(10, 8, 0, 0) };
            nonInputBtn.Click += (_, _) => { s2TappedBtn = true; UpdateStepLabels(); };
            nonInputLbl.Click += (_, _) => { s2TappedBtn = true; UpdateStepLabels(); };
            p2.Controls.Add(nonInputBtn);
            p2.Controls.Add(nonInputLbl);
            step2Status = MakeStatusLabel("2. 待測：請點按鈕");
            testsTable.Controls.Add(p2, 0, 1);
            testsTable.Controls.Add(step2Status, 1, 1);

            // 3 & 4 & 5. Editable input box + hide/re-tap + mouse exclusion
            var p3 = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, Padding = new Padding(6) };
            var lbl3 = new Label { Text = "項目 3/4/5 輸入框：", AutoSize = true, Margin = new Padding(0, 8, 6, 0) };
            editableBox = new TextBox { Width = 340, Font = new Font("Microsoft JhengHei UI", 12f) };
            editableBox.MouseDown += (_, e) =>
            {
                if (e.Button == MouseButtons.Left)
                {
                    // Actual source is distinguished by diagnostic logs; interactive check tracks re-tap & open
                    if (s4AwaitRetap && !s3TappedEdit) s3TappedEdit = true;
                    s3TappedEdit = true;
                    UpdateStepLabels();
                }
            };
            hideForRetapBtn = new Button { Text = "收起鍵盤（測項目 4 再次點擊／項目 5 滑鼠點擊）", AutoSize = true, Padding = new Padding(6, 4, 6, 4) };
            hideForRetapBtn.Click += (_, _) =>
            {
                setKeyboardVisible(false);
                s4AwaitRetap = true;
                UpdateStepLabels();
            };
            p3.Controls.Add(lbl3);
            p3.Controls.Add(editableBox);
            p3.Controls.Add(hideForRetapBtn);
            testsTable.SetRowSpan(p3, 3);
            testsTable.Controls.Add(p3, 0, 2);

            step3Status = MakeStatusLabel("3. 待測：手指點輸入框應開啟");
            step4Status = MakeStatusLabel("4. 待測：收起後再點應再開");
            step5Status = MakeStatusLabel("5. 待測：滑鼠點擊不應開啟");
            testsTable.Controls.Add(step3Status, 1, 2);
            testsTable.Controls.Add(step4Status, 1, 3);
            testsTable.Controls.Add(step5Status, 1, 4);
            root.Controls.Add(testsTable, 0, 1);

            // Row 2: Live diagnostic log box
            logBox = new TextBox
            {
                Dock = DockStyle.Fill,
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Vertical,
                Font = new Font("Consolas", 9.5f),
                BackColor = Color.FromArgb(24, 26, 31),
                ForeColor = Color.FromArgb(220, 228, 236)
            };
            root.Controls.Add(logBox, 0, 2);

            // Row 3: Action buttons
            var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Margin = new Padding(0, 6, 0, 0) };
            var closeBtn = new Button { Text = "關閉視窗", AutoSize = true, Padding = new Padding(10, 4, 10, 4) };
            closeBtn.Click += (_, _) => Hide();
            var copyBtn = new Button { Text = "複製診斷紀錄", AutoSize = true, Padding = new Padding(8, 4, 8, 4) };
            copyBtn.Click += (_, _) =>
            {
                try { Clipboard.SetText(string.Join(Environment.NewLine, logLines)); } catch { }
            };
            var clearBtn = new Button { Text = "清除紀錄／重置狀態", AutoSize = true, Padding = new Padding(8, 4, 8, 4) };
            clearBtn.Click += (_, _) =>
            {
                logLines.Clear();
                logBox.Clear();
                s1SawScroll = s1OpenedKb = false;
                s2TappedBtn = s2OpenedKb = false;
                s3TappedEdit = s3OpenedKb = false;
                s4AwaitRetap = s4OpenedKb = false;
                s5MouseTested = s5OpenedKb = false;
                UpdateStepLabels();
                RefreshEnvironmentStatus();
            };
            actions.Controls.Add(closeBtn);
            actions.Controls.Add(copyBtn);
            actions.Controls.Add(clearBtn);
            root.Controls.Add(actions, 0, 3);
        }

        static Label MakeStatusLabel(string text)
            => new()
            {
                Text = text,
                AutoSize = true,
                Anchor = AnchorStyles.Left,
                Margin = new Padding(6),
                Font = new Font("Microsoft JhengHei UI", 9f, FontStyle.Bold),
                ForeColor = Color.FromArgb(80, 90, 104)
            };

        public void RefreshEnvironmentStatus()
        {
            if (IsDisposed) return;
            bool eff = tabletMonitor.IsEffectiveTabletMode(settings);
            var b = Screen.PrimaryScreen?.Bounds ?? Rectangle.Empty;
            statusLabel.Text = $"AutoShow={settings.AutoShow} | 平板設定={settings.TabletModeOverride} | Slate={tabletMonitor.IsSlateMode} | 生效平板={eff} | 方向={SystemInformation.ScreenOrientation} ({b.Width}x{b.Height})";
            statusLabel.ForeColor = (settings.AutoShow && eff) ? Color.FromArgb(14, 128, 64) : Color.FromArgb(180, 40, 40);
            forceTabletBtn.Visible = !eff || !settings.AutoShow;
        }

        public void RecordKeyboardShown()
        {
            if (IsDisposed || !Visible) return;
            if (articleBox.Focused) s1OpenedKb = true;
            if (nonInputBtn.Focused) s2OpenedKb = true;
            if (editableBox.Focused)
            {
                if (s4AwaitRetap) { s4OpenedKb = true; s4AwaitRetap = false; }
                else s3OpenedKb = true;
            }
            UpdateStepLabels();
        }

        public void SeedHistory(IEnumerable<string> lines)
        {
            if (IsDisposed) return;
            logLines.Clear();
            logLines.AddRange(lines.TakeLast(200));
            logBox.Text = string.Join(Environment.NewLine, logLines);
            if (logBox.TextLength > 0)
            {
                logBox.SelectionStart = logBox.TextLength;
                logBox.ScrollToCaret();
            }
        }

        public void AppendLog(string line)
        {
            if (IsDisposed || string.IsNullOrEmpty(line)) return;
            if (line.Contains("[MOUSE-LL] non-touch click", StringComparison.Ordinal))
            {
                s5MouseTested = true;
                if (getKeyboardVisible()) s5OpenedKb = true;
                UpdateStepLabels();
            }
            logLines.Add(line);
            if (logLines.Count > 200)
                logLines.RemoveRange(0, logLines.Count - 200);
            if (IsHandleCreated)
            {
                logBox.Text = string.Join(Environment.NewLine, logLines);
                if (logBox.TextLength > 0)
                {
                    logBox.SelectionStart = logBox.TextLength;
                    logBox.ScrollToCaret();
                }
            }
        }

        void UpdateStepLabels()
        {
            SetLbl(step1Status, s1OpenedKb ? false : s1SawScroll ? true : (bool?)null,
                s1OpenedKb ? "1. FAIL（滑動誤開鍵盤）" : s1SawScroll ? "1. PASS（滑動未誤觸）" : "1. 待測：請滑動捲動");
            SetLbl(step2Status, s2OpenedKb ? false : s2TappedBtn ? true : (bool?)null,
                s2OpenedKb ? "2. FAIL（點按鈕誤開）" : s2TappedBtn ? "2. PASS（未誤觸）" : "2. 待測：請點按鈕");
            SetLbl(step3Status, s3OpenedKb ? true : (bool?)null,
                s3OpenedKb ? "3. PASS（點輸入框已開）" : "3. 待測：手指點輸入框應開啟");
            SetLbl(step4Status, s4OpenedKb ? true : (bool?)null,
                s4OpenedKb ? "4. PASS（再次點擊重開）" : s4AwaitRetap ? "4. 請再用手指點一次輸入框" : "4. 待測：收起後再點應再開");
            SetLbl(step5Status, s5OpenedKb ? false : s5MouseTested ? true : (bool?)null,
                s5OpenedKb ? "5. FAIL（滑鼠誤開鍵盤）" : s5MouseTested ? "5. PASS（滑鼠未觸發）" : "5. 待測：用滑鼠點輸入框");
        }

        static void SetLbl(Label lbl, bool? ok, string text)
        {
            lbl.Text = text;
            lbl.ForeColor = ok switch
            {
                true => Color.FromArgb(14, 128, 64),
                false => Color.FromArgb(185, 32, 32),
                _ => Color.FromArgb(80, 90, 104)
            };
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
    }
}
