using System.Runtime.InteropServices;
using System.Windows.Automation;
using System.Windows.Forms;

namespace GlideKey
{
    // A complete HID contact determines intent. UI Automation only checks the release target.
    sealed class TouchInvocation : IDisposable
    {
        const int WH_MOUSE_LL = 14;
        const int WM_INPUT = 0x00FF;
        const int WM_INPUT_DEVICE_CHANGE = 0x00FE;
        const int WM_CANCELMODE = 0x001F;
        const int WM_MOUSEMOVE = 0x0200;
        const int WM_LBUTTONDOWN = 0x0201;
        const int WM_LBUTTONUP = 0x0202;
        const uint LLKHF_INJECTED = 0x00000010;
        const uint GA_ROOT = 2;
        const uint RIDEV_INPUTSINK = 0x00000100;
        const uint RIDEV_DEVNOTIFY = 0x00002000;
        const uint RID_INPUT = 0x10000003;
        const uint RIDI_PREPARSEDDATA = 0x20000005;
        const int HidP_Input = 0;
        const int HIDP_STATUS_SUCCESS = 0x00110000;

        public enum TouchGestureEvent { None, TouchDown, BecameSwipe, QualifiedRelease, SwipeEnd, LongHoldEnd }

        internal sealed class TouchGestureTracker
        {
            public const double MaxTapNormDrift = 0.032;
            public const long MinTapDurationMs = 0;
            public const long MaxTapDurationMs = 600;
            public const long FocusWindowMs = 900;
            public const long HideLockoutMs = 800;

            bool touching;
            bool suppressedContact;
            bool isSwipe;
            double downNx;
            double downNy;
            long downTicks;
            long lastCleanTapTicks;
            long manualHideUntilTicks;

            public bool IsTouching => touching || suppressedContact;
            public bool IsInHideLockout(long nowTicks) => nowTicks < manualHideUntilTicks;

            public void SuppressAfterHide(long nowTicks, long lockoutMs = HideLockoutMs)
            {
                InvalidateContact();
                manualHideUntilTicks = nowTicks + lockoutMs;
            }

            public TouchGestureEvent ProcessFrame(bool tipDown, double nx, double ny, int contactCount, long nowTicks,
                double maxDriftX = MaxTapNormDrift, double maxDriftY = MaxTapNormDrift)
            {
                if (IsInHideLockout(nowTicks) || suppressedContact)
                {
                    suppressedContact = tipDown;
                    isSwipe = false;
                    lastCleanTapTicks = 0;
                    return TouchGestureEvent.None;
                }

                if (!touching)
                {
                    if (!tipDown) return TouchGestureEvent.None;
                    touching = true;
                    lastCleanTapTicks = 0;
                    downNx = nx;
                    downNy = ny;
                    downTicks = nowTicks;
                    if (contactCount > 1)
                    {
                        isSwipe = true;
                        return TouchGestureEvent.BecameSwipe;
                    }
                    isSwipe = false;
                    return TouchGestureEvent.TouchDown;
                }

                if (tipDown)
                {
                    double dx = (nx - downNx) / maxDriftX;
                    double dy = (ny - downNy) / maxDriftY;
                    if (!isSwipe && (contactCount > 1 || dx * dx + dy * dy > 1))
                    {
                        isSwipe = true;
                        return TouchGestureEvent.BecameSwipe;
                    }
                    return TouchGestureEvent.None;
                }

                touching = false;
                if (isSwipe)
                {
                    isSwipe = false;
                    return TouchGestureEvent.SwipeEnd;
                }

                if (nowTicks - downTicks > MaxTapDurationMs)
                {
                    lastCleanTapTicks = 0;
                    return TouchGestureEvent.LongHoldEnd;
                }

                if (nowTicks - downTicks < MinTapDurationMs) return TouchGestureEvent.None;
                lastCleanTapTicks = nowTicks;
                return TouchGestureEvent.QualifiedRelease;
            }

            public bool RecordPromotedTap(long nowTicks)
            {
                if (IsInHideLockout(nowTicks) || suppressedContact || touching) return false;
                isSwipe = false;
                lastCleanTapTicks = nowTicks;
                return true;
            }

            public void InvalidateContact()
            {
                suppressedContact |= touching;
                touching = false;
                isSwipe = false;
                lastCleanTapTicks = 0;
            }

            public bool HasCompletedHold(long nowTicks)
            {
                if (IsInHideLockout(nowTicks) || suppressedContact) return false;
                if (isSwipe) return false;
                if (IsTouching) return false;
                if (lastCleanTapTicks > 0 && nowTicks - lastCleanTapTicks <= FocusWindowMs) return true;
                return false;
            }
        }

        sealed class HidContactSlot
        {
            public ushort TipLinkCol;
            public ushort XLinkCol;
            public ushort YLinkCol;
            public int XMin;
            public int XMax;
            public int YMin;
            public int YMax;
        }

        sealed class HidReportLayout
        {
            public List<HidContactSlot> Slots = new();
            public ushort CountLinkCol;
            public bool HasCount;
        }

        sealed class HidTouchCaps
        {
            public IntPtr PreparsedData;
            public Dictionary<byte, HidReportLayout> Reports = new();
            public bool Valid;
        }

        readonly Action show;
        readonly Action hideOutside;
        readonly Func<System.Drawing.Point, bool> isKeyboardPoint;
        readonly Func<bool> isKeyboardVisible;
        readonly SynchronizationContext ui;
        readonly HookProc callback;
        readonly IntPtr hook;
        readonly RawTouchWindow rawWindow;
        readonly object stateLock = new();
        readonly TouchGestureTracker tracker = new();
        readonly Dictionary<IntPtr, HidTouchCaps> capsCache = new();

        int generation;
        sealed record TapRequest(System.Drawing.Point Point, IntPtr Target, int Generation, bool WasVisible);
        TapRequest completedTap;
        IntPtr contactTarget;
        uint contactStarted;
        double contactDriftX, contactDriftY;
        System.Drawing.Point lastTouchPoint;
        bool hasLastTouchPoint;
        long lastHidFrameTicks;
        bool promoActive;
        bool promoSwiped;
        System.Drawing.Point promoDownPt;
        long promoDownTicks;
        readonly HookProc keyboardCallback;
        readonly IntPtr keyboardHook;
        readonly ForegroundProc foregroundCallback;
        readonly IntPtr foregroundHook;
        readonly LatestProbe<TapRequest> probes;
        double lastHidNx;
        double lastHidNy;
        bool hasLastHidNorm;
        volatile bool disposed;

