using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace Mango.Host;

internal enum SlotLevel { Empty, Half, Full }

internal readonly record struct TrayHistory(SlotLevel Left, SlotLevel Middle, SlotLevel Right)
{
    public TrayHistory Advance(LocalRole role, double usage)
    {
        if (role == LocalRole.Leech)
            return default;
        var level = usage switch { <= 0 => SlotLevel.Empty, >= 1 => SlotLevel.Full, _ => SlotLevel.Half };
        return new(Middle, Right, level);
    }
}

internal sealed class TrayIcons(int size) : IDisposable
{
    private readonly Icon logo = Icon.ExtractIcon(typeof(TrayIcons).Assembly.Location, 0, size)
        ?? throw new IOException("Mango could not load its Windows icon.");
    private readonly Dictionary<TrayHistory, nint> graphs = [];

    public nint Get(TrayHistory history)
    {
        if (history == default)
            return logo.Handle;
        // At most 26 nonempty histories, drawn only on first use.
        if (!graphs.TryGetValue(history, out var icon))
            graphs[history] = icon = DrawGraph(history);
        return icon;
    }

    private nint DrawGraph(TrayHistory history)
    {
        using var bitmap = new Bitmap(size, size);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            using var tile = new GraphicsPath();
            tile.AddRoundedRectangle(new Rectangle(0, 0, size, size), new Size(size / 4, size / 4));
            using var background = new SolidBrush(Color.FromArgb(21, 62, 49));
            using var bar = new SolidBrush(Color.FromArgb(255, 190, 72));
            using var tick = new SolidBrush(Color.FromArgb(140, 195, 169));
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.PixelOffsetMode = PixelOffsetMode.Half;
            graphics.FillPath(background, tile);
            graphics.SmoothingMode = SmoothingMode.None;

            // Snap the three columns to device pixels, including at fractional DPI scales.
            int Pixel(int x) => (x * size + 8) / 16;
            void Column(int left, SlotLevel level)
            {
                var top = level switch { SlotLevel.Full => 2, SlotLevel.Half => 8, _ => 13 };
                graphics.FillRectangle(level == SlotLevel.Empty ? tick : bar,
                    Rectangle.FromLTRB(Pixel(left), Pixel(top), Pixel(left + 4), Pixel(14)));
            }
            Column(1, history.Left);
            Column(6, history.Middle);
            Column(11, history.Right);
        }
        return bitmap.GetHicon();
    }

    public void Dispose()
    {
        foreach (var handle in graphs.Values)
            DestroyIcon(handle);
        graphs.Clear();
        logo.Dispose();
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(nint icon);
}
