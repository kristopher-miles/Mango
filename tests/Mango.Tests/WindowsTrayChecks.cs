using System.Runtime.InteropServices;
#if WINDOWS
using System.Drawing;
using Mango.Host;
#endif

internal static class WindowsTrayChecks
{
    public static nint CheckIcon(int processId)
    {
#if WINDOWS
        CheckFrames();
#endif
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

#if WINDOWS
    private static void CheckFrames()
    {
        static void Check(bool condition, string name)
        {
            if (!condition)
                throw new InvalidOperationException($"Tray check failed: {name}");
        }

        var history = new TrayHistory();
        void Tick(double usage) => history = history.Advance(LocalRole.Contributor, usage);
        Tick(0.25);
        Tick(1);
        Check(history == new TrayHistory(SlotLevel.Empty, SlotLevel.Half, SlotLevel.Full), "newest sample on the right");
        Tick(1);
        Tick(1);
        Check(history == new TrayHistory(SlotLevel.Full, SlotLevel.Full, SlotLevel.Full), "flat busy graph");
        Check(history.Advance(LocalRole.Leech, 1) == default, "leech clears the graph immediately");
        Tick(0);
        Tick(0);
        Check(history == new TrayHistory(SlotLevel.Full, SlotLevel.Empty, SlotLevel.Empty), "last busy interval still visible");
        Tick(0);
        Check(history == default, "three empty intervals restore the mango");

        foreach (var size in new[] { 16, 20, 24, 32 })
        {
            using var icons = new TrayIcons(size);
            using var logo = Icon.FromHandle(icons.Get(default));
            using var fruit = logo.ToBitmap();
            Check(fruit.Width == size && fruit.GetPixel(0, 0).A == 0 && fruit.GetPixel(size / 2, size / 2).R > 200,
                "transparent mango at the tray's pixel size");
            var levels = Enum.GetValues<SlotLevel>();
            foreach (var left in levels)
            foreach (var middle in levels)
            foreach (var right in levels)
            {
                var frame = new TrayHistory(left, middle, right);
                if (frame == default) continue;
                using var graph = Icon.FromHandle(icons.Get(frame));
                Check(graph.Handle == icons.Get(frame), "reuse the cached graph");
                using var pixels = graph.ToBitmap();
                SlotLevel Read(int x) => pixels.GetPixel(x, size / 4).R > 200 ? SlotLevel.Full :
                    pixels.GetPixel(x, 3 * size / 4).R > 200 ? SlotLevel.Half : SlotLevel.Empty;
                Check(new TrayHistory(Read(size / 5), Read(size / 2), Read(4 * size / 5)) == frame,
                    "rendered bar heights match the three samples");
            }
        }
    }
#endif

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