        public bool Installed => hook != IntPtr.Zero && keyboardHook != IntPtr.Zero &&
            foregroundHook != IntPtr.Zero && rawWindow.Registered;
        internal bool AllowOwnProcessForTest { get; set; }
        public event Action<string> DiagnosticLog;

        public TouchInvocation(
            Action show,
            Action hideOutside,
            Func<System.Drawing.Point, bool> isKeyboardPoint,
            Func<bool> isKeyboardVisible)
        {
            this.show = show;
            this.hideOutside = hideOutside;
            this.isKeyboardPoint = isKeyboardPoint;
            this.isKeyboardVisible = isKeyboardVisible;
            ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
            probes = new LatestProbe<TapRequest>(RunProbe);
            callback = Observe;
            hook = SetWindowsHookEx(WH_MOUSE_LL, callback, GetModuleHandle(null), 0);
            rawWindow = new RawTouchWindow(OnRawInputMessage, OnRawInputInterrupted);

            keyboardCallback = ObserveKeyboard;
            keyboardHook = SetWindowsHookEx(13, keyboardCallback, GetModuleHandle(null), 0);
            foregroundCallback = ObserveForeground;
            foregroundHook = SetWinEventHook(3, 3, IntPtr.Zero, foregroundCallback, 0, 0, 0);
        }

        public void CancelPending() => Interlocked.Increment(ref generation);

        public void NotifyManualHide()
        {
            CancelPending();
            long now = Environment.TickCount64;
            lock (stateLock)
            {
                tracker.SuppressAfterHide(now);
                completedTap = null;
            }
            LogDiag("[HIDE] Manual/auto hide -> cleared tap state & locked invocation for 800ms");
        }

        void LogDiag(string msg)
        {
            var handler = DiagnosticLog;
            if (handler == null) return;
            try
            {
                handler($"{DateTime.Now:HH:mm:ss.fff} {msg}");
            }
            catch { }
        }

        internal static System.Drawing.Point HidNormToScreenPoint(
            double nx,
            double ny,
            System.Drawing.Rectangle bounds,
            ScreenOrientation orientation)
        {
            double cx = Math.Clamp(nx, 0.0, 1.0);
            double cy = Math.Clamp(ny, 0.0, 1.0);
            double sx, sy;
            switch (orientation)
            {
                case ScreenOrientation.Angle90:
                    sx = cy;
                    sy = 1.0 - cx;
                    break;
                case ScreenOrientation.Angle180:
                    sx = 1.0 - cx;
                    sy = 1.0 - cy;
                    break;
                case ScreenOrientation.Angle270:
                    sx = 1.0 - cy;
                    sy = cx;
                    break;
                default:
                    sx = cx;
                    sy = cy;
                    break;
            }
            int x = bounds.Left + (int)Math.Round(Math.Clamp(sx, 0.0, 1.0) * Math.Max(0, bounds.Width - 1));
            int y = bounds.Top + (int)Math.Round(Math.Clamp(sy, 0.0, 1.0) * Math.Max(0, bounds.Height - 1));
            return new System.Drawing.Point(x, y);
        }

        internal static bool ShouldEmitHidLift(int activeTips, int rawCount, int slotCount)
            => activeTips == 0 && (slotCount <= 0 || rawCount <= slotCount);

        internal static bool ShouldInvalidateOnForegroundChange(
            bool isTouching,
            System.Drawing.Rectangle newForegroundRect,
            System.Drawing.Point lastTouchPoint)
        {
            if (isTouching) return false;
            if (!newForegroundRect.IsEmpty && newForegroundRect.Contains(lastTouchPoint)) return false;
            return true;
        }

