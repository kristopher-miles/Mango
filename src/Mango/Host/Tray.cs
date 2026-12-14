using System.Drawing;
using System.Runtime.InteropServices;

namespace Mango.Host;

internal sealed class Tray : NativeWindow, IDisposable
{
    private const uint AddIcon = 0;
    private const uint ModifyIcon = 1;
    private const uint DeleteIcon = 2;
    private const uint FocusIcon = 3;
    private const uint SetIconVersion = 4;
    private const uint NotifyMessage = 0x01;
    private const uint NotifyIcon = 0x02;
    private const uint NotifyTip = 0x04;
    private const uint NotifyInfo = 0x10;
    private const uint ShowTip = 0x80;
    private const int IconMessage = 0x8001;
    private const int ContextMenu = 0x007b;
    private const int DoubleClick = 0x0203;
    private const int KeyboardSelect = 0x0401;
    private readonly int taskbarCreated = RegisterWindowMessage("TaskbarCreated");
    private readonly SnapshotFile<LocalSettings> settings;
    private readonly TrayIcons icons;
    private TrayHistory history;
    private double? peakUsage;
    private ContextMenuStrip? menu;
    private Action? openBrowser;

    public Tray(SnapshotFile<LocalSettings> settings)
    {
        this.settings = settings;
        ApplicationConfiguration.Initialize();
        icons = new TrayIcons(SystemInformation.SmallIconSize.Width);
        CreateHandle(new CreateParams { Caption = "Mango notification icon" });
        if (RegisterIcon())
            return;
        Dispose();
        throw new IOException("Mango could not register its notification-area icon. Launch Mango from the Windows desktop.");
    }

    public void EnsureIcon()
    {
        if (!KeepIcon())
            throw new IOException("Mango could not restore its Windows notification-area icon.");
    }

    public void Run(IHostApplicationLifetime lifetime, Action open, bool openOnStartup, Func<double> sampleSlotUsage)
    {
        using var window = new Control();
        _ = window.Handle;
        using var context = new ApplicationContext();
        using var popup = new ContextMenuStrip();
        menu = popup;
        openBrowser = open;
        popup.Items.Add("Open Mango", null, (_, _) => open());
        var role = popup.Items.Add("");
        popup.Opening += (_, _) => role.Text = settings.Value.Role == LocalRole.Leech
            ? "Prefer contributor mode"
            : "Use leech mode";
        popup.Closed += (_, _) => SendIconMessage(FocusIcon);
        Task<string?>? pendingRoleChange = null;
        role.Click += async (_, _) =>
        {
            role.Enabled = false;
            pendingRoleChange = Task.Run(() => SwitchRoleAsync(settings));
            var error = await pendingRoleChange;
            pendingRoleChange = null;
            role.Enabled = true;
            if (error is not null)
                SendIconMessage(ModifyIcon, flags: NotifyInfo, error: error);
        };
        popup.Items.Add("Quit Mango", null, (_, _) => lifetime.StopApplication());
        bool iconLost = false;
        using var iconCheck = new System.Windows.Forms.Timer { Interval = 2000 };
        iconCheck.Tick += (_, _) =>
        {
            var sample = sampleSlotUsage();
            var next = history.Advance(settings.Value.Role, sample);
            var flags = next != history ? NotifyIcon : 0;
            double? peak = next == default ? null : sample;
            if (peak != peakUsage)
                flags |= NotifyTip | ShowTip;
            history = next;
            peakUsage = peak;
            if (KeepIcon(flags))
                return;
            iconLost = true;
            lifetime.StopApplication();
        };
        using var stop = lifetime.ApplicationStopping.Register(() => window.BeginInvoke(context.ExitThread));
        iconCheck.Start();
        if (openOnStartup)
            open();
        Application.Run(context);
        iconCheck.Stop();
        menu = null;
        openBrowser = null;
        if (pendingRoleChange?.GetAwaiter().GetResult() is { } error)
            Console.Error.WriteLine($"Mango could not save the role: {error}");
        if (iconLost)
            throw new IOException("Mango lost its Windows notification-area icon and could not restore it.");
    }

    protected override void WndProc(ref Message message)
    {
        if (message.Msg == taskbarCreated)
        {
            KeepIcon();
        }
        else if (message.Msg == IconMessage)
        {
            switch (unchecked((ushort)message.LParam.ToInt64()))
            {
                case ContextMenu when menu is not null:
                    var position = message.WParam.ToInt64();
                    SetForegroundWindow(Handle);
                    menu.Show(new Point(unchecked((short)position), unchecked((short)(position >> 16))));
                    return;
                case DoubleClick or KeyboardSelect:
                    openBrowser?.Invoke();
                    return;
            }
        }
        base.WndProc(ref message);
    }

    public void Dispose()
    {
        SendIconMessage(DeleteIcon);
        DestroyHandle();
        icons.Dispose();
    }

    private bool KeepIcon(uint flags = 0) => SendIconMessage(ModifyIcon, flags) || RegisterIcon();

    private bool RegisterIcon()
    {
        if (!SendIconMessage(AddIcon, flags: NotifyMessage | NotifyIcon | NotifyTip | ShowTip))
            return false;
        if (SendIconMessage(SetIconVersion, version: 4))
            return true;
        SendIconMessage(DeleteIcon);
        return false;
    }

    private bool SendIconMessage(uint command, uint flags = 0, uint version = 0, string? error = null)
    {
        var data = new NotifyIconData
        {
            Size = (uint)Marshal.SizeOf<NotifyIconData>(), Window = Handle, Id = 1, Flags = flags,
            Message = IconMessage, Icon = (flags & NotifyIcon) != 0 ? icons.Get(history) : 0, Version = version,
            Tip = (flags & NotifyTip) != 0 && peakUsage.HasValue
                ? $"Mango · {peakUsage:P0} peak local slot usage in the last 2 seconds" : "Mango",
            Info = error, Title = error is null ? null : "Mango could not save the role", InfoFlags = error is null ? 0u : 3u
        };
        return Shell_NotifyIconW(command, in data);
    }

    private static async Task<string?> SwitchRoleAsync(SnapshotFile<LocalSettings> settings)
    {
        try
        {
            await settings.UpdateAsync(current => current with
            {
                Role = current.Role == LocalRole.Leech ? LocalRole.Contributor : LocalRole.Leech
            });
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return error.Message;
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public uint Size;
        public nint Window;
        public uint Id;
        public uint Flags;
        public uint Message;
        public nint Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Tip;
        public uint State;
        public uint StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string? Info;
        public uint Version;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string? Title;
        public uint InfoFlags;
        public Guid Guid;
        public nint BalloonIcon;
    }

    [DllImport("shell32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Shell_NotifyIconW(uint command, in NotifyIconData data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegisterWindowMessage(string name);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint window);
}
