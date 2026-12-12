using Serilog;
using System.Runtime.InteropServices;

namespace OLED_Sleeper.Features.MonitorIdleDetection.Services
{
    /// <summary>
    /// Tracks the time since the last real keyboard or mouse input, using the Raw Input API.
    /// </summary>
    /// <remarks>
    /// Windows' own idle timer (GetLastInputInfo) is reset by any HID input device, including ones that
    /// report constantly with no one touching them (for example the Cooler Master MasterHub, which keeps
    /// sending consumer-control reports). This tracker registers only for the keyboard (usage page 0x01,
    /// usage 0x06) and mouse (0x01, 0x02) collections, so media-key, sensor and other HID traffic is never
    /// seen. Devices whose name contains an entry from <see cref="IgnoredDeviceIds"/> are skipped as well.
    /// If raw input cannot be registered, it falls back to GetLastInputInfo.
    /// </remarks>
    internal static class RawInputIdleTracker
    {
        /// <summary>
        /// Substrings of device interface names whose input is ignored (case-insensitive).
        /// VID_2516 is Cooler Master; edit this list to ignore other devices.
        /// </summary>
        public static readonly string[] IgnoredDeviceIds = { "VID_2516" };

        private const int WM_INPUT = 0x00FF;
        private const int WM_INPUT_DEVICE_CHANGE = 0x00FE;
        private const uint RIDEV_INPUTSINK = 0x00000100;
        private const uint RIDEV_DEVNOTIFY = 0x00002000;
        private const uint RID_HEADER = 0x10000005;
        private const uint RIDI_DEVICENAME = 0x20000007;
        private static readonly nint HWND_MESSAGE = new(-3);

        private static readonly object StartLock = new();
        private static readonly Dictionary<nint, bool> IgnoreCache = new();
        private static WndProcDelegate? _wndProc; // kept alive for the window's lifetime
        private static volatile bool _running;
        private static long _lastInputTick = Environment.TickCount64;

        /// <summary>
        /// Starts the tracker on its own message thread. Later calls do nothing.
        /// </summary>
        public static void EnsureStarted()
        {
            if (_running) return;
            lock (StartLock)
            {
                if (_running) return;
                var ready = new ManualResetEventSlim(false);
                var thread = new Thread(() => MessageThread(ready))
                {
                    IsBackground = true,
                    Name = "RawInputIdleTracker"
                };
                thread.SetApartmentState(ApartmentState.STA);
                thread.Start();
                ready.Wait(TimeSpan.FromSeconds(5));
            }
        }

        /// <summary>
        /// Milliseconds since the last keyboard or mouse input from a device that is not ignored.
        /// </summary>
        public static uint GetIdleTimeMilliseconds()
        {
            EnsureStarted();
            if (!_running) return GetLastInputInfoIdle();

            long elapsed = Environment.TickCount64 - Interlocked.Read(ref _lastInputTick);
            return elapsed <= 0 ? 0 : (uint)Math.Min(elapsed, uint.MaxValue);
        }

        private static void MessageThread(ManualResetEventSlim ready)
        {
            try
            {
                _wndProc = WndProc;
                var wc = new WNDCLASSEX
                {
                    cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
                    lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
                    hInstance = GetModuleHandle(null),
                    lpszClassName = "OledSleeperRawInputTracker"
                };
                if (RegisterClassEx(ref wc) == 0)
                    throw new InvalidOperationException($"RegisterClassEx failed ({Marshal.GetLastWin32Error()}).");

                nint hwnd = CreateWindowEx(0, wc.lpszClassName, "", 0, 0, 0, 0, 0, HWND_MESSAGE, 0, wc.hInstance, 0);
                if (hwnd == 0)
                    throw new InvalidOperationException($"CreateWindowEx failed ({Marshal.GetLastWin32Error()}).");

                var devices = new[]
                {
                    new RAWINPUTDEVICE { usUsagePage = 0x01, usUsage = 0x02, dwFlags = RIDEV_INPUTSINK | RIDEV_DEVNOTIFY, hwndTarget = hwnd },
                    new RAWINPUTDEVICE { usUsagePage = 0x01, usUsage = 0x06, dwFlags = RIDEV_INPUTSINK | RIDEV_DEVNOTIFY, hwndTarget = hwnd }
                };
                if (!RegisterRawInputDevices(devices, (uint)devices.Length, (uint)Marshal.SizeOf<RAWINPUTDEVICE>()))
                    throw new InvalidOperationException($"RegisterRawInputDevices failed ({Marshal.GetLastWin32Error()}).");

                Interlocked.Exchange(ref _lastInputTick, Environment.TickCount64);
                _running = true;
                Log.Information("RawInputIdleTracker started; counting keyboard and mouse input only, ignoring {Ids}.",
                    string.Join(", ", IgnoredDeviceIds));
            }
            catch (Exception ex)
            {
                Log.Error(ex, "RawInputIdleTracker could not start; falling back to GetLastInputInfo.");
                ready.Set();
                return;
            }

            ready.Set();
            while (GetMessage(out var msg, 0, 0, 0) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessage(ref msg);
            }
            _running = false;
        }