        void OnRawInputMessage(IntPtr lParam)
        {
            if (disposed || !Installed) return;

            uint size = 0;
            uint headerSize = (uint)Marshal.SizeOf<RAWINPUTHEADER>();
            if (GetRawInputData(lParam, RID_INPUT, IntPtr.Zero, ref size, headerSize) != 0 || size < headerSize + 8)
                return;

            var buf = new byte[size];
            if (GetRawInputData(lParam, RID_INPUT, buf, ref size, headerSize) == uint.MaxValue)
                return;

            IntPtr hDevice = IntPtr.Size == 8
                ? new IntPtr(BitConverter.ToInt64(buf, 8))
                : new IntPtr(BitConverter.ToInt32(buf, 8));

            var caps = GetOrLoadHidCaps(hDevice);
            // Unknown reports cannot certify release. The touch-promoted mouse path
            // can still recognize a completed tap on these devices.
            if (!caps.Valid) return;

            int dwSizeHid = BitConverter.ToInt32(buf, (int)headerSize);
            int dwCount = BitConverter.ToInt32(buf, (int)headerSize + 4);
            if (dwSizeHid <= 0 || dwCount <= 0) return;

            int dataOffset = (int)headerSize + 8;
            var usages = new ushort[16];
            var report = new byte[dwSizeHid];
            for (int i = 0; i < dwCount; i++)
            {
                int off = dataOffset + i * dwSizeHid;
                if (off + dwSizeHid > buf.Length) break;
                Buffer.BlockCopy(buf, off, report, 0, dwSizeHid);

                if (!caps.Reports.TryGetValue(report[0], out var layout) &&
                    !caps.Reports.TryGetValue(0, out layout))
                    continue;

                Volatile.Write(ref lastHidFrameTicks, Environment.TickCount64);

                int activeTips = 0;
                double firstNx = 0, firstNy = 0;
                bool hasFirstXY = false;

                foreach (var slot in layout.Slots)
                {
                    uint usageLen = (uint)usages.Length;
                    bool tipDown = false;
                    if (HidP_GetUsages(HidP_Input, 0x0D, slot.TipLinkCol, usages, ref usageLen, caps.PreparsedData, report, (uint)dwSizeHid) == HIDP_STATUS_SUCCESS)
                    {
                        for (int u = 0; u < (int)usageLen; u++)
                        {
                            if (usages[u] == 0x42) { tipDown = true; break; }
                        }
                    }
                    if (!tipDown) continue;

                    activeTips++;
                    if (!hasFirstXY)
                    {
                        if (ReadSlotXY(slot, caps.PreparsedData, report, (uint)dwSizeHid, out double snx, out double sny))
                        {
                            firstNx = snx;
                            firstNy = sny;
                            hasFirstXY = true;
                        }
                    }
                }

                int rawCount = 0;
                if (layout.HasCount &&
                    HidP_GetUsageValue(HidP_Input, 0x0D, layout.CountLinkCol, 0x54, out uint rc, caps.PreparsedData, report, (uint)dwSizeHid) == HIDP_STATUS_SUCCESS)
                {
                    rawCount = (int)rc;
                }

                if (activeTips > 0)
                {
                    if (!hasFirstXY)
                    {
                        lock (stateLock)
                        {
                            tracker.ProcessFrame(true, 0, 0, 2, Environment.TickCount64);
                            tracker.InvalidateContact();
                        }
                        CancelPending();
                        continue;
                    }

                    lock (stateLock)
                    {
                        lastHidNx = firstNx;
                        lastHidNy = firstNy;
                        hasLastHidNorm = true;
                    }
                    int contactCount = Math.Max(activeTips, rawCount > 0 ? rawCount : 1);
                    OnHidTouchFrame(true, firstNx, firstNy, contactCount);
                }
                else
                {
                    double liftNx, liftNy;
                    bool shouldEmit;
                    lock (stateLock)
                    {
                        shouldEmit = hasLastHidNorm || tracker.IsTouching;
                        liftNx = lastHidNx;
                        liftNy = lastHidNy;
                    }
                    if (!hasLastHidNorm && layout.Slots.Count > 0 &&
                        ReadSlotXY(layout.Slots[0], caps.PreparsedData, report, (uint)dwSizeHid, out double lx, out double ly))
                    {
                        liftNx = lx;
                        liftNy = ly;
                        shouldEmit = true;
                    }
                    if (shouldEmit)
                    {
                        if (!ShouldEmitHidLift(activeTips, rawCount, layout.Slots.Count))
                            InvalidateInput();
                        else
                            OnHidTouchFrame(false, liftNx, liftNy, 0);
                    }
                }
            }
        }

        static bool ReadSlotXY(HidContactSlot slot, IntPtr preparsedData, byte[] report, uint reportLen, out double nx, out double ny)
        {
            nx = 0;
            ny = 0;
            bool okX = HidP_GetUsageValue(HidP_Input, 0x01, slot.XLinkCol, 0x30, out uint rawX, preparsedData, report, reportLen) == HIDP_STATUS_SUCCESS &&
                       slot.XMax > slot.XMin;
            bool okY = HidP_GetUsageValue(HidP_Input, 0x01, slot.YLinkCol, 0x31, out uint rawY, preparsedData, report, reportLen) == HIDP_STATUS_SUCCESS &&
                       slot.YMax > slot.YMin;
            if (okX)
                nx = Math.Clamp((double)((int)rawX - slot.XMin) / (slot.XMax - slot.XMin), 0.0, 1.0);
            if (okY)
                ny = Math.Clamp((double)((int)rawY - slot.YMin) / (slot.YMax - slot.YMin), 0.0, 1.0);
            return okX && okY;
        }

        HidTouchCaps GetOrLoadHidCaps(IntPtr hDevice)
        {
            if (capsCache.TryGetValue(hDevice, out var cached)) return cached;

            var caps = new HidTouchCaps();
            capsCache[hDevice] = caps;
            if (hDevice == IntPtr.Zero) return caps;

            uint pcbSize = 0;
            if (GetRawInputDeviceInfo(hDevice, RIDI_PREPARSEDDATA, IntPtr.Zero, ref pcbSize) != 0 || pcbSize == 0)
                return caps;

            IntPtr preparsed = Marshal.AllocHGlobal((int)pcbSize);
            if (GetRawInputDeviceInfo(hDevice, RIDI_PREPARSEDDATA, preparsed, ref pcbSize) == uint.MaxValue)
            {
                Marshal.FreeHGlobal(preparsed);
                return caps;
            }
            caps.PreparsedData = preparsed;

            if (HidP_GetCaps(preparsed, out var hidCaps) != HIDP_STATUS_SUCCESS)
                return caps;

            var tipColsByReport = new Dictionary<byte, List<ushort>>();
            if (hidCaps.NumberInputButtonCaps > 0)
            {
                ushort bLen = hidCaps.NumberInputButtonCaps;
                var bCaps = new HIDP_BUTTON_CAPS[bLen];
                if (HidP_GetButtonCaps(HidP_Input, bCaps, ref bLen, preparsed) == HIDP_STATUS_SUCCESS)
                {
                    foreach (var bc in bCaps.Take(bLen))
                    {
                        if (bc.UsagePage != 0x0D) continue;
                        bool matchesTip = bc.IsRange != 0
                            ? (bc.UsageMin <= 0x42 && bc.UsageMax >= 0x42)
                            : bc.Usage == 0x42;
                        if (!matchesTip) continue;

                        if (!tipColsByReport.TryGetValue(bc.ReportID, out var cols))
                            tipColsByReport[bc.ReportID] = cols = new List<ushort>();
                        if (!cols.Contains(bc.LinkCollection))
                            cols.Add(bc.LinkCollection);
                    }
                }
            }

            if (tipColsByReport.Count == 0 || hidCaps.NumberInputValueCaps == 0)
            {
                LogDiag($"[HID-CAPS] hDev=0x{hDevice.ToInt64():X} Valid=False (no tip cap)");
                return caps;
            }

            ushort vLen = hidCaps.NumberInputValueCaps;
            var vCaps = new HIDP_VALUE_CAPS[vLen];
            if (HidP_GetValueCaps(HidP_Input, vCaps, ref vLen, preparsed) != HIDP_STATUS_SUCCESS)
                return caps;

            var validVals = vCaps.Take(vLen).Where(vc => vc.IsRange == 0 || vc.UsageMin == vc.UsageMax).ToArray();
            foreach (var (rid, tipLinkCols) in tipColsByReport)
            {
                var rVals = validVals.Where(vc => vc.ReportID == rid).ToArray();
                if (rVals.Length == 0) rVals = validVals;
                var sharedX = rVals.FirstOrDefault(vc => vc.UsagePage == 0x01 && vc.Usage == 0x30 && vc.LogicalMax > vc.LogicalMin);
                var sharedY = rVals.FirstOrDefault(vc => vc.UsagePage == 0x01 && vc.Usage == 0x31 && vc.LogicalMax > vc.LogicalMin);

                var layout = new HidReportLayout();
                foreach (ushort col in tipLinkCols)
                {
                    var vx = rVals.FirstOrDefault(vc => vc.UsagePage == 0x01 && vc.Usage == 0x30 && vc.LinkCollection == col && vc.LogicalMax > vc.LogicalMin);
                    if (vx.LogicalMax <= vx.LogicalMin) vx = sharedX;
                    var vy = rVals.FirstOrDefault(vc => vc.UsagePage == 0x01 && vc.Usage == 0x31 && vc.LinkCollection == col && vc.LogicalMax > vc.LogicalMin);
                    if (vy.LogicalMax <= vy.LogicalMin) vy = sharedY;

                    if (vx.LogicalMax > vx.LogicalMin && vy.LogicalMax > vy.LogicalMin)
                    {
                        layout.Slots.Add(new HidContactSlot
                        {
                            TipLinkCol = col,
                            XLinkCol = vx.LinkCollection,
                            YLinkCol = vy.LinkCollection,
                            XMin = vx.LogicalMin,
                            XMax = vx.LogicalMax,
                            YMin = vy.LogicalMin,
                            YMax = vy.LogicalMax
                        });
                    }
                }

                foreach (var vc in rVals)
                {
                    if (vc.UsagePage == 0x0D && vc.Usage == 0x54 && (rid == 0 || vc.ReportID == rid))
                    {
                        layout.CountLinkCol = vc.LinkCollection;
                        layout.HasCount = true;
                        break;
                    }
                }

                if (layout.Slots.Count > 0)
                    caps.Reports[rid] = layout;
            }

            caps.Valid = caps.Reports.Count > 0;
            LogDiag($"[HID-CAPS] hDev=0x{hDevice.ToInt64():X} Valid={caps.Valid} Reports=[{string.Join(",", caps.Reports.Select(kv => $"{kv.Key}:{kv.Value.Slots.Count}slots"))}]");
            return caps;
        }


