using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace Headroom.App.Services;

/// <summary>Item do menu do ícone da bandeja (Text nulo = separador).</summary>
public sealed record TrayMenuItem(string? Text, Action? OnClick = null, bool IsDefault = false, bool IsEnabled = true)
{
    public static TrayMenuItem Separator { get; } = new((string?)null);
}

/// <summary>
/// Ícone na área de notificação (ao lado do relógio) via Shell_NotifyIcon, sem depender do Windows Forms:
/// clique abre o app, botão direito mostra o menu nativo e avisos aparecem como notificações do Windows.
/// </summary>
public sealed class TrayIcon : IDisposable
{
    private const int CallbackMessage = 0x8000 + 0x48; // WM_APP + n
    private const int IconId = 1;

    private readonly HwndSource _window;
    private readonly int _taskbarCreated;
    private readonly IntPtr _icon;
    private string _tooltip;
    private bool _disposed;

    /// <summary>Clique no ícone ou na notificação.</summary>
    public event EventHandler? Activated;

    /// <summary>Monta o menu na hora do clique com o botão direito (para mostrar o espaço livre atual).</summary>
    public Func<IReadOnlyList<TrayMenuItem>>? MenuBuilder { get; set; }

    public TrayIcon(string tooltip)
    {
        _tooltip = tooltip;

        // Janela de nível superior invisível: recebe os cliques do ícone e a mensagem "TaskbarCreated"
        // (enviada quando o Explorer reinicia; janelas "message-only" não a recebem).
        _window = new HwndSource(new HwndSourceParameters("Headroom.Tray") { Width = 0, Height = 0, WindowStyle = 0 });
        _window.AddHook(WndProc);
        _taskbarCreated = (int)RegisterWindowMessage("TaskbarCreated");
        _icon = LoadAppIcon();
        AddIcon();
    }

    public string Tooltip
    {
        get => _tooltip;
        set
        {
            _tooltip = value;
            var data = NewData(NifTip);
            data.szTip = Truncate(value, 127);
            Shell_NotifyIcon(NimModify, ref data);
        }
    }

    /// <summary>Mostra uma notificação do Windows saindo do ícone.</summary>
    public void ShowBalloon(string title, string text, bool warning = false)
    {
        var data = NewData(NifInfo);
        data.szInfoTitle = Truncate(title, 63);
        data.szInfo = Truncate(text, 255);
        data.dwInfoFlags = warning ? NiifWarning : NiifInfo;
        Shell_NotifyIcon(NimModify, ref data);
    }

    /// <summary>O Windows aceitou o ícone (false, por exemplo, sem Explorer rodando; ele é recriado quando o Explorer voltar).</summary>
    public bool IsShown { get; private set; }

    private void AddIcon()
    {
        var data = NewData(NifMessage | NifIcon | NifTip);
        data.uCallbackMessage = CallbackMessage;
        data.hIcon = _icon;
        data.szTip = Truncate(_tooltip, 127);
        IsShown = Shell_NotifyIcon(NimAdd, ref data);
    }