        private static nint WndProc(nint hwnd, uint msg, nint wParam, nint lParam)
        {
            if (msg == WM_INPUT)
            {
                try
                {
                    uint size = (uint)Marshal.SizeOf<RAWINPUTHEADER>();
                    if (GetRawInputData(lParam, RID_HEADER, out var header, ref size, (uint)Marshal.SizeOf<RAWINPUTHEADER>()) != unchecked((uint)-1)
                        && !IsIgnored(header.hDevice))
                    {
                        Interlocked.Exchange(ref _lastInputTick, Environment.TickCount64);
                    }
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "RawInputIdleTracker failed to read an input event.");
                }
            }
            else if (msg == WM_INPUT_DEVICE_CHANGE)
            {
                lock (IgnoreCache) IgnoreCache.Remove(lParam);
            }
            return DefWindowProc(hwnd, msg, wParam, lParam);
        }

        /// <summary>
        /// Input with no device handle (injected input, remote sessions) is counted as real input.
        /// </summary>
        private static bool IsIgnored(nint device)
        {
            if (device == 0 || IgnoredDeviceIds.Length == 0) return false;
            lock (IgnoreCache)
            {
                if (IgnoreCache.TryGetValue(device, out bool cached)) return cached;
            }

            bool ignored = false;
            uint chars = 0;
            GetRawInputDeviceInfo(device, RIDI_DEVICENAME, 0, ref chars);
            if (chars > 0)
            {
                nint buffer = Marshal.AllocHGlobal((int)chars * 2);
                try
                {
                    if (GetRawInputDeviceInfo(device, RIDI_DEVICENAME, buffer, ref chars) != unchecked((uint)-1))
                    {
                        string name = Marshal.PtrToStringUni(buffer) ?? "";
                        ignored = IgnoredDeviceIds.Any(id => name.Contains(id, StringComparison.OrdinalIgnoreCase));
                        if (ignored) Log.Information("RawInputIdleTracker ignoring input from {Device}.", name);
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }

            lock (IgnoreCache) IgnoreCache[device] = ignored;
            return ignored;
        }

        private static uint GetLastInputInfoIdle()
        {
            var info = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
            return GetLastInputInfo(ref info) ? (uint)Environment.TickCount - info.dwTime : 0;
        }

        #region Native

        private delegate nint WndProcDelegate(nint hwnd, uint msg, nint wParam, nint lParam);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WNDCLASSEX
        {
            public uint cbSize;
            public uint style;
            public nint lpfnWndProc;
            public int cbClsExtra;
            public int cbWndExtra;
            public nint hInstance;
            public nint hIcon;
            public nint hCursor;
            public nint hbrBackground;
            public string? lpszMenuName;
            public string lpszClassName;
            public nint hIconSm;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MSG
        {
            public nint hwnd;
            public uint message;
            public nint wParam;
            public nint lParam;
            public uint time;
            public int ptX;
            public int ptY;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RAWINPUTDEVICE
        {
            public ushort usUsagePage;
            public ushort usUsage;
            public uint dwFlags;
            public nint hwndTarget;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RAWINPUTHEADER
        {
            public uint dwType;
            public uint dwSize;
            public nint hDevice;
            public nint wParam;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct LASTINPUTINFO
        {
            public uint cbSize;
            public uint dwTime;
        }

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern ushort RegisterClassEx(ref WNDCLASSEX lpwcx);

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern nint CreateWindowEx(uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle,
            int x, int y, int nWidth, int nHeight, nint hWndParent, nint hMenu, nint hInstance, nint lpParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern nint DefWindowProc(nint hWnd, uint msg, nint wParam, nint lParam);

        [DllImport("user32.dll")]
        private static extern int GetMessage(out MSG lpMsg, nint hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

        [DllImport("user32.dll")]
        private static extern bool TranslateMessage(ref MSG lpMsg);

        [DllImport("user32.dll")]
        private static extern nint DispatchMessage(ref MSG lpMsg);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool RegisterRawInputDevices(RAWINPUTDEVICE[] pRawInputDevices, uint uiNumDevices, uint cbSize);

        [DllImport("user32.dll")]
        private static extern uint GetRawInputData(nint hRawInput, uint uiCommand, out RAWINPUTHEADER pData, ref uint pcbSize, uint cbSizeHeader);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern uint GetRawInputDeviceInfo(nint hDevice, uint uiCommand, nint pData, ref uint pcbSize);

        [DllImport("user32.dll")]
        private static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern nint GetModuleHandle(string? lpModuleName);

        #endregion
    }
}