        void OnHidTouchFrame(bool tipDown, double nx, double ny, int contactCount)
        {
            long now = Environment.TickCount64;
            var screenBounds = Screen.PrimaryScreen?.Bounds ?? new System.Drawing.Rectangle(0, 0, 1920, 1280);
            var orientation = SystemInformation.ScreenOrientation;
            var point = HidNormToScreenPoint(nx, ny, screenBounds, orientation);
            var target = Native.Foreground;

            TouchGestureEvent gesture;
            bool triggerProbe = false;
            TapRequest tapToEnqueue = null;

            lock (stateLock)
            {
                if (!tracker.IsTouching && tipDown)
                {
                    CancelPending();
                    contactTarget = target;
                    contactStarted = unchecked((uint)now);
                    lastTouchPoint = point;
                    hasLastTouchPoint = true;
                    uint dpi = GetDpiForWindow(rawWindow.Handle);
                    var (x, y) = CalibrateDrift(screenBounds, orientation, dpi);
                    contactDriftX = x;
                    contactDriftY = y;
                    if (!isKeyboardPoint(point))
                        LogDiag($"[HID-DOWN] ({point.X},{point.Y}) fg=0x{target.ToInt64():X}");
                }
                else if (tracker.IsTouching)
                {
                    lastTouchPoint = point;
                    hasLastTouchPoint = true;
                    if (target != IntPtr.Zero && target != contactTarget)
                        contactTarget = target;
                }

                gesture = tracker.ProcessFrame(tipDown, nx, ny, contactCount, now, contactDriftX, contactDriftY);
                if (gesture == TouchGestureEvent.TouchDown && isKeyboardPoint(point))
                {
                    tracker.InvalidateContact();
                }
                else if (gesture == TouchGestureEvent.QualifiedRelease &&
                         !isKeyboardPoint(point) && tracker.HasCompletedHold(now))
                {
                    tapToEnqueue = new TapRequest(point, target, Volatile.Read(ref generation), isKeyboardVisible());
                    completedTap = tapToEnqueue;
                    triggerProbe = true;
                }
            }

            if (gesture == TouchGestureEvent.BecameSwipe)
                LogDiag($"[HID-SWIPE] ({point.X},{point.Y}) contacts={contactCount}");
            else if (gesture == TouchGestureEvent.LongHoldEnd)
                LogDiag($"[HID-LONGHOLD] ({point.X},{point.Y})");
            else if (triggerProbe && tapToEnqueue != null)
            {
                LogDiag($"[HID-TAP] ({point.X},{point.Y}) fg=0x{tapToEnqueue.Target.ToInt64():X} -> probing");
                probes.Enqueue(tapToEnqueue);
            }
        }

        internal static (double X, double Y) CalibrateDrift(
            System.Drawing.Rectangle screen, ScreenOrientation orientation, uint dpi)
        {
            const double maxDriftDip = 24;
            double pixels = maxDriftDip * (dpi == 0 ? 96 : dpi) / 96;
            bool axesSwapped = orientation is ScreenOrientation.Angle90 or ScreenOrientation.Angle270;
            return (pixels / Math.Max(1, (axesSwapped ? screen.Height : screen.Width) - 1),
                    pixels / Math.Max(1, (axesSwapped ? screen.Width : screen.Height) - 1));
        }

        bool IsCurrentTap(TapRequest tap)
        {
            lock (stateLock)
                return !disposed && ReferenceEquals(completedTap, tap) &&
                    tap.Generation == Volatile.Read(ref generation) &&
                    tracker.HasCompletedHold(Environment.TickCount64);
        }

        void InvalidateInput()
        {
            lock (stateLock)
            {
                tracker.InvalidateContact();
                CancelPending();
            }
        }