    private NOTIFYICONDATAW NewData(int flags) => new()
    {
        cbSize = Marshal.SizeOf<NOTIFYICONDATAW>(),
        hWnd = _window.Handle,
        uID = IconId,
        uFlags = flags,
        szTip = string.Empty,
        szInfo = string.Empty,
        szInfoTitle = string.Empty,
    };

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == CallbackMessage)
        {
            switch (lParam.ToInt32() & 0xFFFF)
            {
                case WmLButtonUp:
                case NinBalloonUserClick:
                    Activated?.Invoke(this, EventArgs.Empty);
                    break;
                case WmRButtonUp:
                case WmContextMenu:
                    ShowMenu();
                    break;
            }

            handled = true;
        }
        else if (msg == _taskbarCreated && _taskbarCreated != 0)
        {
            AddIcon(); // o Explorer reiniciou e perdeu os ícones
        }

        return IntPtr.Zero;
    }

    private void ShowMenu()
    {
        var items = MenuBuilder?.Invoke() ?? Array.Empty<TrayMenuItem>();
        if (items.Count == 0)
        {
            return;
        }

        IntPtr menu = CreatePopupMenu();
        try
        {
            for (int i = 0; i < items.Count; i++)
            {
                var item = items[i];
                if (item.Text is null)
                {
                    AppendMenu(menu, MfSeparator, UIntPtr.Zero, null);
                    continue;
                }

                AppendMenu(menu, item.IsEnabled ? MfString : MfString | MfGrayed, (UIntPtr)(i + 1), item.Text.Replace("&", "&&"));
                if (item.IsDefault)
                {
                    SetMenuDefaultItem(menu, (uint)(i + 1), 0);
                }
            }

            GetCursorPos(out var point);
            // Sem isso o menu não fecha ao clicar fora dele (comportamento documentado do Windows).
            SetForegroundWindow(_window.Handle);
            int command = TrackPopupMenuEx(menu, TpmReturnCmd | TpmRightButton | TpmNoNotify, point.X, point.Y, _window.Handle, IntPtr.Zero);
            PostMessage(_window.Handle, 0, IntPtr.Zero, IntPtr.Zero);

            if (command > 0 && command <= items.Count && items[command - 1].IsEnabled)
            {
                items[command - 1].OnClick?.Invoke();
            }
        }
        finally
        {
            DestroyMenu(menu);
        }
    }

    private static IntPtr LoadAppIcon()
    {
        // Tamanho do ícone pequeno do sistema (16 px a 100%, 24 px a 150%…) para não ficar borrado.
        int size = Math.Max(16, GetSystemMetrics(SmCxSmIcon));
        string? exe = Environment.ProcessPath;
        if (exe is not null && SHDefExtractIcon(exe, 0, 0, out var large, out var small, (uint)((size << 16) | 32)) == 0)
        {
            if (large != IntPtr.Zero)
            {
                DestroyIcon(large);
            }

            if (small != IntPtr.Zero)
            {
                return small;
            }
        }

        return LoadIcon(IntPtr.Zero, (IntPtr)32512); // IDI_APPLICATION
    }

    private static string Truncate(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        var data = NewData(0);
        Shell_NotifyIcon(NimDelete, ref data);
        _window.RemoveHook(WndProc);
        _window.Dispose();
        DestroyIcon(_icon);
    }

    // ---------- Win32 ----------

    private const int NimAdd = 0, NimModify = 1, NimDelete = 2;
    private const int NifMessage = 0x1, NifIcon = 0x2, NifTip = 0x4, NifInfo = 0x10;
    private const int NiifInfo = 0x1, NiifWarning = 0x2;
    private const int WmLButtonUp = 0x202, WmRButtonUp = 0x205, WmContextMenu = 0x7B, NinBalloonUserClick = 0x405;
    private const uint MfString = 0x0, MfGrayed = 0x1, MfSeparator = 0x800;
    private const uint TpmRightButton = 0x2, TpmNoNotify = 0x80, TpmReturnCmd = 0x100;
    private const int SmCxSmIcon = 49;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATAW
    {
        public int cbSize;
        public IntPtr hWnd;
        public int uID;
        public int uFlags;
        public int uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public int dwState;
        public int dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public int uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public int dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "Shell_NotifyIconW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Shell_NotifyIcon(int message, ref NOTIFYICONDATAW data);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHDefExtractIconW")]
    private static extern int SHDefExtractIcon(string iconFile, int index, uint flags, out IntPtr large, out IntPtr small, uint iconSize);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "RegisterWindowMessageW")]
    private static extern uint RegisterWindowMessage(string message);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "AppendMenuW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AppendMenu(IntPtr menu, uint flags, UIntPtr id, string? text);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetMenuDefaultItem(IntPtr menu, uint item, uint byPosition);

    [DllImport("user32.dll")]
    private static extern int TrackPopupMenuEx(IntPtr menu, uint flags, int x, int y, IntPtr hwnd, IntPtr parameters);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyMenu(IntPtr menu);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT point);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hwnd);

    [DllImport("user32.dll", EntryPoint = "PostMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll", EntryPoint = "LoadIconW")]
    private static extern IntPtr LoadIcon(IntPtr instance, IntPtr name);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr icon);
}
