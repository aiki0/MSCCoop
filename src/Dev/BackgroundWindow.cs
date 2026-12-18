using System;
using System.Runtime.InteropServices;

namespace MSCCoop.Dev
{
    /// <summary>
    /// Test instances run on the developer's desktop: they must never steal focus or the mouse.
    /// Every frame: if one of our windows became the foreground window, minimize it without
    /// activating it (focus returns to the developer), and release any cursor clip Unity set
    /// for its cursor lock.
    /// </summary>
    static class BackgroundWindow
    {
        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
        [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr hWnd, int cmd);
        [DllImport("user32.dll")] static extern bool IsIconic(IntPtr hWnd);
        [DllImport("user32.dll")] static extern bool ClipCursor(IntPtr rect);
        [DllImport("kernel32.dll")] static extern uint GetCurrentProcessId();

        const int SW_SHOWMINNOACTIVE = 7;
        static uint myPid;
        static bool failed;

        public static void Guard()
        {
            if (failed) return;
            try
            {
                if (myPid == 0) myPid = GetCurrentProcessId();
                ClipCursor(IntPtr.Zero);
                var fg = GetForegroundWindow();
                if (fg == IntPtr.Zero) return;
                uint pid;
                GetWindowThreadProcessId(fg, out pid);
                if (pid == myPid && !IsIconic(fg)) ShowWindow(fg, SW_SHOWMINNOACTIVE);
            }
            catch (Exception e)
            {
                failed = true;
                Log.Warn("devtest window guard disabled: " + e.Message);
            }
        }
    }
}