        void OnRawInputInterrupted(IntPtr device)
        {
            InvalidateInput();
            if (device != IntPtr.Zero && capsCache.Remove(device, out var caps) &&
                caps.PreparsedData != IntPtr.Zero)
                Marshal.FreeHGlobal(caps.PreparsedData);
        }

        IntPtr Observe(int code, IntPtr message, IntPtr data)
        {
            if (code >= 0)
            {
                int msg = message.ToInt32();
                if (msg is WM_LBUTTONDOWN or WM_MOUSEMOVE or WM_LBUTTONUP or 0x0204 or 0x0207 or 0x020A or 0x020B or 0x020E)
                {
                    var info = Marshal.PtrToStructure<MouseInfo>(data);
                    bool promotedTouch = (info.ExtraInfo.ToUInt64() & 0xffffff80) == 0xff515780;
                    if (!promotedTouch)
                    {
                        if (msg != WM_MOUSEMOVE)
                        {
                            lock (stateLock) { promoActive = false; }
                            InvalidateInput();
                        }
                    }
                    else if (msg is WM_LBUTTONDOWN or WM_MOUSEMOVE or WM_LBUTTONUP)
                    {
                        long now = Environment.TickCount64;
                        long lastHid = Volatile.Read(ref lastHidFrameTicks);
                        if (lastHid == 0 || now - lastHid > 1000)
                        {
                            var pt = info.Point;
                            uint dpi = rawWindow.Handle != IntPtr.Zero ? GetDpiForWindow(rawWindow.Handle) : 96u;
                            double maxPx = 24.0 * (dpi == 0 ? 96u : dpi) / 96.0;
                            TapRequest promoTap = null;
                            lock (stateLock)
                            {
                                if (msg == WM_LBUTTONDOWN)
                                {
                                    if (!isKeyboardPoint(pt) && !tracker.IsInHideLockout(now))
                                    {
                                        promoActive = true;
                                        promoSwiped = false;
                                        promoDownPt = pt;
                                        promoDownTicks = now;
                                        contactTarget = Native.Foreground;
                                        contactStarted = unchecked((uint)now);
                                        lastTouchPoint = pt;
                                        hasLastTouchPoint = true;
                                    }
                                    else
                                    {
                                        promoActive = false;
                                    }
                                }
                                else if (msg == WM_MOUSEMOVE && promoActive)
                                {
                                    double dx = pt.X - promoDownPt.X;
                                    double dy = pt.Y - promoDownPt.Y;
                                    if (dx * dx + dy * dy > maxPx * maxPx) promoSwiped = true;
                                }
                                else if (msg == WM_LBUTTONUP && promoActive)
                                {
                                    promoActive = false;
                                    double dx = pt.X - promoDownPt.X;
                                    double dy = pt.Y - promoDownPt.Y;
                                    long dur = now - promoDownTicks;
                                    if (!promoSwiped &&
                                        dx * dx + dy * dy <= maxPx * maxPx &&
                                        dur is >= 0 and <= TouchGestureTracker.MaxTapDurationMs &&
                                        !isKeyboardPoint(pt) &&
                                        tracker.RecordPromotedTap(now))
                                    {
                                        lastTouchPoint = pt;
                                        hasLastTouchPoint = true;
                                        promoTap = new TapRequest(pt, Native.Foreground, Volatile.Read(ref generation), isKeyboardVisible());
                                        completedTap = promoTap;
                                    }
                                }
                            }
                            if (promoTap != null)
                            {
                                LogDiag($"[PROMO-TAP] ({pt.X},{pt.Y}) fg=0x{promoTap.Target.ToInt64():X} -> probing");
                                probes.Enqueue(promoTap);
                            }
                        }
                    }
                }
            }
            return CallNextHookEx(hook, code, message, data);
        }

        IntPtr ObserveKeyboard(int code, IntPtr message, IntPtr data)
        {
            if (code >= 0 && message.ToInt32() is 0x0100 or 0x0104)
            {
                var info = Marshal.PtrToStructure<KbdLlHookStruct>(data);
                if ((info.Flags & LLKHF_INJECTED) == 0)
                    InvalidateInput();
            }
            return CallNextHookEx(keyboardHook, code, message, data);
        }

        void ObserveForeground(IntPtr eventHook, uint eventType, IntPtr hwnd, int objectId,
            int childId, uint eventThread, uint eventTime)
        {
            bool invalidate = false;
            lock (stateLock)
            {
                if (hwnd != contactTarget && unchecked((int)(eventTime - contactStarted)) >= 0)
                {
                    if (!tracker.IsTouching)
                    {
                        var rect = System.Drawing.Rectangle.Empty;
                        if (hasLastTouchPoint && hwnd != IntPtr.Zero && GetWindowRect(hwnd, out var wr))
                            rect = System.Drawing.Rectangle.FromLTRB(wr.Left, wr.Top, wr.Right, wr.Bottom);
                        invalidate = !hasLastTouchPoint || ShouldInvalidateOnForegroundChange(false, rect, lastTouchPoint);
                    }
                }
            }
            if (invalidate)
                InvalidateInput();
        }

        internal static bool SafeRectContains(System.Windows.Rect rect, System.Windows.Point pt, double inflatePx)
        {
            if (rect.IsEmpty) return false;
            if (inflatePx != 0) rect.Inflate(inflatePx, inflatePx);
            return rect.Contains(pt);
        }


