using System.Runtime.InteropServices;

namespace Gleaner.Util;

/// <summary>Win32 interop used by the shell and the custom controls (classic DllImport: the app project does not allow unsafe code).</summary>
internal static class NativeMethods
{
    public const int WM_KEYDOWN = 0x0100;
    public const int WM_SYSKEYDOWN = 0x0104;
    public const int WM_CONTEXTMENU = 0x007B;
    public const int WM_NOTIFY = 0x004E;
    /// <summary>WinForms reflects a child's WM_NOTIFY back to the child as WM_REFLECT (WM_USER + 0x1C00) + WM_NOTIFY.</summary>
    public const int WM_REFLECT_NOTIFY = 0x2000 + WM_NOTIFY;
    public const int WM_VSCROLL = 0x0115;
    public const int WM_SIZE = 0x0005;
    public const int WM_MOUSEWHEEL = 0x020A;
    public const int SB_VERT = 1;
    public const int SB_PAGEUP = 2;
    public const int SB_PAGEDOWN = 3;
    public const uint SIF_ALL = 0x17;

    public const int EM_SETCUEBANNER = 0x1501;

    public const int LVM_FIRST = 0x1000;
    public const int LVM_GETNEXTITEM = LVM_FIRST + 12;
    public const int LVM_HITTEST = LVM_FIRST + 18;
    public const int LVM_SCROLL = LVM_FIRST + 20;
    public const int LVM_GETHEADER = LVM_FIRST + 31;
    public const int LVM_GETTOPINDEX = LVM_FIRST + 39;
    public const int LVM_GETCOUNTPERPAGE = LVM_FIRST + 40;
    public const int LVM_SETITEMSTATE = LVM_FIRST + 43;
    public const int LVM_GETITEMSTATE = LVM_FIRST + 44;
    public const int LVM_GETSELECTEDCOUNT = LVM_FIRST + 50;
    public const int LVM_GETSELECTIONMARK = LVM_FIRST + 66;
    public const int LVM_SETSELECTIONMARK = LVM_FIRST + 67;
    public const int LVNI_FOCUSED = 0x0001;
    public const int LVNI_SELECTED = 0x0002;
    public const uint LVIS_FOCUSED = 0x0001;
    public const uint LVIS_SELECTED = 0x0002;
    public const uint LVIF_STATE = 0x0008;
    public const int LVIF_INDENT = 0x0010;
    public const int LVIS_STATEIMAGEMASK = 0xF000;
    public const int LVN_ITEMCHANGED = -101;
    public const int LVN_BEGINDRAG = -109;
    public const int LVN_ODSTATECHANGED = -115;
    public const int LVN_GETDISPINFOW = -177;

    /// <summary>GetQueueStatus: keyboard and mouse-button messages.</summary>
    public const uint QS_KEY = 0x0001;
    public const uint QS_MOUSEBUTTON = 0x0004;

    public const int HDM_FIRST = 0x1200;
    public const int HDM_GETITEMW = HDM_FIRST + 11;
    public const int HDM_SETITEMW = HDM_FIRST + 12;
    public const uint HDI_FORMAT = 0x0004;
    public const int HDF_SORTDOWN = 0x0200;
    public const int HDF_SORTUP = 0x0400;

    public const int WM_LBUTTONDOWN = 0x0201;
    public const int WM_LBUTTONDBLCLK = 0x0203;
    public const int WM_RBUTTONDOWN = 0x0204;
    public const int WM_RBUTTONDBLCLK = 0x0206;
    /// <summary>Mouse message wParam: the Shift / Ctrl key was down.</summary>
    public const int MK_SHIFT = 0x0004;
    public const int MK_CONTROL = 0x0008;

    public const int TV_FIRST = 0x1100;
    public const int TVM_SELECTITEM = TV_FIRST + 11;
    public const int TVM_SETEXTENDEDSTYLE = TV_FIRST + 44;
    public const int TVGN_DROPHILITE = 0x0008;
    public const int TVS_EX_DOUBLEBUFFER = 0x0004;

    public const int ASFW_ANY = -1;
    public const uint VK_PROCESSKEY = 0xE5;

    [StructLayout(LayoutKind.Sequential)]
    public struct LVITEM
    {
        public uint mask;
        public int iItem;
        public int iSubItem;
        public uint state;
        public uint stateMask;
        public IntPtr pszText;
        public int cchTextMax;
        public int iImage;
        public IntPtr lParam;
        public int iIndent;
        public int iGroupId;
        public uint cColumns;
        public IntPtr puColumns;
        public IntPtr piColFmt;
        public int iGroup;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct LVHITTESTINFO
    {
        public int x;
        public int y;
        public uint flags;
        public int iItem;
        public int iSubItem;
        public int iGroup;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct HDITEM
    {
        public uint mask;
        public int cxy;
        public IntPtr pszText;
        public IntPtr hbm;
        public int cchTextMax;
        public int fmt;
        public IntPtr lParam;
        public int iImage;
        public int iOrder;
        public uint type;
        public IntPtr pvFilter;
        public uint state;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct SCROLLINFO
    {
        public uint cbSize;
        public uint fMask;
        public int nMin;
        public int nMax;
        public uint nPage;
        public int nPos;
        public int nTrackPos;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, string lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, ref LVITEM lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, ref HDITEM lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, ref LVHITTESTINFO lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetScrollInfo(IntPtr hWnd, int nBar, ref SCROLLINFO lpsi);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool IsWindowEnabled(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool AllowSetForegroundWindow(int dwProcessId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool DestroyIcon(IntPtr hIcon);

    /// <summary>High word: the kinds of messages in the thread's queue now.</summary>
    [DllImport("user32.dll")]
    public static extern uint GetQueueStatus(uint flags);

    [DllImport("imm32.dll")]
    public static extern uint ImmGetVirtualKey(IntPtr hWnd);

    /// <summary>"" takes the current folder out of the search order for DLLs loaded later.</summary>
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetDllDirectory(string lpPathName);
}
