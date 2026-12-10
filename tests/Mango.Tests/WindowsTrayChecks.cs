using System.Runtime.InteropServices;

internal static class WindowsTrayChecks
{
    public static nint CheckIcon(int processId)
    {
        nint window = 0;
        while ((window = FindWindowEx(0, window, null, "Mango notification icon")) != 0)
        {
            GetWindowThreadProcessId(window, out var owner);
            if (owner != processId)
                continue;
            var icon = new IconIdentifier
            {
                Size = (uint)Marshal.SizeOf<IconIdentifier>(), Window = window, Id = 1
            };
            if (Shell_NotifyIconGetRect(in icon, out _) == 0)
                return window;
        }
        throw new InvalidOperationException("The listening Windows Mango process has no registered notification-area icon.");
    }

    public static void CloseIconWindow(nint window)
    {
        const uint close = 0x0010;
        if (!PostMessage(window, close, 0, 0))
            throw new InvalidOperationException("Could not close the test host's notification-area window.");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IconIdentifier
    {
        public uint Size;
        public nint Window;
        public uint Id;
        public Guid Guid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindowEx(nint parent, nint childAfter, string? className, string title);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint GetWindowThreadProcessId(nint window, out uint process);

    [DllImport("user32.dll", EntryPoint = "PostMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(nint window, uint message, nint wParam, nint lParam);

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int Shell_NotifyIconGetRect(in IconIdentifier icon, out Rect rect);
}