        async Task RunProbe(TapRequest tap)
        {
            try
            {
                var point = tap.Point;
                foreach (int delay in new[] { 40, 90, 140, 220 })
                {
                    if (!IsCurrentTap(tap)) return;
                    await Task.Delay(delay).ConfigureAwait(false);
                    if (!IsCurrentTap(tap) || isKeyboardPoint(point)) return;
                    var currentTarget = Native.Foreground;
                    if (currentTarget == IntPtr.Zero) continue;
                    var (probe, detail) = ProbePoint(point, currentTarget, AllowOwnProcessForTest);
                    if (!IsCurrentTap(tap) || probe == ProbeResult.OwnProcess) return;
                    if (!tap.WasVisible && probe == ProbeResult.NotWritable)
                    {
                        LogDiag($"[PROBE-RETRY] ({point.X},{point.Y}) fg=0x{currentTarget.ToInt64():X} -> {detail}");
                        continue;
                    }
                    LogDiag($"[PROBE] ({point.X},{point.Y}) fg=0x{currentTarget.ToInt64():X} -> {probe} ({detail})");
                    ui.Post(_ =>
                    {
                        if (!IsCurrentTap(tap) || currentTarget == IntPtr.Zero ||
                            Native.Foreground != currentTarget || isKeyboardPoint(point)) return;
                        if (probe == ProbeResult.Writable && !isKeyboardVisible())
                        {
                            CancelPending();
                            show();
                        }
                        else if (probe == ProbeResult.NotWritable && tap.WasVisible && isKeyboardVisible())
                        {
                            CancelPending();
                            hideOutside();
                        }
                    }, null);
                    return;
                }
            }
            catch (Exception ex)
            {
                Debug.Log("SurfaceKeyboard: UI Automation query failed: " + ex.GetType().Name);
            }
        }

        // A busy UIA provider may hold the worker, but never consumes the pending slot.
        internal sealed class LatestProbe<T>(Func<T, Task> process) where T : class
        {
            readonly object gate = new();
            T pending;
            Task worker;

            public Task Enqueue(T request)
            {
                lock (gate)
                {
                    pending = request;
                    return worker ??= Task.Run(Drain);
                }
            }

            async Task Drain()
            {
                while (true)
                {
                    T request;
                    lock (gate)
                    {
                        request = pending;
                        pending = null;
                        if (request == null)
                        {
                            worker = null;
                            return;
                        }
                    }
                    await process(request).ConfigureAwait(false);
                }
            }
        }

        enum ProbeResult { Writable, NotWritable, OwnProcess }

        static (ProbeResult Result, string Detail) ProbePoint(System.Drawing.Point point, IntPtr target, bool allowOwnProcess)
        {
            var screenPoint = new System.Windows.Point(point.X, point.Y);
            AutomationElement hit = null;
            ControlType hitCtVal = null;
            string hitCt = "null";
            string hitCls = "";
            int hitPid = 0;
            IntPtr hitHwnd = IntPtr.Zero;

            try
            {
                hit = AutomationElement.FromPoint(screenPoint);
                if (hit != null)
                {
                    var hCur = hit.Current;
                    hitCtVal = hCur.ControlType;
                    hitCt = hitCtVal?.ProgrammaticName ?? "null";
                    hitCls = hCur.ClassName ?? "";
                    hitPid = hCur.ProcessId;
                    if (hCur.NativeWindowHandle != 0)
                        hitHwnd = new IntPtr(hCur.NativeWindowHandle);
                }
            }
            catch { }

            if (!allowOwnProcess && hitPid == Environment.ProcessId)
                return (ProbeResult.OwnProcess, "own hit");

            if (target == IntPtr.Zero) return (ProbeResult.NotWritable, "no foreground");
            _ = GetWindowThreadProcessId(target, out uint process);
            if (!allowOwnProcess && process == Environment.ProcessId)
                return (ProbeResult.OwnProcess, "own foreground");

            AutomationElement focused = null;
            ControlType focCtVal = null;
            string focCt = "null";
            string focCls = "";
            bool focEnabled = false;
            int focPid = 0;
            System.Windows.Rect focRect = System.Windows.Rect.Empty;

            try
            {
                focused = AutomationElement.FocusedElement;
                if (focused != null)
                {
                    var fCur = focused.Current;
                    focEnabled = fCur.IsEnabled;
                    focCtVal = fCur.ControlType;
                    focCt = focCtVal?.ProgrammaticName ?? "null";
                    focCls = fCur.ClassName ?? "";
                    focPid = fCur.ProcessId;
                    try { focRect = fCur.BoundingRectangle; } catch { }
                }
            }
            catch { }

            bool hitBelongsToTarget = hit == null
                || hitPid == process
                || (hitHwnd != IntPtr.Zero && (hitHwnd == target || GetAncestor(hitHwnd, GA_ROOT) == target))
                || (focused != null && focPid == hitPid);

            if (hit != null && (!hitBelongsToTarget || IsNonInputHitControl(hitCtVal)))
                return (ProbeResult.NotWritable, $"non-input hit {hitCt} hitPid={hitPid} fgPid={process}");

            bool hitBlockedReadOnly = false;
            if (hit != null)
            {
                var editableHit = FindEditableAncestor(hit, 10, out hitBlockedReadOnly);
                if (editableHit != null)
                {
                    try
                    {
                        var cur = editableHit.Current;
                        return (ProbeResult.Writable, $"hit/ancestor={cur.ControlType?.ProgrammaticName ?? "null"} '{cur.ClassName}'");
                    }
                    catch
                    {
                        return (ProbeResult.Writable, $"hit/ancestor={hitCt}");
                    }
                }
            }

            if (!hitBlockedReadOnly && focused != null && focEnabled &&
                (focPid == process || (hit != null && focPid == hitPid)))
            {
                if (IsElementEditable(focused) && SafeRectContains(focRect, screenPoint, 16))
                    return (ProbeResult.Writable, $"focused={focCt} '{focCls}'");
            }

            return (ProbeResult.NotWritable, $"focused={focCt} '{focCls}', hit={hitCt} '{hitCls}'");
        }

        static AutomationElement FindEditableAncestor(AutomationElement startElement, int maxDepth, out bool blockedReadOnly)
        {
            blockedReadOnly = false;
            var cur = startElement;
            for (int depth = 0; cur != null && depth <= maxDepth; depth++)
            {
                try
                {
                    if (IsNonInputHitControl(cur.Current.ControlType)) return null;
                    if (IsElementEditable(cur, out bool readOnly)) return cur;
                    if (readOnly) { blockedReadOnly = true; return null; }
                    cur = TreeWalker.RawViewWalker.GetParent(cur);
                }
                catch { break; }
            }
            return null;
        }

