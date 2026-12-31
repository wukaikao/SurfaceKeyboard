using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace GlideKey
{
    readonly record struct TopBarItem(
        string Label,
        string Action,
        int CandidateIndex = -1,
        bool IsBadge = false,
        bool IsPrimary = false,
        float Weight = 1f,
        int FixedWidth = 0);

    // iPad-styled + Gboard-gesture touch keyboard for Surface Go 2 (landscape full-width,
    // portrait split or full-width toggle, integrated Zhuyin candidates, and Type Cover auto-detection).
    sealed class SurfaceKeyboard : ApplicationContext
    {
        readonly TabletSettings settings;
        readonly ZhuyinEngine zhuyinEngine;
        readonly TabletModeMonitor tabletMonitor;
        readonly WindowLiftManager liftManager;
        readonly TouchInvocation invocation;
        readonly KeyPopupForm keyPopup;
        readonly KeyboardPane left;
        readonly KeyboardPane right;
        readonly NotifyIcon tray;
        readonly ContextMenuStrip settingsMenu;
        readonly System.Windows.Forms.Timer targetTimer = new() { Interval = 200 };
        readonly EventWaitHandle showSignal;
        readonly RegisteredWaitHandle showWait;

        readonly SynchronizationContext ui;
        LayoutCustomizerForm customizer;
        TouchAcceptanceForm acceptanceForm;
        readonly List<string> recentDiag = new();
        Rectangle monitorBounds;
        Rectangle area;
        IntPtr lastTarget;
        int observedLanguage;
        bool visible, zhuyin = true, shift, capsLock, portrait, englishOverride, lastSlateMode;
        KeyboardPage page = KeyboardPage.Letters;
        int candidateOffset;
        List<CandidateItem> cachedCandidates = new();
        DateTime lastShiftTapUtc = DateTime.MinValue;
        long suppressAutoShowUntilTicks;

        public SurfaceKeyboard(bool showOnStart = false, bool openAcceptance = false)
        {
            ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
            showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, "SurfaceKeyboard.ShowSignal.v1");
            showWait = ThreadPool.RegisterWaitForSingleObject(showSignal, (_, _) => ui.Post(_ => SetVisible(true), null), null, -1, false);

            settings = TabletSettingsStore.Load();
            zhuyinEngine = ZhuyinEngine.FromResource();
            tabletMonitor = new TabletModeMonitor();
            liftManager = new WindowLiftManager();
            keyPopup = new KeyPopupForm();

            left = new KeyboardPane(OnKeyPress, OnKeyFlick, OnTopBarPress, OnBackspaceWordDelete, OnCursorStep, ShowKeyPopup, HideKeyPopup, OnKeyHoldChar, ShowHoldPopup);
            right = new KeyboardPane(OnKeyPress, OnKeyFlick, OnTopBarPress, OnBackspaceWordDelete, OnCursorStep, ShowKeyPopup, HideKeyPopup, OnKeyHoldChar, ShowHoldPopup);

            settingsMenu = BuildMenu();
            tray = new NotifyIcon
            {
                Icon = CreateTrayIcon(),
                Text = "SurfaceKeyboard — 點擊顯示／收起",
                Visible = true,
                ContextMenuStrip = settingsMenu
            };
            tray.MouseClick += (_, e) =>
            {
                if (e.Button == MouseButtons.Left) SetVisible(!visible);
            };

            invocation = new TouchInvocation(
                show: () =>
                {
                    if (Environment.TickCount64 < suppressAutoShowUntilTicks)
                    {
                        AppendDiag($"{DateTime.Now:HH:mm:ss.fff} [BLOCKED] Post-hide lockout");
                        return;
                    }
                    bool effTablet = tabletMonitor.IsEffectiveTabletMode(settings);
                    if (settings.AutoShow && effTablet)
                    {
                        SetVisible(true);
                        acceptanceForm?.RecordKeyboardShown();
                    }
                    else
                    {
                        AppendDiag($"{DateTime.Now:HH:mm:ss.fff} [BLOCKED] AutoShow={settings.AutoShow}, TabletOverride={settings.TabletModeOverride}, IsSlateMode={tabletMonitor.IsSlateMode}, EffTablet={effTablet}");
                    }
                },
                hideOutside: () =>
                {
                    if (settings.AutoHideOnOutsideTap && visible && customizer is not { Visible: true })
                        SetVisible(false, clearCompositionOnly: true);
                },
                isKeyboardPoint: IsPointInsideKeyboard,
                isKeyboardVisible: () => visible);
            invocation.DiagnosticLog += line => ui.Post(_ => AppendDiag(line), null);

            if (!invocation.Installed)
                tray.Text = "SurfaceKeyboard（請由系統匣手動顯示）";

            tabletMonitor.TabletModeChanged += slate =>
            {
                acceptanceForm?.RefreshEnvironmentStatus();
                if (!slate && settings.TabletModeOnly && settings.TabletModeOverride == "auto" && visible)
                    SetVisible(false);
                else
                    RefreshTarget();
            };
            tabletMonitor.PhysicalKeyboardUsed += () =>
            {
                if (settings.TabletModeOnly && settings.TabletModeOverride == "auto" && visible)
                    SetVisible(false);
            };

            Application.ApplicationExit += (_, _) => liftManager.RestoreAll();
            AppDomain.CurrentDomain.UnhandledException += (_, _) => liftManager.RestoreAll();

            targetTimer.Tick += (_, _) => RefreshTarget();
            RefreshTarget();
            targetTimer.Start();
            if (showOnStart) ui.Post(_ => SetVisible(true), null);
            if (openAcceptance) ui.Post(_ => OpenAcceptanceWindow(), null);
        }

        ContextMenuStrip BuildMenu()
        {
            var menu = new ContextMenuStrip { ShowImageMargin = true };
            var toggleVisible = new ToolStripMenuItem("顯示／收起鍵盤", null, (_, _) => SetVisible(!visible));
            var openCustomizer = new ToolStripMenuItem("微調鍵盤布局…", null, (_, _) => OpenCustomizer());
            var openAcceptance = new ToolStripMenuItem("驗收與觸控診斷…", null, (_, _) => OpenAcceptanceWindow());
            var builtInItem = CheckItem("內建注音候選字列（iPad 風格）", () => settings.BuiltInZhuyin, v =>
            {
                settings.BuiltInZhuyin = v;
                zhuyinEngine.Clear();
                candidateOffset = 0;
                if (visible) LayoutPanes();
            });
            var simplifiedItem = CheckItem("簡體中文輸出（繁⇄簡切換）", () => settings.SimplifiedChinese, v =>
            {
                settings.SimplifiedChinese = v;
                if (visible) LayoutPanes();
            });
            var convertSub = new ToolStripMenuItem("剪貼簿繁簡轉換");
            convertSub.DropDownItems.Add(new ToolStripMenuItem("剪貼簿：繁體 → 簡體", null, (_, _) => ConvertClipboard(toSimplified: true, pasteAfter: false)));
            convertSub.DropDownItems.Add(new ToolStripMenuItem("剪貼簿：簡體 → 繁體", null, (_, _) => ConvertClipboard(toSimplified: false, pasteAfter: false)));
            convertSub.DropDownItems.Add(new ToolStripMenuItem("剪貼簿：繁體 → 簡體並貼上", null, (_, _) => ConvertClipboard(toSimplified: true, pasteAfter: true)));
            convertSub.DropDownItems.Add(new ToolStripMenuItem("剪貼簿：簡體 → 繁體並貼上", null, (_, _) => ConvertClipboard(toSimplified: false, pasteAfter: true)));
            var splitItem = CheckItem("直版左右分離鍵盤", () => settings.PortraitSplit, v =>
            {
                settings.PortraitSplit = v;
                customizer?.SyncFromSettings();
                if (visible) LayoutPanes();
            });
            var liftItem = CheckItem("全寬時自動抬升視窗不遮擋", () => settings.LiftWindowInFullWidth, v =>
            {
                settings.LiftWindowInFullWidth = v;
                customizer?.SyncFromSettings();
                if (visible) LayoutPanes();
            });
            var autoShowItem = CheckItem("手指點擊輸入框時自動顯示", () => settings.AutoShow, v => settings.AutoShow = v);
            var autoHideItem = CheckItem("點選鍵盤外自動收起", () => settings.AutoHideOnOutsideTap, v => settings.AutoHideOnOutsideTap = v);
            var popupItem = CheckItem("按鍵放大彈出氣泡", () => settings.ShowKeyPopup, v => settings.ShowKeyPopup = v);

            var tabletSub = new ToolStripMenuItem("平板模式偵測（Type Cover）");
            var tmAuto = RadioItem("自動偵測拆離／反折", () => settings.TabletModeOverride == "auto", () =>
            {
                settings.TabletModeOnly = true;
                settings.TabletModeOverride = "auto";
                if (visible && !tabletMonitor.IsEffectiveTabletMode(settings)) SetVisible(false);
            });
            var tmForce = RadioItem("永遠視為平板模式", () => settings.TabletModeOverride == "force", () =>
            {
                settings.TabletModeOnly = true;
                settings.TabletModeOverride = "force";
            });
            var tmOff = RadioItem("停用自動觸發（僅手動）", () => settings.TabletModeOverride == "off", () =>
            {
                settings.TabletModeOnly = true;
                settings.TabletModeOverride = "off";
                if (visible) SetVisible(false);
            });
            tabletSub.DropDownItems.AddRange(new ToolStripItem[] { tmAuto, tmForce, tmOff });

            var themeSub = new ToolStripMenuItem("外觀主題");
            var thAuto = RadioItem("跟隨 Windows 深淺色", () => settings.Theme == "auto", () => { settings.Theme = "auto"; customizer?.SyncFromSettings(); if (visible) LayoutPanes(); });
            var thLight = RadioItem("淺色（iPad 霧面）", () => settings.Theme == "light", () => { settings.Theme = "light"; customizer?.SyncFromSettings(); if (visible) LayoutPanes(); });
            var thDark = RadioItem("深色（iPad 深灰）", () => settings.Theme == "dark", () => { settings.Theme = "dark"; customizer?.SyncFromSettings(); if (visible) LayoutPanes(); });
            themeSub.DropDownItems.AddRange(new ToolStripItem[] { thAuto, thLight, thDark });

            var dockSub = new ToolStripMenuItem("底部貼齊模式");
            var dkAuto = RadioItem("自動偵測工作列／平板", () => settings.DockBottomMode == "auto", () => { settings.DockBottomMode = "auto"; customizer?.SyncFromSettings(); UpdateDockArea(lastTarget); if (visible) LayoutPanes(); });
            var dkScreen = RadioItem("永遠貼齊螢幕底緣", () => settings.DockBottomMode == "screen", () => { settings.DockBottomMode = "screen"; customizer?.SyncFromSettings(); UpdateDockArea(lastTarget); if (visible) LayoutPanes(); });
            var dkWork = RadioItem("永遠留在工作列上方", () => settings.DockBottomMode == "workarea", () => { settings.DockBottomMode = "workarea"; customizer?.SyncFromSettings(); UpdateDockArea(lastTarget); if (visible) LayoutPanes(); });
            dockSub.DropDownItems.AddRange(new ToolStripItem[] { dkAuto, dkScreen, dkWork });

            var winTypingItem = new ToolStripMenuItem("關閉 Windows 內建觸控鍵盤（開啟系統設定）", null, (_, _) => LayoutCustomizerForm.OpenWindowsTypingSettings());

            menu.Items.AddRange(new ToolStripItem[]
            {
                toggleVisible,
                openCustomizer,
                openAcceptance,
                new ToolStripSeparator(),
                builtInItem,
                simplifiedItem,
                convertSub,
                splitItem,
                liftItem,
                popupItem,
                new ToolStripSeparator(),
                autoShowItem,
                autoHideItem,
                tabletSub,
                dockSub,
                themeSub,
                winTypingItem,
                new ToolStripSeparator(),
                new ToolStripMenuItem("結束 SurfaceKeyboard", null, (_, _) => ExitThread())
            });

            menu.Opening += (_, _) =>
            {
                toggleVisible.Text = visible ? "收起鍵盤" : "顯示鍵盤";
                builtInItem.Enabled = true;
                autoShowItem.Enabled = invocation.Installed;
                foreach (ToolStripItem item in menu.Items)
                    if (item.Tag is Action sync) sync();
                foreach (ToolStripItem item in tabletSub.DropDownItems)
                    if (item.Tag is Action sync) sync();
                foreach (ToolStripItem item in dockSub.DropDownItems)
                    if (item.Tag is Action sync) sync();
                foreach (ToolStripItem item in themeSub.DropDownItems)
                    if (item.Tag is Action sync) sync();
            };

            menu.Closed += (_, _) =>
            {
                if (lastTarget != IntPtr.Zero) SetForegroundWindow(lastTarget);
            };
            return menu;

            ToolStripMenuItem CheckItem(string text, Func<bool> get, Action<bool> set)
            {
                var item = new ToolStripMenuItem(text) { CheckOnClick = true };
                item.Tag = (Action)(() => item.Checked = get());
                item.Click += (_, _) => { set(item.Checked); TabletSettingsStore.Save(settings); };
                return item;
            }

            ToolStripMenuItem RadioItem(string text, Func<bool> get, Action apply)
            {
                var item = new ToolStripMenuItem(text);
                item.Tag = (Action)(() => item.Checked = get());
                item.Click += (_, _) => { apply(); TabletSettingsStore.Save(settings); };
                return item;
            }
        }

        void OpenCustomizer()
        {
            if (!visible) SetVisible(true);
            customizer ??= new LayoutCustomizerForm(
                settings,
                onSettingsChanged: () =>
                {
                    UpdateDockArea(lastTarget);
                    if (visible) LayoutPanes();
                },
                onPreviewRequest: (useZhuyin, previewPage) =>
                {
                    zhuyin = useZhuyin;
                    page = previewPage;
                    if (!visible) SetVisible(true);
                    else LayoutPanes();
                });
            customizer.SyncFromSettings();
            customizer.PositionTopCenter(area.IsEmpty ? Screen.PrimaryScreen.WorkingArea : area);
            customizer.Show();
            customizer.BringToFront();
        }

        void AppendDiag(string line)
        {
            if (string.IsNullOrEmpty(line)) return;
            recentDiag.Add(line);
            if (recentDiag.Count > 120)
                recentDiag.RemoveRange(0, recentDiag.Count - 120);
            acceptanceForm?.AppendLog(line);
        }

        void OpenAcceptanceWindow()
        {
            if (acceptanceForm == null || acceptanceForm.IsDisposed)
            {
                acceptanceForm = new TouchAcceptanceForm(
                    settings,
                    tabletMonitor,
                    () => visible,
                    show => SetVisible(show),
                    () =>
                    {
                        settings.AutoShow = true;
                        settings.TabletModeOnly = true;
                        settings.TabletModeOverride = "force";
                        TabletSettingsStore.Save(settings);
                        AppendDiag($"{DateTime.Now:HH:mm:ss.fff} [ENV] Switched to AutoShow=true, TabletModeOverride=force");
                    });
                acceptanceForm.SeedHistory(recentDiag);
            }
            acceptanceForm.RefreshEnvironmentStatus();
            acceptanceForm.Show();
            acceptanceForm.BringToFront();
            acceptanceForm.Activate();
        }

        bool IsPointInsideKeyboard(Point screenPt)
        {
            if (customizer is { Visible: true } && customizer.Bounds.Contains(screenPt)) return true;
            if (!visible) return false;
            if (left.Visible && left.Bounds.Contains(screenPt)) return true;
            if (right.Visible && right.Bounds.Contains(screenPt)) return true;
            return false;
        }

        bool UpdateDockArea(IntPtr target)
        {
            bool slate = tabletMonitor.IsSlateMode;
            float dpi = left.IsHandleCreated ? left.DeviceDpi / 96f : 1f;
            Rectangle next = liftManager.GetDockArea(target, slate, dpi, settings.DockBottomMode, out Rectangle nextMonitor);
            monitorBounds = nextMonitor;
            bool nextPortrait = monitorBounds.IsEmpty ? next.Height > next.Width : monitorBounds.Height > monitorBounds.Width;
            if (next != area || slate != lastSlateMode || nextPortrait != portrait)
            {
                lastSlateMode = slate;
                area = next;
                portrait = nextPortrait;
                return true;
            }
            return false;
        }

        void RefreshTarget()
        {
            IntPtr target = Native.Foreground;
            if (target == IntPtr.Zero || target == left.Handle || target == right.Handle || target == keyPopup.Handle ||
                (customizer != null && customizer.IsHandleCreated && target == customizer.Handle))
                return;

            bool targetChanged = target != lastTarget;
            if (targetChanged)
            {
                lastTarget = target;
                zhuyinEngine.ClearClauseContext();
                if (zhuyinEngine.IsComposing)
                {
                    zhuyinEngine.Clear();
                    candidateOffset = 0;
                    if (visible) LayoutPanes();
                }
            }

            int language = (int)(Native.ForegroundLayout().ToInt64() & 0xffff);
            bool changed = false;

            if (language != observedLanguage)
            {
                observedLanguage = language;
                if (!settings.BuiltInZhuyin)
                {
                    englishOverride = false;
                    zhuyin = language == 0x0404;
                    changed = true;
                }
            }

            if (UpdateDockArea(target))
                changed = true;

            if (visible)
            {
                if (changed) LayoutPanes();
                else if (targetChanged)
                {
                    bool systemOverlay = WindowLiftManager.IsSystemSearchOrTaskbarWindow(lastTarget);
                    if (!IsSplitActive && settings.LiftWindowInFullWidth && !systemOverlay)
                        ApplyLiftForCurrentLayout();
                    else if (systemOverlay)
                        liftManager.RestoreAll();
                    EnsureTopmost();
                }
            }
        }

        void SetVisible(bool show, bool clearCompositionOnly = false)
        {
            visible = show;
            if (show)
            {
                RefreshTarget();
                LayoutPanes();
            }
            else
            {
                suppressAutoShowUntilTicks = Environment.TickCount64 + 800;
                invocation.NotifyManualHide();
                keyPopup.HidePopup();
                if (zhuyinEngine.IsComposing)
                {
                    if (!clearCompositionOnly)
                    {
                        string text = zhuyinEngine.CommitAll();
                        if (!string.IsNullOrEmpty(text)) SendUnicodeText(FormatZhuyinOutput(text));
                    }
                    else
                    {
                        zhuyinEngine.Clear();
                    }
                    candidateOffset = 0;
                }
                left.HidePane();
                right.HidePane();
                liftManager.RestoreAll();
                shift = false;
                capsLock = false;
            }
        }

        bool IsSplitActive => portrait && settings.PortraitSplit;

        (int TotalHeight, int BottomInsetPx) ComputeVerticalMetrics()
        {
            float dpi = left.IsHandleCreated ? left.DeviceDpi / 96f : 1f;
            int totalHeight = portrait
                ? Math.Clamp((int)(area.Height * settings.PortraitHeightRatio), 240, 720)
                : Math.Clamp((int)(area.Height * settings.LandscapeHeightRatio), 220, 620);
            int bottomInsetPx = (int)(settings.BottomInsetDp * dpi);
            return (totalHeight, bottomInsetPx);
        }

        void ApplyLiftForCurrentLayout()
        {
            if (area.IsEmpty) return;
            var (totalHeight, bottomInsetPx) = ComputeVerticalMetrics();
            int paneBottom = Math.Max(area.Top + totalHeight, area.Bottom - bottomInsetPx);
            int keyboardTop = paneBottom - totalHeight;
            liftManager.ApplyFullWidthLift(monitorBounds, area, keyboardTop, lastTarget);
        }

        void EnsureTopmost()
        {
            if (!visible) return;
            if (left.Visible && left.IsHandleCreated) Native.SetTopmost(left.Handle, true);
            if (right.Visible && right.IsHandleCreated) Native.SetTopmost(right.Handle, true);
        }

        void LayoutPanes()
        {
            if (area.IsEmpty) UpdateDockArea(lastTarget);
            if (area.IsEmpty) return;
            bool split = IsSplitActive;
            bool dark = settings.IsDarkThemeEffective();
            var rows = TabletLayout.Get(zhuyin, page, split, shift, capsLock, settings.SimplifiedChinese);

            var (totalHeight, bottomInsetPx) = ComputeVerticalMetrics();
            int paneBottom = Math.Max(area.Top + totalHeight, area.Bottom - bottomInsetPx);
            int keyboardTop = paneBottom - totalHeight;
            int width = split ? (int)(area.Width * settings.PortraitSplitWidthRatio) : area.Width;

            var (leftTop, rightTop) = BuildTopBars(split, width);

            left.Bounds = new Rectangle(area.Left, keyboardTop, width, totalHeight);
            left.SetContent(rows.Left, leftTop, shift, capsLock, dark,
                settings.TopBarHeightDp, settings.KeyGapDp, settings.KeyRadiusDp, settings.KeyFontScale, settings.HoldDelayMs);
            left.Show();
            Native.SetTopmost(left.Handle, true);

            if (!split)
            {
                right.HidePane();
                if (settings.LiftWindowInFullWidth && !WindowLiftManager.IsSystemSearchOrTaskbarWindow(lastTarget))
                    liftManager.ApplyFullWidthLift(monitorBounds, area, keyboardTop, lastTarget);
                else
                    liftManager.RestoreAll();
                return;
            }

            liftManager.RestoreAll();
            right.Bounds = new Rectangle(area.Right - width, keyboardTop, width, totalHeight);
            right.SetContent(rows.Right, rightTop, shift, capsLock, dark,
                settings.TopBarHeightDp, settings.KeyGapDp, settings.KeyRadiusDp, settings.KeyFontScale, settings.HoldDelayMs);
            right.Show();
            Native.SetTopmost(right.Handle, true);
        }

        (TopBarItem[] Left, TopBarItem[] Right) BuildTopBars(bool split, int paneWidth)
        {
            float dpi = left.IsHandleCreated ? left.DeviceDpi / 96f : 1f;
            if (settings.BuiltInZhuyin && zhuyinEngine.IsComposing)
            {
                cachedCandidates = zhuyinEngine.GetCandidates(40);
                if (candidateOffset >= cachedCandidates.Count) candidateOffset = 0;
                string preview = FormatZhuyinOutput(zhuyinEngine.GetCompositionPreview());
                int edgePad = (int)(12 * dpi);

                if (!split)
                {
                    var items = new List<TopBarItem>
                    {
                        new(preview, "commit_all", IsBadge: true, FixedWidth: EstimateBadgeWidth(preview, dpi))
                    };
                    if (candidateOffset > 0)
                        items.Add(new TopBarItem("‹", "cand_prev", FixedWidth: (int)(36 * dpi)));

                    int reservedRight = (int)(146 * dpi); // › + ✕ + ▾
                    int used = edgePad + items.Sum(i => i.FixedWidth + (int)(6 * dpi));
                    int avail = Math.Max(0, paneWidth - used - reservedRight);
                    int shown = 0;
                    for (int i = candidateOffset; i < cachedCandidates.Count; i++)
                    {
                        string disp = FormatZhuyinOutput(cachedCandidates[i].Text);
                        int w = EstimateCandidateWidth(disp, dpi);
                        if (w > avail && shown > 0) break;
                        items.Add(new TopBarItem(disp, "cand", CandidateIndex: i, IsPrimary: i == 0, FixedWidth: w));
                        avail -= w + (int)(6 * dpi);
                        shown++;
                    }
                    if (candidateOffset + shown < cachedCandidates.Count)
                        items.Add(new TopBarItem("›", "cand_next", FixedWidth: (int)(36 * dpi)));
                    items.Add(new TopBarItem("✕", "clear_comp", FixedWidth: (int)(40 * dpi)));
                    items.Add(new TopBarItem("▾", "hide", FixedWidth: (int)(44 * dpi)));
                    return (items.ToArray(), Array.Empty<TopBarItem>());
                }
                else
                {
                    var leftItems = new List<TopBarItem>
                    {
                        new(preview, "commit_all", IsBadge: true, FixedWidth: EstimateBadgeWidth(preview, dpi))
                    };
                    if (candidateOffset > 0)
                        leftItems.Add(new TopBarItem("‹", "cand_prev", FixedWidth: (int)(34 * dpi)));
                    int leftAvail = Math.Max(0, paneWidth - edgePad - leftItems.Sum(i => i.FixedWidth + (int)(6 * dpi)));
                    int idx = candidateOffset;
                    while (idx < cachedCandidates.Count)
                    {
                        string disp = FormatZhuyinOutput(cachedCandidates[idx].Text);
                        int w = EstimateCandidateWidth(disp, dpi);
                        if (w > leftAvail && idx > candidateOffset) break;
                        leftItems.Add(new TopBarItem(disp, "cand", CandidateIndex: idx, IsPrimary: idx == 0, FixedWidth: w));
                        leftAvail -= w + (int)(6 * dpi);
                        idx++;
                    }

                    var rightItems = new List<TopBarItem>();
                    int rightReserved = (int)(140 * dpi); // › + ✕ + ▾
                    int rightAvail = Math.Max(0, paneWidth - edgePad - rightReserved);
                    int rightStart = idx;
                    while (idx < cachedCandidates.Count)
                    {
                        string disp = FormatZhuyinOutput(cachedCandidates[idx].Text);
                        int w = EstimateCandidateWidth(disp, dpi);
                        if (w > rightAvail && idx > rightStart) break;
                        rightItems.Add(new TopBarItem(disp, "cand", CandidateIndex: idx, IsPrimary: idx == 0, FixedWidth: w));
                        rightAvail -= w + (int)(6 * dpi);
                        idx++;
                    }
                    if (idx < cachedCandidates.Count)
                        rightItems.Add(new TopBarItem("›", "cand_next", FixedWidth: (int)(34 * dpi)));
                    rightItems.Add(new TopBarItem("✕", "clear_comp", FixedWidth: (int)(38 * dpi)));
                    rightItems.Add(new TopBarItem("▾", "hide", FixedWidth: (int)(40 * dpi)));
                    return (leftItems.ToArray(), rightItems.ToArray());
                }
            }

            var editLeft = split
                ? new[]
                {
                    new TopBarItem("↩", "undo"),
                    new TopBarItem("✂", "cut"),
                    new TopBarItem("📋", "copy"),
                    new TopBarItem("📌", "paste")
                }
                : new[]
                {
                    new TopBarItem("↩ 復原", "undo"),
                    new TopBarItem("✂ 剪下", "cut"),
                    new TopBarItem("📋 複製", "copy"),
                    new TopBarItem("📌 貼上", "paste")
                };
            var toolsRight = new List<TopBarItem>();
            if (portrait)
                toolsRight.Add(new TopBarItem(settings.PortraitSplit ? (split ? "▭" : "▭ 全寬") : "◫ 分離", "toggle_split"));
            toolsRight.Add(new TopBarItem(settings.SimplifiedChinese ? "简" : "繁", "toggle_sc", IsPrimary: settings.SimplifiedChinese, FixedWidth: (int)(46 * dpi)));
            toolsRight.Add(new TopBarItem("⚙", "settings", FixedWidth: (int)(46 * dpi)));
            toolsRight.Add(new TopBarItem("▾", "hide", FixedWidth: (int)(50 * dpi)));

            if (!split)
                return (editLeft.Concat(toolsRight).ToArray(), Array.Empty<TopBarItem>());
            return (editLeft, toolsRight.ToArray());
        }

        int EstimateBadgeWidth(string text, float dpi)
            => Math.Clamp((int)((text.Length * 16 + 26) * dpi * settings.KeyFontScale), (int)(64 * dpi), (int)(220 * dpi));

        int EstimateCandidateWidth(string text, float dpi)
            => Math.Clamp((int)((text.Length * 26 + 30) * dpi * settings.KeyFontScale), (int)(52 * dpi), (int)(210 * dpi));

        void OnTopBarPress(TopBarItem item, KeyboardPane pane, Rectangle bounds)
        {
            switch (item.Action)
            {
                case "hide": SetVisible(false); return;
                case "undo": CommitPendingIfAny(); zhuyinEngine.ClearClauseContext(); SendCtrlShortcut('Z'); return;
                case "cut": CommitPendingIfAny(); zhuyinEngine.ClearClauseContext(); SendCtrlShortcut('X'); return;
                case "copy": CommitPendingIfAny(); SendCtrlShortcut('C'); return;
                case "paste": CommitPendingIfAny(); zhuyinEngine.ClearClauseContext(); SendCtrlShortcut('V'); return;
                case "toggle_split":
                    settings.PortraitSplit = !settings.PortraitSplit;
                    TabletSettingsStore.Save(settings);
                    LayoutPanes();
                    return;
                case "toggle_sc":
                    settings.SimplifiedChinese = !settings.SimplifiedChinese;
                    TabletSettingsStore.Save(settings);
                    LayoutPanes();
                    return;
                case "settings":
                    var pt = pane.PointToScreen(new Point(bounds.Right, bounds.Bottom));
                    settingsMenu.Show(pt, ToolStripDropDownDirection.BelowLeft);
                    return;
                case "clear_comp":
                    zhuyinEngine.Clear();
                    candidateOffset = 0;
                    RefreshTopBarsOnly();
                    return;
                case "commit_all":
                    CommitPendingIfAny();
                    RefreshTopBarsOnly();
                    return;
                case "cand_prev":
                    candidateOffset = Math.Max(0, candidateOffset - 5);
                    RefreshTopBarsOnly();
                    return;
                case "cand_next":
                    if (candidateOffset + 5 < cachedCandidates.Count)
                    {
                        candidateOffset += 5;
                        RefreshTopBarsOnly();
                    }
                    return;
                case "cand":
                    if (item.CandidateIndex >= 0 && item.CandidateIndex < cachedCandidates.Count)
                    {
                        string chosen = zhuyinEngine.SelectCandidate(cachedCandidates[item.CandidateIndex]);
                        candidateOffset = 0;
                        if (!string.IsNullOrEmpty(chosen)) SendUnicodeText(FormatZhuyinOutput(chosen));
                        RefreshTopBarsOnly();
                    }
                    return;
            }
        }

        static bool IsContinuousPunctuation(char c)
            => "，。、？！：；…,.?!:;".IndexOf(c) >= 0;

        void RefreshTopBarsOnly()
        {
            if (!visible || area.IsEmpty) return;
            bool split = IsSplitActive;
            int width = split ? (int)(area.Width * settings.PortraitSplitWidthRatio) : area.Width;
            var (leftTop, rightTop) = BuildTopBars(split, width);
            left.UpdateTopBar(leftTop);
            if (split) right.UpdateTopBar(rightTop);
        }

        void OnKeyPress(TabletKey key)
        {
            switch (key.Action)
            {
                case "hide": SetVisible(false); return;
                case "symbols1": page = KeyboardPage.Symbols1; LayoutPanes(); return;
                case "symbols2": page = KeyboardPage.Symbols2; LayoutPanes(); return;
                case "emoji": page = KeyboardPage.Emoji; LayoutPanes(); return;
                case "letters": page = KeyboardPage.Letters; LayoutPanes(); return;
                case "shift":
                    HandleShiftTap();
                    return;
                case "language":
                    HandleLanguageToggle();
                    return;
                case "backspace":
                    HandleBackspace();
                    return;
                case "space":
                    HandleSpace();
                    return;
                case "enter":
                    HandleEnter();
                    return;
            }

            if (settings.BuiltInZhuyin && zhuyin && page == KeyboardPage.Letters && key.Literal != '\0' && ZhuyinEngine.IsZhuyinChar(key.Literal))
            {
                if (zhuyinEngine.InputPhonabet(key.Literal))
                {
                    candidateOffset = 0;
                    RefreshTopBarsOnly();
                }
                return;
            }

            if (settings.BuiltInZhuyin && zhuyin && zhuyinEngine.IsComposing && key.Literal != '\0' && IsContinuousPunctuation(key.Literal))
            {
                zhuyinEngine.InputPunctuation(key.Literal);
                candidateOffset = 0;
                RefreshTopBarsOnly();
                return;
            }

            if (!string.IsNullOrEmpty(key.Text))
            {
                CommitPendingIfAny();
                zhuyinEngine.ClearClauseContext();
                SendUnicodeText(key.Text);
                return;
            }

            if (settings.BuiltInZhuyin && key.Literal != '\0')
            {
                CommitPendingIfAny();
                char c = key.Literal;
                if (!zhuyin && page == KeyboardPage.Letters && c is >= 'A' and <= 'Z' && !shift && !capsLock)
                    c = char.ToLowerInvariant(c);
                string lit = c.ToString();
                zhuyinEngine.NotifyExternalText(lit);
                SendUnicodeText(lit);
                ClearOneShotShift();
                return;
            }

            if (!settings.BuiltInZhuyin && zhuyin && page == KeyboardPage.Letters && key.VirtualKey > 0)
            {
                SendVirtualKey(key.VirtualKey);
                ClearOneShotShift();
                return;
            }

            if (key.Literal != '\0' || (englishOverride && key.VirtualKey is >= 0x41 and <= 0x5a))
            {
                char ch = key.Literal != '\0'
                    ? key.Literal
                    : (shift || capsLock) ? (char)key.VirtualKey : char.ToLowerInvariant((char)key.VirtualKey);
                string lit = ch.ToString();
                zhuyinEngine.NotifyExternalText(lit);
                SendUnicodeText(lit);
            }
            else if (key.VirtualKey > 0)
            {
                zhuyinEngine.ClearClauseContext();
                SendVirtualKey(key.VirtualKey);
            }
            ClearOneShotShift();
        }

        void OnKeyFlick(TabletKey key)
        {
            CommitPendingIfAny();
            string txt = !string.IsNullOrEmpty(key.FlickText)
                ? key.FlickText
                : key.FlickChar != '\0' ? key.FlickChar.ToString() : "";
            if (!string.IsNullOrEmpty(txt))
            {
                zhuyinEngine.NotifyExternalText(txt);
                SendUnicodeText(txt);
            }
            ClearOneShotShift();
        }

        void OnKeyHoldChar(TabletKey key, char ch)
        {
            CommitPendingIfAny();
            string txt = ch.ToString();
            zhuyinEngine.NotifyExternalText(txt);
            SendUnicodeText(txt);
            ClearOneShotShift();
        }

        void HandleShiftTap()
        {
            if (zhuyin && page == KeyboardPage.Letters)
            {
                if (settings.BuiltInZhuyin)
                    HandleLanguageToggle();
                else
                    SendVirtualKey(VK.LShift);
                return;
            }

            var now = DateTime.UtcNow;
            if (capsLock)
            {
                capsLock = false;
                shift = false;
            }
            else if (shift && (now - lastShiftTapUtc).TotalMilliseconds <= 420)
            {
                capsLock = true;
                shift = false;
            }
            else
            {
                shift = !shift;
            }
            lastShiftTapUtc = now;
            LayoutPanes();
        }

        void ClearOneShotShift()
        {
            if (shift && !capsLock)
            {
                shift = false;
                LayoutPanes();
            }
        }

        void HandleLanguageToggle()
        {
            if (settings.BuiltInZhuyin)
            {
                CommitPendingIfAny();
                zhuyin = !zhuyin;
                zhuyinEngine.ClearClauseContext();
                page = KeyboardPage.Letters;
                shift = false;
                capsLock = false;
                LayoutPanes();
                return;
            }

            if (zhuyin)
            {
                englishOverride = !RequestLanguage(0x0409);
                zhuyin = false;
            }
            else if (observedLanguage == 0x0404)
            {
                englishOverride = false;
                zhuyin = true;
            }
            else if (!RequestLanguage(0x0404))
            {
                tray.ShowBalloonTip(2500, "SurfaceKeyboard", "請在 Windows 新增並選取微軟注音，或於設定改用內建注音。", ToolTipIcon.Info);
            }
            page = KeyboardPage.Letters;
            shift = false;
            capsLock = false;
            LayoutPanes();
        }

        void HandleBackspace()
        {
            if (settings.BuiltInZhuyin && zhuyinEngine.Backspace())
            {
                candidateOffset = 0;
                RefreshTopBarsOnly();
                return;
            }
            zhuyinEngine.PopClauseContextChar();
            SendVirtualKey(VK.Back);
        }

        void OnBackspaceWordDelete()
        {
            if (settings.BuiltInZhuyin && zhuyinEngine.IsComposing)
            {
                zhuyinEngine.Clear();
                candidateOffset = 0;
                RefreshTopBarsOnly();
                return;
            }
            zhuyinEngine.ClearClauseContext();
            SendCtrlShortcut(VK.Back);
        }

        void HandleSpace()
        {
            if (settings.BuiltInZhuyin && zhuyin && page == KeyboardPage.Letters)
            {
                string committed = zhuyinEngine.InputSpace();
                candidateOffset = 0;
                if (committed != null) SendUnicodeText(FormatZhuyinOutput(committed));
                RefreshTopBarsOnly();
                return;
            }
            CommitPendingIfAny();
            SendUnicodeText(" ");
        }

        void HandleEnter()
        {
            if (settings.BuiltInZhuyin && zhuyinEngine.IsComposing)
            {
                string committed = zhuyinEngine.CommitAll();
                candidateOffset = 0;
                if (!string.IsNullOrEmpty(committed)) SendUnicodeText(FormatZhuyinOutput(committed));
                RefreshTopBarsOnly();
                return;
            }
            zhuyinEngine.ClearClauseContext();
            SendVirtualKey(VK.Enter);
        }

        void OnCursorStep(int delta)
        {
            if (delta == 0) return;
            zhuyinEngine.ClearClauseContext();
            int vk = delta < 0 ? VK.Left : VK.Right;
            int count = Math.Abs(delta);
            var events = new List<KeyEv>(count * 2);
            Injector.AppendTap(events, vk, count);
            SendBatch(events);
        }

        void CommitPendingIfAny()
        {
            if (!settings.BuiltInZhuyin || !zhuyinEngine.IsComposing) return;
            string committed = zhuyinEngine.CommitAll();
            candidateOffset = 0;
            if (!string.IsNullOrEmpty(committed)) SendUnicodeText(FormatZhuyinOutput(committed));
            if (visible) RefreshTopBarsOnly();
        }

        string FormatZhuyinOutput(string text)
            => settings.SimplifiedChinese ? ChineseConverter.ToSimplified(text) : text;

        void ConvertClipboard(bool toSimplified, bool pasteAfter)
        {
            try
            {
                if (!Clipboard.ContainsText()) return;
                string src = Clipboard.GetText();
                if (string.IsNullOrEmpty(src)) return;
                string converted = ChineseConverter.Convert(src, toSimplified);
                Clipboard.SetText(converted);
                if (pasteAfter)
                {
                    _ = System.Threading.Tasks.Task.Delay(70).ContinueWith(_ => ui.Post(__ =>
                    {
                        if (lastTarget != IntPtr.Zero) SetForegroundWindow(lastTarget);
                        CommitPendingIfAny();
                        zhuyinEngine.ClearClauseContext();
                        SendCtrlShortcut('V');
                    }, null));
                }
            }
            catch { }
        }

        void ShowKeyPopup(KeyboardPane pane, Rectangle bounds, TabletKey key, bool flickActive)
        {
            if (!settings.ShowKeyPopup) return;
            string flick = !string.IsNullOrEmpty(key.FlickText)
                ? key.FlickText
                : key.FlickChar != '\0' ? key.FlickChar.ToString() : "";
            keyPopup.ShowKey(pane, bounds, key.Label, flick, flickActive, settings.IsDarkThemeEffective());
        }

        void ShowHoldPopup(KeyboardPane pane, Rectangle bounds, TabletKey key, int selection)
        {
            keyPopup.ShowHoldChoices(
                pane,
                bounds,
                key.HoldLeftChar != '\0' ? key.HoldLeftChar.ToString() : "",
                key.Label,
                key.HoldRightChar != '\0' ? key.HoldRightChar.ToString() : "",
                selection,
                settings.IsDarkThemeEffective());
        }

        void HideKeyPopup() => keyPopup.HidePopup();

        static void SendUnicodeText(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            var events = new List<KeyEv>(text.Length * 2);
            foreach (char ch in text)
            {
                events.Add(new KeyEv { unicode = ch });
                events.Add(new KeyEv { unicode = ch, up = true });
            }
            SendBatch(events);
        }

        void SendVirtualKey(int vk)
        {
            var events = new List<KeyEv>(4);
            bool shifted = shift || capsLock;
            if (shifted && vk is >= 0x41 and <= 0x5A) events.Add(KeyEv.Down(VK.LShift));
            Injector.AppendTap(events, vk);
            if (shifted && vk is >= 0x41 and <= 0x5A) events.Add(KeyEv.Up(VK.LShift));
            SendBatch(events);
        }

        static void SendCtrlShortcut(int vk)
        {
            SendBatch(new List<KeyEv>
            {
                KeyEv.Down(VK.LCtrl),
                KeyEv.Down(vk),
                KeyEv.Up(vk),
                KeyEv.Up(VK.LCtrl)
            });
        }

        static void SendBatch(List<KeyEv> events)
        {
            if (events.Count == 0) return;
            if (Native.Send(events.ToArray()) != events.Count)
                Debug.Log("SurfaceKeyboard: incomplete SendInput batch");
        }

        static bool RequestLanguage(int language)
        {
            var layouts = new IntPtr[GetKeyboardLayoutList(0, null)];
            int count = GetKeyboardLayoutList(layouts.Length, layouts);
            foreach (IntPtr hkl in layouts.Take(count))
                if ((hkl.ToInt64() & 0xffff) == language)
                    return PostMessage(Native.Foreground, 0x0050, IntPtr.Zero, hkl);
            return false;
        }

        static Icon CreateTrayIcon()
        {
            using var bmp = new Bitmap(32, 32);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using var bg = new SolidBrush(Color.FromArgb(0, 122, 255));
                using var path = new GraphicsPath();
                path.AddArc(2, 4, 8, 8, 180, 90);
                path.AddArc(22, 4, 8, 8, 270, 90);
                path.AddArc(22, 20, 8, 8, 0, 90);
                path.AddArc(2, 20, 8, 8, 90, 90);
                path.CloseFigure();
                g.FillPath(bg, path);
                using var key = new SolidBrush(Color.White);
                for (int r = 0; r < 2; r++)
                    for (int c = 0; c < 4; c++)
                        g.FillRectangle(key, 6 + c * 5, 9 + r * 5, 3, 3);
                g.FillRectangle(key, 9, 20, 14, 3);
            }
            return Icon.FromHandle(bmp.GetHicon());
        }

        [DllImport("user32.dll")] static extern int GetKeyboardLayoutList(int count, [Out] IntPtr[] layouts);
        [DllImport("user32.dll")] static extern bool PostMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hwnd);

        protected override void ExitThreadCore()
        {
            targetTimer.Dispose();
            showWait?.Unregister(null);
            showSignal?.Dispose();
            invocation.Dispose();
            tabletMonitor.Dispose();
            liftManager.Dispose();
            customizer?.Dispose();
            acceptanceForm?.Dispose();
            keyPopup.Dispose();
            tray.Visible = false;
            settingsMenu.Dispose();
            tray.Dispose();
            left.Dispose();
            right.Dispose();
            base.ExitThreadCore();
        }
    }

    sealed class KeyboardPane : Form
    {
        sealed class ContactState
        {
            public bool IsTopBar;
            public int Index;
            public Point StartPoint;
            public Point LastPoint;
            public bool FlickActive;
            public bool HoldActive;
            public bool HoldDisqualified;
            public int HoldAnchorX;
            public int HoldSelection;
            public bool SpaceCursorMode;
            public float AccumX;
            public bool WordDeleteTriggered;
            public DateTime DownUtc;
            public int RepeatCount;
        }

        readonly Action<TabletKey> onKeyPress;
        readonly Action<TabletKey> onKeyFlick;
        readonly Action<TabletKey, char> onKeyHoldChar;
        readonly Action<TopBarItem, KeyboardPane, Rectangle> onTopBarPress;
        readonly Action onWordDelete;
        readonly Action<int> onCursorStep;
        readonly Action<KeyboardPane, Rectangle, TabletKey, bool> showPopup;
        readonly Action<KeyboardPane, Rectangle, TabletKey, int> showHoldPopup;
        readonly Action hidePopup;

        readonly Dictionary<uint, ContactState> contacts = new();
        readonly List<(Rectangle Bounds, TabletKey Key)> keys = new();
        readonly List<(Rectangle Bounds, TopBarItem Item)> topItems = new();
        readonly System.Windows.Forms.Timer repeatTimer = new() { Interval = 35 };

        TabletKey[][] rows = Array.Empty<TabletKey[]>();
        TopBarItem[] topBar = Array.Empty<TopBarItem>();
        bool shift, capsLock, darkTheme;
        int topBarHeight;
        int topBarHeightDp = 56;
        int keyGapDp = 6;
        int keyRadiusDp = 8;
        float keyFontScale = 1.0f;
        int holdDelayMs = 520;

        public KeyboardPane(
            Action<TabletKey> onKeyPress,
            Action<TabletKey> onKeyFlick = null,
            Action<TopBarItem, KeyboardPane, Rectangle> onTopBarPress = null,
            Action onWordDelete = null,
            Action<int> onCursorStep = null,
            Action<KeyboardPane, Rectangle, TabletKey, bool> showPopup = null,
            Action hidePopup = null,
            Action<TabletKey, char> onKeyHoldChar = null,
            Action<KeyboardPane, Rectangle, TabletKey, int> showHoldPopup = null)
        {
            this.onKeyPress = onKeyPress;
            this.onKeyFlick = onKeyFlick ?? (_ => { });
            this.onKeyHoldChar = onKeyHoldChar ?? ((_, _) => { });
            this.onTopBarPress = onTopBarPress ?? ((_, _, _) => { });
            this.onWordDelete = onWordDelete ?? (() => { });
            this.onCursorStep = onCursorStep ?? (_ => { });
            this.showPopup = showPopup ?? ((_, _, _, _) => { });
            this.showHoldPopup = showHoldPopup ?? ((_, _, _, _) => { });
            this.hidePopup = hidePopup ?? (() => { });

            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            DoubleBuffered = true;
            Font = new Font("Segoe UI", 12f);

            repeatTimer.Tick += OnRepeatTick;
            repeatTimer.Start();
        }

        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= Native.WS_EX_NOACTIVATE | Native.WS_EX_TOOLWINDOW | Native.WS_EX_TOPMOST;
                return cp;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Native.DisablePressAndHold(Handle);
        }

        public void HidePane()
        {
            contacts.Clear();
            hidePopup();
            Hide();
        }

        public void SetRows(TabletKey[][] value, bool shifted)
            => SetContent(value, Array.Empty<TopBarItem>(), shifted, false, false);

        public void UpdateTopBar(TopBarItem[] barItems)
        {
            topBar = barItems ?? Array.Empty<TopBarItem>();
            CalculateTopBar(DpiScale);
            Invalidate(new Rectangle(0, 0, Width, Math.Max(topBarHeight + 4, 1)));
        }

        public void SetContent(
            TabletKey[][] value,
            TopBarItem[] barItems,
            bool shifted,
            bool caps,
            bool dark,
            int topBarDp = 56,
            int gapDp = 6,
            int radiusDp = 8,
            float fontScale = 1.0f,
            int holdDelayMs = 520)
        {
            var nextRows = value ?? Array.Empty<TabletKey[]>();
            bool rowsChanged = rows.Length != nextRows.Length ||
                (rows.Length > 0 && rows.Sum(r => r.Length) != nextRows.Sum(r => r.Length));
            rows = nextRows;
            topBar = barItems ?? Array.Empty<TopBarItem>();
            shift = shifted;
            capsLock = caps;
            darkTheme = dark;
            topBarHeightDp = Math.Clamp(topBarDp, 40, 76);
            keyGapDp = Math.Clamp(gapDp, 2, 12);
            keyRadiusDp = Math.Clamp(radiusDp, 2, 16);
            keyFontScale = Math.Clamp(fontScale, 0.80f, 1.60f);
            this.holdDelayMs = Math.Clamp(holdDelayMs, 300, 900);
            BackColor = darkTheme ? Color.FromArgb(30, 31, 35) : Color.FromArgb(210, 214, 220);
            ForeColor = darkTheme ? Color.FromArgb(245, 247, 250) : Color.FromArgb(20, 22, 26);
            if (rowsChanged) contacts.Clear();
            CalculateLayout();
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (keys != null && rows != null) CalculateLayout();
        }

        float DpiScale => IsHandleCreated ? DeviceDpi / 96f : 1f;

        void CalculateTopBar(float dpi)
        {
            topItems.Clear();
            int padX = Math.Max(4, (int)(6 * dpi));
            topBarHeight = topBar.Length > 0 ? Math.Clamp((int)(topBarHeightDp * dpi), 32, 110) : 0;

            if (topBarHeight > 0 && topBar.Length > 0)
            {
                int gap = Math.Max(4, (int)(6 * dpi));
                int totalFixed = topBar.Sum(t => t.FixedWidth > 0 ? t.FixedWidth : 0);
                int flexCount = topBar.Count(t => t.FixedWidth <= 0);
                int avail = Math.Max(0, Width - padX * 2 - gap * Math.Max(0, topBar.Length - 1) - totalFixed);
                int flexW = flexCount > 0 ? Math.Max(28, avail / flexCount) : 0;
                int x = padX;
                int h = topBarHeight - Math.Max(8, (int)(10 * dpi));
                int y = Math.Max(3, (int)(5 * dpi));
                foreach (var item in topBar)
                {
                    int w = item.FixedWidth > 0 ? Math.Min(item.FixedWidth, Math.Max(28, Width - padX - x)) : flexW;
                    if (w >= 24 && x < Width - padX)
                        topItems.Add((new Rectangle(x, y, w, h), item));
                    x += w + gap;
                }
            }
        }

        void CalculateLayout()
        {
            keys.Clear();
            float dpi = DpiScale;
            CalculateTopBar(dpi);

            if (rows.Length == 0) { Invalidate(); return; }

            int padX = Math.Max(4, (int)(6 * dpi));
            int padY = Math.Max(4, (int)(6 * dpi));
            int bodyTop = topBarHeight + (topBarHeight > 0 ? Math.Max(3, (int)(4 * dpi)) : padY);
            int bodyHeight = Math.Max(40, Height - bodyTop - padY);
            int keyGapX = Math.Max(2, (int)(keyGapDp * dpi));
            int keyGapY = Math.Max(2, (int)((keyGapDp + 1) * dpi));
            int pitch = bodyHeight / rows.Length;
            float maxUnits = rows.Max(row => row.Sum(key => key.Width));
            bool narrow = Width < (int)(620 * dpi);

            for (int r = 0; r < rows.Length; r++)
            {
                var row = rows[r];
                float units = row.Sum(key => key.Width);
                float unit = (Width - padX * 2) / (narrow ? units : maxUnits);
                float x = (Width - units * unit) / 2f;
                int y = bodyTop + r * pitch;
                int h = Math.Max(24, pitch - keyGapY);
                foreach (var key in row)
                {
                    int leftPx = (int)Math.Round(x) + keyGapX / 2;
                    int rightPx = (int)Math.Round(x + key.Width * unit) - keyGapX / 2;
                    keys.Add((new Rectangle(leftPx, y, Math.Max(12, rightPx - leftPx), h), key));
                    x += key.Width * unit;
                }
            }
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float dpi = DpiScale;

            Color primaryBg = darkTheme ? Color.FromArgb(68, 70, 76) : Color.FromArgb(255, 255, 255);
            Color secondaryBg = darkTheme ? Color.FromArgb(46, 48, 54) : Color.FromArgb(174, 180, 191);
            Color accentBg = darkTheme ? Color.FromArgb(10, 132, 255) : Color.FromArgb(0, 122, 255);
            Color pressedBg = darkTheme ? Color.FromArgb(96, 99, 108) : Color.FromArgb(214, 219, 228);
            Color shadowColor = darkTheme ? Color.FromArgb(18, 19, 22) : Color.FromArgb(136, 141, 152);
            Color accentShadow = Color.FromArgb(0, 86, 179);
            Color subColor = darkTheme ? Color.FromArgb(164, 170, 182) : Color.FromArgb(115, 122, 134);
            Color dividerColor = darkTheme ? Color.FromArgb(48, 50, 56) : Color.FromArgb(190, 196, 205);

            if (topBarHeight > 0)
            {
                using var divPen = new Pen(dividerColor, 1f);
                g.DrawLine(divPen, 0, topBarHeight, Width, topBarHeight);
                using var topFont = new Font("Microsoft JhengHei UI", 11.5f * Math.Min(1.15f, keyFontScale), FontStyle.Regular);
                using var candFont = new Font("Microsoft JhengHei UI", 16.5f * keyFontScale, FontStyle.Regular);
                using var candPrimaryFont = new Font("Microsoft JhengHei UI", 17.5f * keyFontScale, FontStyle.Bold);
                using var badgeFont = new Font("Microsoft JhengHei UI", 14f * keyFontScale, FontStyle.Bold);

                for (int i = 0; i < topItems.Count; i++)
                {
                    var (bounds, item) = topItems[i];
                    bool down = contacts.Values.Any(c => c.IsTopBar && c.Index == i);
                    Color pillBg = item.IsBadge
                        ? (darkTheme ? Color.FromArgb(52, 55, 64) : Color.FromArgb(234, 238, 245))
                        : item.IsPrimary
                            ? accentBg
                            : down
                                ? pressedBg
                                : (darkTheme ? Color.FromArgb(44, 46, 52) : Color.FromArgb(232, 236, 241));
                    Color pillFg = item.IsPrimary ? Color.White : ForeColor;

                    using var path = RoundedRect(bounds, Math.Max(6, (int)(8 * dpi)));
                    using var fill = new SolidBrush(pillBg);
                    g.FillPath(fill, path);

                    var fontToUse = item.IsBadge ? badgeFont : item.Action == "cand" ? (item.IsPrimary ? candPrimaryFont : candFont) : topFont;
                    TextRenderer.DrawText(g, item.Label, fontToUse, bounds, pillFg,
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
                }
            }

            int radius = Math.Max(2, (int)(keyRadiusDp * dpi));
            int shadowOffset = Math.Max(1, (int)(1.5f * dpi));
            using var mainFont = new Font("Microsoft JhengHei UI", 19f * keyFontScale, FontStyle.Regular);
            using var specialFont = new Font("Microsoft JhengHei UI", 14f * keyFontScale, FontStyle.Regular);
            using var emojiFont = new Font("Segoe UI Emoji", 21f * keyFontScale, FontStyle.Regular);
            using var subFont = new Font("Segoe UI", Math.Max(9f, 11f * keyFontScale), FontStyle.Regular);

            for (int i = 0; i < keys.Count; i++)
            {
                var (bounds, key) = keys[i];
                ContactState activeContact = contacts.Values.FirstOrDefault(c => !c.IsTopBar && c.Index == i);
                bool down = activeContact != null;
                bool isSpaceSwipe = down && activeContact.SpaceCursorMode;
                bool isShiftLit = key.Action == "shift" && (shift || capsLock);
                bool isAccent = key.Role == KeyRole.Accent || isShiftLit || isSpaceSwipe;

                Color fillCol = down && !isAccent ? pressedBg : isAccent ? accentBg : key.Role == KeyRole.Secondary ? secondaryBg : primaryBg;
                Color shadCol = isAccent ? accentShadow : shadowColor;
                Color txtCol = isAccent ? Color.White : ForeColor;

                var shadowBounds = new Rectangle(bounds.X, bounds.Y + shadowOffset, bounds.Width, bounds.Height);
                using (var spath = RoundedRect(shadowBounds, radius))
                using (var sbrush = new SolidBrush(shadCol))
                    g.FillPath(sbrush, spath);

                using var kpath = RoundedRect(bounds, radius);
                using var kbrush = new SolidBrush(fillCol);
                g.FillPath(kbrush, kpath);

                string label = isSpaceSwipe ? "◄ 游標移動 ►" : key.Label;
                Font useFont = !string.IsNullOrEmpty(key.Text) ? emojiFont : key.Role == KeyRole.Secondary || key.Role == KeyRole.Space ? specialFont : mainFont;
                TextRenderer.DrawText(g, label, useFont, bounds, txtCol,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);

                if (!string.IsNullOrEmpty(key.SubLabel) && !isSpaceSwipe)
                {
                    var subRect = new Rectangle(bounds.X + 4, bounds.Y + (int)(2 * dpi), bounds.Width - (int)(7 * dpi), (int)(18 * dpi));
                    TextRenderer.DrawText(g, key.SubLabel, subFont, subRect, isAccent ? Color.WhiteSmoke : subColor,
                        TextFormatFlags.Right | TextFormatFlags.Top | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
                }
            }
        }

        protected override void WndProc(ref Message message)
        {
            if (message.Msg == 0x0021) { message.Result = (IntPtr)3; return; }
            if (message.Msg is >= 0x0245 and <= 0x0247 || message.Msg == 0x024C)
            {
                uint id = (uint)(message.WParam.ToInt64() & 0xffff);
                bool pointerCanceled = (unchecked((uint)(message.WParam.ToInt64() >> 16)) & 0x8000u) != 0;
                if (message.Msg == 0x024C)
                {
                    CancelContact(id);
                    message.Result = IntPtr.Zero;
                    return;
                }
                long packed = message.LParam.ToInt64();
                Point point = PointToClient(new Point((short)packed, (short)(packed >> 16)));
                if (message.Msg == 0x0246) Start(id, point);
                else if (message.Msg == 0x0245)
                {
                    if (pointerCanceled) CancelContact(id);
                    else MoveContact(id, point);
                }
                else if (message.Msg == 0x0247)
                {
                    if (!pointerCanceled) Finish(id, point);
                    else CancelContact(id);
                }
                message.Result = IntPtr.Zero;
                return;
            }
            base.WndProc(ref message);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left) { Capture = true; Start(0, e.Location); }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (contacts.ContainsKey(0)) MoveContact(0, e.Location);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left) { Finish(0, e.Location); Capture = false; }
        }

        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            if (!Capture) CancelContact(0);
            base.OnMouseCaptureChanged(e);
        }

        void Start(uint id, Point point)
        {
            int topIdx = topItems.FindIndex(t => t.Bounds.Contains(point));
            if (topIdx >= 0)
            {
                contacts[id] = new ContactState
                {
                    IsTopBar = true,
                    Index = topIdx,
                    StartPoint = point,
                    LastPoint = point,
                    DownUtc = DateTime.UtcNow
                };
                Invalidate(topItems[topIdx].Bounds);
                return;
            }

            int keyIdx = keys.FindIndex(k => k.Bounds.Contains(point));
            if (keyIdx < 0 && point.Y >= topBarHeight && keys.Count > 0)
            {
                int snapPad = Math.Max(8, (int)(18 * DpiScale));
                long bestDist = long.MaxValue;
                for (int i = 0; i < keys.Count; i++)
                {
                    var kb = keys[i].Bounds;
                    if (!Rectangle.Inflate(kb, snapPad, snapPad).Contains(point)) continue;
                    long dx = point.X - (kb.Left + kb.Width / 2);
                    long dy = point.Y - (kb.Top + kb.Height / 2);
                    long d = dx * dx + dy * dy;
                    if (d < bestDist)
                    {
                        bestDist = d;
                        keyIdx = i;
                    }
                }
            }
            if (keyIdx < 0) return;

            var (bounds, key) = keys[keyIdx];
            contacts[id] = new ContactState
            {
                IsTopBar = false,
                Index = keyIdx,
                StartPoint = point,
                LastPoint = point,
                DownUtc = DateTime.UtcNow
            };
            Invalidate(bounds);
            if (ShouldShowPopup(key)) showPopup(this, bounds, key, false);
        }

        void MoveContact(uint id, Point point)
        {
            if (!contacts.TryGetValue(id, out var st) || st.IsTopBar) return;
            if (st.Index < 0 || st.Index >= keys.Count) return;

            var (bounds, key) = keys[st.Index];
            float dpi = DpiScale;

            if (key.Action == "space")
            {
                if (!st.SpaceCursorMode && Math.Abs(point.X - st.StartPoint.X) > 20f * dpi)
                {
                    st.SpaceCursorMode = true;
                    st.AccumX = 0;
                    hidePopup();
                    Invalidate(bounds);
                }
                if (st.SpaceCursorMode)
                {
                    st.AccumX += point.X - st.LastPoint.X;
                    float step = 16f * dpi;
                    int steps = 0;
                    while (st.AccumX >= step) { steps++; st.AccumX -= step; }
                    while (st.AccumX <= -step) { steps--; st.AccumX += step; }
                    if (steps != 0) onCursorStep(steps);
                }
                st.LastPoint = point;
                return;
            }

            if (key.Action == "backspace")
            {
                float leftDrag = st.StartPoint.X - point.X;
                if (!st.WordDeleteTriggered && leftDrag > 28f * dpi)
                {
                    st.WordDeleteTriggered = true;
                    st.AccumX = 0;
                    onWordDelete();
                }
                else if (st.WordDeleteTriggered)
                {
                    st.AccumX += st.LastPoint.X - point.X;
                    float step = 45f * dpi;
                    while (st.AccumX >= step)
                    {
                        st.AccumX -= step;
                        onWordDelete();
                    }
                }
                st.LastPoint = point;
                return;
            }

            if (st.HoldActive)
            {
                float dx = point.X - st.HoldAnchorX;
                int nextSel = st.HoldSelection;
                if (key.HoldLeftChar != '\0' && dx <= -22f * dpi) nextSel = -1;
                else if (key.HoldRightChar != '\0' && dx >= 22f * dpi) nextSel = 1;
                else if ((st.HoldSelection == -1 && dx > -12f * dpi) || (st.HoldSelection == 1 && dx < 12f * dpi)) nextSel = 0;

                if (nextSel != st.HoldSelection)
                {
                    st.HoldSelection = nextSel;
                    showHoldPopup(this, bounds, key, nextSel);
                }
                st.LastPoint = point;
                return;
            }

            if (HasHoldChoices(key) &&
                (Math.Abs(point.X - st.StartPoint.X) > 18f * dpi || Math.Abs(point.Y - st.StartPoint.Y) > 18f * dpi))
            {
                st.HoldDisqualified = true;
            }

            if (key.FlickChar != '\0' || !string.IsNullOrEmpty(key.FlickText))
            {
                bool nextFlick = point.Y - st.StartPoint.Y > 18f * dpi;
                if (nextFlick != st.FlickActive)
                {
                    st.FlickActive = nextFlick;
                    if (ShouldShowPopup(key)) showPopup(this, bounds, key, nextFlick);
                }
            }
            st.LastPoint = point;
        }

        void Finish(uint id, Point point)
        {
            if (!contacts.Remove(id, out var st)) return;
            hidePopup();

            if (st.IsTopBar)
            {
                if (st.Index >= 0 && st.Index < topItems.Count)
                {
                    var (bounds, item) = topItems[st.Index];
                    Invalidate(bounds);
                    if (bounds.Contains(point)) onTopBarPress(item, this, bounds);
                }
                return;
            }

            if (st.Index < 0 || st.Index >= keys.Count) return;
            var (kBounds, key) = keys[st.Index];
            Invalidate(kBounds);

            if (st.SpaceCursorMode || st.WordDeleteTriggered) return;
            if (key.Action == "backspace" && st.RepeatCount > 0) return;

            if (st.HoldActive && st.HoldSelection != 0)
            {
                char ch = st.HoldSelection < 0 ? key.HoldLeftChar : key.HoldRightChar;
                if (ch != '\0') onKeyHoldChar(key, ch);
                return;
            }

            if (st.FlickActive)
            {
                onKeyFlick(key);
                return;
            }

            // Generous touch release tolerance around the keycap so fast/rolling thumbs never drop strokes
            int tolPad = Math.Max(12, (int)(32 * DpiScale));
            var tol = Rectangle.Inflate(kBounds, tolPad, tolPad);
            if (tol.Contains(point))
                onKeyPress(key);
        }

        void CancelContact(uint id)
        {
            if (!contacts.Remove(id, out var st)) return;
            hidePopup();
            if (st.IsTopBar && st.Index >= 0 && st.Index < topItems.Count) Invalidate(topItems[st.Index].Bounds);
            else if (!st.IsTopBar && st.Index >= 0 && st.Index < keys.Count) Invalidate(keys[st.Index].Bounds);
        }

        void OnRepeatTick(object sender, EventArgs e)
        {
            if (contacts.Count == 0) return;
            var now = DateTime.UtcNow;
            float dpi = DpiScale;
            foreach (var st in contacts.Values)
            {
                if (st.IsTopBar || st.WordDeleteTriggered || st.Index < 0 || st.Index >= keys.Count) continue;
                var key = keys[st.Index].Key;
                double elapsedMs = (now - st.DownUtc).TotalMilliseconds;

                if (key.Action == "backspace")
                {
                    if (elapsedMs < 450) continue;
                    int expectedRepeats = 1 + (int)((elapsedMs - 450) / 75);
                    if (expectedRepeats > st.RepeatCount)
                    {
                        st.RepeatCount = expectedRepeats;
                        onKeyPress(key);
                    }
                    continue;
                }

                if (HasHoldChoices(key) && !st.HoldActive && !st.HoldDisqualified && !st.FlickActive && elapsedMs >= holdDelayMs)
                {
                    if (Math.Abs(st.LastPoint.X - st.StartPoint.X) <= 18f * dpi &&
                        Math.Abs(st.LastPoint.Y - st.StartPoint.Y) <= 18f * dpi)
                    {
                        st.HoldActive = true;
                        st.HoldAnchorX = st.LastPoint.X;
                        st.HoldSelection = 0;
                        showHoldPopup(this, keys[st.Index].Bounds, key, 0);
                    }
                    else
                    {
                        st.HoldDisqualified = true;
                    }
                }
            }
        }

        static bool HasHoldChoices(TabletKey key)
            => key.HoldLeftChar != '\0' || key.HoldRightChar != '\0';

        static bool ShouldShowPopup(TabletKey key)
            => string.IsNullOrEmpty(key.Action);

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

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                repeatTimer.Stop();
                repeatTimer.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
