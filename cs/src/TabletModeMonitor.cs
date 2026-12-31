using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace GlideKey
{
    // Monitors Windows 11 ConvertibleSlateMode (Type Cover detached or folded back == 0)
    // plus a low-level physical keydown fallback for Surface sleep/wake state desyncs.
    sealed class TabletModeMonitor : IDisposable
    {
        const int SM_CONVERTIBLESLATEMODE = 0x2003;
        const int WM_SETTINGCHANGE = 0x001A;
        const int WH_KEYBOARD_LL = 13;
        const int WM_KEYDOWN = 0x0100;
        const int WM_SYSKEYDOWN = 0x0104;
        const uint LLKHF_INJECTED = 0x00000010;
        const ulong GKTag = 0x474B4559UL;

        readonly SynchronizationContext ui;
        readonly SettingWindow window;
        readonly LowLevelKeyboardProc kbProc;
        readonly IntPtr kbHook;
        volatile bool disposed;

        public event Action<bool> TabletModeChanged;
        public event Action PhysicalKeyboardUsed;

        public bool IsSlateMode => GetSystemMetrics(SM_CONVERTIBLESLATEMODE) == 0;

        public TabletModeMonitor()
        {
            ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
            window = new SettingWindow(OnSettingChanged);
            kbProc = OnLowLevelKey;
            kbHook = SetWindowsHookEx(WH_KEYBOARD_LL, kbProc, GetModuleHandle(null), 0);
        }

        public bool IsEffectiveTabletMode(TabletSettings settings)
        {
            if (settings == null || !settings.TabletModeOnly) return true;
            return settings.TabletModeOverride switch
            {
                "force" => true,
                "off" => false,
                _ => IsSlateMode
            };
        }

        void OnSettingChanged(string area)
        {
            if (disposed) return;
            if (string.Equals(area, "ConvertibleSlateMode", StringComparison.OrdinalIgnoreCase))
            {
                bool slate = IsSlateMode;
                ui.Post(_ =>
                {
                    if (!disposed) TabletModeChanged?.Invoke(slate);
                }, null);
            }
        }

        IntPtr OnLowLevelKey(int code, IntPtr wParam, IntPtr lParam)
        {
            if (code >= 0 && !disposed)
            {
                int msg = wParam.ToInt32();
                if (msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN)
                {
                    var info = Marshal.PtrToStructure<KbdLlHookStruct>(lParam);
                    bool injected = (info.Flags & LLKHF_INJECTED) != 0;
                    if (!injected && info.ExtraInfo.ToUInt64() != GKTag)
                    {
                        ui.Post(_ =>
                        {
                            if (!disposed) PhysicalKeyboardUsed?.Invoke();
                        }, null);
                    }
                }
            }
            return CallNextHookEx(kbHook, code, wParam, lParam);
        }

        public void Dispose()
        {
            disposed = true;
            if (kbHook != IntPtr.Zero) UnhookWindowsHookEx(kbHook);
            window.DestroyHandle();
        }

        sealed class SettingWindow : NativeWindow
        {
            readonly Action<string> onSettingChange;

            public SettingWindow(Action<string> onSettingChange)
            {
                this.onSettingChange = onSettingChange;
                CreateHandle(new CreateParams());
            }

            protected override void WndProc(ref Message m)
            {
                if (m.Msg == WM_SETTINGCHANGE && m.LParam != IntPtr.Zero)
                {
                    string area = Marshal.PtrToStringAuto(m.LParam);
                    if (!string.IsNullOrEmpty(area)) onSettingChange(area);
                }
                base.WndProc(ref m);
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        struct KbdLlHookStruct
        {
            public uint VkCode;
            public uint ScanCode;
            public uint Flags;
            public uint Time;
            public UIntPtr ExtraInfo;
        }

        delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] static extern int GetSystemMetrics(int nIndex);
        [DllImport("user32.dll")] static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);
        [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr hhk);
        [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandle(string lpModuleName);
    }
}