        internal static bool IsNonInputHitControl(ControlType ct)
        {
            if (ct == null) return false;
            return ct == ControlType.Button ||
                   ct == ControlType.Hyperlink ||
                   ct == ControlType.TabItem ||
                   ct == ControlType.Tab ||
                   ct == ControlType.MenuItem ||
                   ct == ControlType.Menu ||
                   ct == ControlType.MenuBar ||
                   ct == ControlType.ToolBar ||
                   ct == ControlType.TitleBar ||
                   ct == ControlType.ScrollBar ||
                   ct == ControlType.Thumb ||
                   ct == ControlType.CheckBox ||
                   ct == ControlType.RadioButton ||
                   ct == ControlType.Slider ||
                   ct == ControlType.ListItem ||
                   ct == ControlType.TreeItem ||
                   ct == ControlType.Header ||
                   ct == ControlType.HeaderItem ||
                   ct == ControlType.SplitButton ||
                   ct == ControlType.Image;
        }

        static bool IsKnownRichEditClass(string className)
        {
            if (string.IsNullOrEmpty(className)) return false;
            return className.Contains("RichEdit", StringComparison.OrdinalIgnoreCase) ||
                   className.Contains("Scintilla", StringComparison.OrdinalIgnoreCase);
        }

        internal static bool IsEditableControl(
            ControlType ct,
            bool isEnabled,
            bool isKeyboardFocusable,
            bool? valueReadOnly,
            bool? textReadOnly,
            string className = "")
        {
            if (!isEnabled || ct == null || valueReadOnly == true || textReadOnly == true) return false;
            if (ct == ControlType.Edit)
            {
                return valueReadOnly == false || isKeyboardFocusable;
            }
            if (!isKeyboardFocusable) return false;
            if (ct == ControlType.Document)
                return valueReadOnly == false || textReadOnly == false ||
                       IsKnownRichEditClass(className);
            if (ct == ControlType.ComboBox)
                return valueReadOnly == false;
            if (textReadOnly == false && !IsNonInputHitControl(ct))
                return true;
            return false;
        }

        static bool IsElementEditable(AutomationElement element) => IsElementEditable(element, out _);

        static bool IsElementEditable(AutomationElement element, out bool blocksEditableAncestor)
        {
            blocksEditableAncestor = false;
            if (element == null) return false;
            ControlType ct;
            bool isEnabled, isFocusable;
            string className;
            try
            {
                var cur = element.Current;
                ct = cur.ControlType;
                isEnabled = cur.IsEnabled;
                isFocusable = cur.IsKeyboardFocusable;
                className = cur.ClassName ?? "";
            }
            catch { return false; }

            if (!isEnabled) return false;

            bool? valueReadOnly = null;
            try
            {
                if (element.TryGetCurrentPattern(ValuePattern.Pattern, out object value))
                    valueReadOnly = ((ValuePattern)value).Current.IsReadOnly;
            }
            catch { }

            bool? textReadOnly = null;
            try
            {
                if (element.TryGetCurrentPattern(TextPattern.Pattern, out object textObj))
                {
                    var tp = (TextPattern)textObj;
                    bool? selReadOnly = null;
                    try
                    {
                        var sel = tp.GetSelection();
                        if (sel != null && sel.Length > 0)
                            selReadOnly = sel[0].GetAttributeValue(TextPattern.IsReadOnlyAttribute) as bool?;
                    }
                    catch { }
                    bool? docReadOnly = null;
                    try
                    {
                        docReadOnly = tp.DocumentRange.GetAttributeValue(TextPattern.IsReadOnlyAttribute) as bool?;
                    }
                    catch { }
                    textReadOnly = selReadOnly ?? docReadOnly;
                }
            }
            catch { }

            blocksEditableAncestor = (ct == ControlType.Document || ct == ControlType.Edit ||
                ct == ControlType.Group || ct == ControlType.Custom || ct == ControlType.ComboBox) &&
                (valueReadOnly == true || textReadOnly == true);
            return IsEditableControl(ct, isEnabled, isFocusable, valueReadOnly, textReadOnly, className);
        }

        internal static bool VerifyHidStructSizes()
            => Marshal.SizeOf<HIDP_BUTTON_CAPS>() == 72 &&
               Marshal.SizeOf<HIDP_VALUE_CAPS>() == 72 &&
               Marshal.SizeOf<RAWINPUTHEADER>() == (IntPtr.Size == 8 ? 24 : 16);

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            CancelPending();
            if (hook != IntPtr.Zero) UnhookWindowsHookEx(hook);
            if (keyboardHook != IntPtr.Zero) UnhookWindowsHookEx(keyboardHook);
            if (foregroundHook != IntPtr.Zero) UnhookWinEvent(foregroundHook);
            rawWindow.Dispose();
            foreach (var caps in capsCache.Values)
                if (caps.PreparsedData != IntPtr.Zero) Marshal.FreeHGlobal(caps.PreparsedData);
            capsCache.Clear();
        }

        sealed class RawTouchWindow : NativeWindow, IDisposable
        {
            readonly Action<IntPtr> onRawInput;
            readonly Action<IntPtr> onInterrupted;
            public bool Registered { get; }

            public RawTouchWindow(Action<IntPtr> onRawInput, Action<IntPtr> onInterrupted)
            {
                this.onRawInput = onRawInput;
                this.onInterrupted = onInterrupted;
                CreateHandle(new CreateParams());
                var dev = new RAWINPUTDEVICE[]
                {
                    new()
                    {
                        usUsagePage = 0x0D, // HID Digitizer
                        usUsage = 0x04,     // Touch Screen
                        dwFlags = RIDEV_INPUTSINK | RIDEV_DEVNOTIFY,
                        hwndTarget = Handle
                    }
                };
                Registered = RegisterRawInputDevices(dev, 1, Marshal.SizeOf<RAWINPUTDEVICE>());
            }

            protected override void WndProc(ref Message m)
            {
                if (m.Msg == WM_INPUT)
                    onRawInput(m.LParam);
                else if (m.Msg == WM_INPUT_DEVICE_CHANGE || m.Msg == WM_CANCELMODE)
                    onInterrupted(m.Msg == WM_INPUT_DEVICE_CHANGE ? m.LParam : IntPtr.Zero);
                base.WndProc(ref m);
            }

            public void Dispose() => DestroyHandle();
        }

