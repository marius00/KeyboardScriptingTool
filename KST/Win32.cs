using System;
using System.Runtime.InteropServices;
using System.Text;

namespace KST {
    internal class Win32 {
        // The GetForegroundWindow function returns a handle to the foreground window
        // (the window  with which the user is currently working).
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        public static extern IntPtr GetForegroundWindow();


        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetForegroundWindow(IntPtr hWnd);

        // The GetWindowThreadProcessId function retrieves the identifier of the thread
        // that created the specified window and, optionally, the identifier of the
        // process that created the window.
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        public static extern Int32 GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        // The foreground window is polled continuously (once per tick of the main loop, plus once per
        // key/mouse event), so resolving it must be cheap. Enumerating every process on the machine is
        // not: cache the last answer and only pay for a lookup when the foreground window actually
        // changes. Both the window handle and the pid are part of the key so a recycled pid on a new
        // window can't serve a stale name.
        private static readonly object CacheLock = new object();
        private static IntPtr _cachedHwnd = IntPtr.Zero;
        private static uint _cachedPid;
        private static string _cachedName = "Unknown";

        // Returns the name of the process owning the foreground window.
        public static string GetForegroundProcessName() {
            IntPtr hwnd = GetForegroundWindow();

            // The foreground window can be IntPtr.Zero in certain circumstances,
            // such as when a window is losing activation.
            if (hwnd == IntPtr.Zero)
                return "Unknown";

            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0)
                return "Unknown";

            lock (CacheLock) {
                if (hwnd == _cachedHwnd && pid == _cachedPid)
                    return _cachedName;
            }

            // Cache the result either way, including failures, so an unreadable foreground process
            // doesn't put us back to doing an expensive lookup on every single poll.
            var name = ResolveProcessName(pid);

            lock (CacheLock) {
                _cachedHwnd = hwnd;
                _cachedPid = pid;
                _cachedName = name;
            }

            return name;
        }

        private static string ResolveProcessName(uint pid) {
            // PROCESS_QUERY_LIMITED_INFORMATION exists precisely for this: it can query the image name
            // of a higher-integrity process (e.g. a game started as administrator) without needing to
            // be elevated ourselves.
            IntPtr handle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
            if (handle != IntPtr.Zero) {
                try {
                    var buffer = new StringBuilder(1024);
                    int size = buffer.Capacity;
                    if (QueryFullProcessImageName(handle, 0, buffer, ref size)) {
                        // Match Process.ProcessName: file name without the .exe extension.
                        return System.IO.Path.GetFileNameWithoutExtension(buffer.ToString());
                    }
                }
                finally {
                    CloseHandle(handle);
                }
            }

            // Fall back to the managed lookup for the one process we care about. Still far cheaper
            // than enumerating them all, and it covers whatever OpenProcess refuses.
            try {
                using (var process = System.Diagnostics.Process.GetProcessById((int)pid)) {
                    return process.ProcessName;
                }
            }
            catch (ArgumentException) {
                // Process exited between us reading the pid and looking it up.
                return "Unknown";
            }
            catch (InvalidOperationException) {
                return "Unknown";
            }
        }

        private const uint ProcessQueryLimitedInformation = 0x1000;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr hObject);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool QueryFullProcessImageName(IntPtr hProcess, uint dwFlags, StringBuilder lpExeName, ref int lpdwSize);
    }
}