        [StructLayout(LayoutKind.Sequential)]
        struct RAWINPUTDEVICE
        {
            public ushort usUsagePage;
            public ushort usUsage;
            public uint dwFlags;
            public IntPtr hwndTarget;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct RAWINPUTHEADER
        {
            public uint dwType;
            public uint dwSize;
            public IntPtr hDevice;
            public IntPtr wParam;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct HIDP_CAPS
        {
            public ushort Usage;
            public ushort UsagePage;
            public ushort InputReportByteLength;
            public ushort OutputReportByteLength;
            public ushort FeatureReportByteLength;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)]
            public ushort[] Reserved;
            public ushort NumberLinkCollectionNodes;
            public ushort NumberInputButtonCaps;
            public ushort NumberInputValueCaps;
            public ushort NumberInputDataIndices;
            public ushort NumberOutputButtonCaps;
            public ushort NumberOutputValueCaps;
            public ushort NumberOutputDataIndices;
            public ushort NumberFeatureButtonCaps;
            public ushort NumberFeatureValueCaps;
            public ushort NumberFeatureDataIndices;
        }

        [StructLayout(LayoutKind.Explicit, Size = 72)]
        struct HIDP_BUTTON_CAPS
        {
            [FieldOffset(0)] public ushort UsagePage;
            [FieldOffset(2)] public byte ReportID;
            [FieldOffset(3)] public byte IsAlias;
            [FieldOffset(4)] public ushort BitField;
            [FieldOffset(6)] public ushort LinkCollection;
            [FieldOffset(8)] public ushort LinkUsage;
            [FieldOffset(10)] public ushort LinkUsagePage;
            [FieldOffset(12)] public byte IsRange;
            [FieldOffset(13)] public byte IsStringRange;
            [FieldOffset(14)] public byte IsDesignatorRange;
            [FieldOffset(15)] public byte IsAbsolute;
            [FieldOffset(16)] public ushort ReportCount;
            [FieldOffset(56)] public ushort Usage;
            [FieldOffset(56)] public ushort UsageMin;
            [FieldOffset(58)] public ushort UsageMax;
        }

        [StructLayout(LayoutKind.Explicit, Size = 72)]
        struct HIDP_VALUE_CAPS
        {
            [FieldOffset(0)] public ushort UsagePage;
            [FieldOffset(2)] public byte ReportID;
            [FieldOffset(3)] public byte IsAlias;
            [FieldOffset(4)] public ushort BitField;
            [FieldOffset(6)] public ushort LinkCollection;
            [FieldOffset(8)] public ushort LinkUsage;
            [FieldOffset(10)] public ushort LinkUsagePage;
            [FieldOffset(12)] public byte IsRange;
            [FieldOffset(13)] public byte IsStringRange;
            [FieldOffset(14)] public byte IsDesignatorRange;
            [FieldOffset(15)] public byte IsAbsolute;
            [FieldOffset(16)] public byte HasNull;
            [FieldOffset(18)] public ushort BitSize;
            [FieldOffset(20)] public ushort ReportCount;
            [FieldOffset(40)] public int LogicalMin;
            [FieldOffset(44)] public int LogicalMax;
            [FieldOffset(48)] public int PhysicalMin;
            [FieldOffset(52)] public int PhysicalMax;
            [FieldOffset(56)] public ushort Usage;
            [FieldOffset(56)] public ushort UsageMin;
            [FieldOffset(58)] public ushort UsageMax;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct MouseInfo
        {
            public System.Drawing.Point Point;
            public uint MouseData, Flags, Time;
            public UIntPtr ExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct KbdLlHookStruct
        {
            public uint VkCode, ScanCode, Flags, Time;
            public UIntPtr ExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct RECT { public int Left, Top, Right, Bottom; }

        delegate void ForegroundProc(IntPtr hook, uint eventType, IntPtr hwnd, int objectId, int childId, uint thread, uint time);

        [DllImport("user32.dll")] static extern uint GetDpiForWindow(IntPtr hwnd);
        [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
        [DllImport("user32.dll")] static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr module,
            ForegroundProc callback, uint process, uint thread, uint flags);
        [DllImport("user32.dll")] static extern bool UnhookWinEvent(IntPtr hook);

        delegate IntPtr HookProc(int code, IntPtr message, IntPtr data);
        [DllImport("user32.dll")] static extern IntPtr SetWindowsHookEx(int type, HookProc callback, IntPtr module, uint thread);
        [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);
        [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr hook);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint process);
        [DllImport("user32.dll")] static extern bool RegisterRawInputDevices(RAWINPUTDEVICE[] pRawInputDevices, uint uiNumDevices, int cbSize);
        [DllImport("user32.dll")] static extern uint GetRawInputData(IntPtr hRawInput, uint uiCommand, IntPtr pData, ref uint pcbSize, uint cbSizeHeader);
        [DllImport("user32.dll")] static extern uint GetRawInputData(IntPtr hRawInput, uint uiCommand, [Out] byte[] pData, ref uint pcbSize, uint cbSizeHeader);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern uint GetRawInputDeviceInfo(IntPtr hDevice, uint uiCommand, IntPtr pData, ref uint pcbSize);
        [DllImport("hid.dll")] static extern int HidP_GetCaps(IntPtr preparsedData, out HIDP_CAPS capabilities);
        [DllImport("hid.dll")] static extern int HidP_GetButtonCaps(int reportType, [Out] HIDP_BUTTON_CAPS[] buttonCaps, ref ushort buttonCapsLength, IntPtr preparsedData);
        [DllImport("hid.dll")] static extern int HidP_GetValueCaps(int reportType, [Out] HIDP_VALUE_CAPS[] valueCaps, ref ushort valueCapsLength, IntPtr preparsedData);
        [DllImport("hid.dll")] static extern int HidP_GetUsages(int reportType, ushort usagePage, ushort linkCollection, [Out] ushort[] usageList, ref uint usageLength, IntPtr preparsedData, byte[] report, uint reportLength);
        [DllImport("hid.dll")] static extern int HidP_GetUsageValue(int reportType, ushort usagePage, ushort linkCollection, ushort usage, out uint usageValue, IntPtr preparsedData, byte[] report, uint reportLength);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandle(string name);
    }
}
