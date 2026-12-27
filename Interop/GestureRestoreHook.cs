using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace ClassIsland.RandomPicker.Interop;

/// <summary>
/// 全局鼠标钩子：在用户指定的屏幕区域内检测「连击 N 次」或「长按 N 秒」，
/// 用来在悬浮窗被隐藏后把它叫回来。悬浮窗隐藏时其它入口没法点，只能靠系统级钩子。
/// </summary>
/// <remarks>
/// 低级鼠标钩子（WH_MOUSE_LL）的回调由系统在运行钩子的线程上调用，因此该线程必须有消息泵。
/// 回调里只做最简单的判定和投递，绝不碰 UI。命中手势后用 <see cref="Action"/> 回调，
/// 由调用方切回 UI 线程处理显示。
/// 退出走一个仅消息窗口 + PostMessage(WmQuit)，和 GlobalHotkey 同一套做法，跨线程安全。
/// </remarks>
internal sealed class GestureRestoreHook : IDisposable
{
    private const int WhMouseLl = 14;
    private const int WmLButtonDown = 0x0201;
    private const int WmLButtonUp = 0x0202;
    private const int WmQuit = 0x0012;

    private readonly int _left, _top, _right, _bottom;
    private readonly int _mode;           // 0=连击, 1=长按
    private readonly int _clickCount;
    private readonly TimeSpan _clickWindow;
    private readonly TimeSpan _holdTime;
    private readonly Action _onRestore;

    private readonly Thread _thread;
    private readonly LowLevelMouseProc _proc; // 必须保活
    private readonly WndProc _wndProc;        // 必须保活
    private IntPtr _hookHandle;   // 只在钩子线程内访问
    private IntPtr _hwnd;
    private IntPtr _classAtom;
    private volatile bool _disposed;

    private readonly List<DateTime> _clicks = new();
    private DateTime _pressStart = DateTime.MinValue;

    public GestureRestoreHook(int left, int top, int right, int bottom, int mode,
        int clickCount, double clickWindowSeconds, double holdSeconds, Action onRestore)
    {
        _left = Math.Min(left, right);
        _right = Math.Max(left, right);
        _top = Math.Min(top, bottom);
        _bottom = Math.Max(top, bottom);
        _mode = mode;
        _clickCount = Math.Clamp(clickCount, 2, 20);
        _clickWindow = TimeSpan.FromSeconds(Math.Clamp(clickWindowSeconds, 0.2, 30));
        _holdTime = TimeSpan.FromSeconds(Math.Clamp(holdSeconds, 0.1, 30));
        _onRestore = onRestore;
        _proc = HookCallback;
        _wndProc = WndProcCallback;

        _thread = new Thread(Run) { IsBackground = true, Name = "RandomPickerGesture" };
        _thread.Start();
    }

    private void Run()
    {
        var className = "RandomPickerGesture_" + Guid.NewGuid().ToString("N");
        var wc = new WndClassEx
        {
            CbSize = (uint)Marshal.SizeOf<WndClassEx>(),
            LpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
            HInstance = GetModuleHandle(null),
            LpszClassName = className
        };
        _classAtom = RegisterClassEx(ref wc);
        if (_classAtom == IntPtr.Zero)
        {
            return;
        }

        _hwnd = CreateWindowEx(0, className, null, 0, 0, 0, 0, 0, HwndMessage,
            IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        if (_hwnd == IntPtr.Zero)
        {
            UnregisterClass(_classAtom, GetModuleHandle(null));
            _classAtom = IntPtr.Zero;
            return;
        }

        _hookHandle = SetWindowsHookEx(WhMouseLl, _proc, GetModuleHandle(null), 0);
        if (_hookHandle == IntPtr.Zero)
        {
            DestroyWindow(_hwnd);
            _hwnd = IntPtr.Zero;
            UnregisterClass(_classAtom, GetModuleHandle(null));
            _classAtom = IntPtr.Zero;
            return;
        }

        // 低级钩子必须有消息泵，否则系统会在超时后自动摘掉钩子。
        while (!_disposed && GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            TranslateMessage(ref msg);
            DispatchMessage(ref msg);
        }

        // 清理只能在创建线程上做。
        UnhookWindowsHookEx(_hookHandle);
        _hookHandle = IntPtr.Zero;
        DestroyWindow(_hwnd);
        _hwnd = IntPtr.Zero;
        UnregisterClass(_classAtom, GetModuleHandle(null));
        _classAtom = IntPtr.Zero;
    }

    private IntPtr WndProcCallback(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WmQuit)
        {
            PostQuitMessage(0);
        }
        return DefWindowProc(hWnd, msg, wParam, lParam);
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode < 0)
        {
            return CallNextHookEx(_hookHandle, nCode, wParam, lParam);
        }

        try
        {
            var msg = wParam.ToInt32();
            if (msg == WmLButtonDown || msg == WmLButtonUp)
            {
                var data = Marshal.PtrToStructure<Msllhookstruct>(lParam);
                if (InRegion(data.X, data.Y))
                {
                    if (_mode == 0)
                    {
                        if (msg == WmLButtonDown)
                        {
                            OnClick();
                        }
                    }
                    else if (msg == WmLButtonDown)
                    {
                        _pressStart = DateTime.UtcNow;
                    }
                    else if (msg == WmLButtonUp && _pressStart != DateTime.MinValue)
                    {
                        if (DateTime.UtcNow - _pressStart >= _holdTime)
                        {
                            _onRestore();
                        }
                        _pressStart = DateTime.MinValue;
                    }
                }
                else
                {
                    _pressStart = DateTime.MinValue;
                    lock (_clicks)
                    {
                        _clicks.Clear();
                    }
                }
            }
        }
        catch (Exception)
        {
            // 钩子回调里任何异常都不能往外抛，否则系统会摘掉钩子。
        }

        return CallNextHookEx(_hookHandle, nCode, wParam, lParam);
    }

    private bool InRegion(int x, int y) =>
        x >= _left && x <= _right && y >= _top && y <= _bottom;

    private void OnClick()
    {
        var now = DateTime.UtcNow;
        lock (_clicks)
        {
            _clicks.RemoveAll(t => now - t > _clickWindow);
            _clicks.Add(now);
            if (_clicks.Count >= _clickCount)
            {
                _clicks.Clear();
                _onRestore();
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_hwnd != IntPtr.Zero)
        {
            PostMessage(_hwnd, WmQuit, IntPtr.Zero, IntPtr.Zero);
        }
        _thread.Join(500);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Msllhookstruct
    {
        public int X;
        public int Y;
        public int MouseData;
        public int Flags;
        public int Time;
        public IntPtr ExtraInfo;
    }

    private delegate IntPtr LowLevelMouseProc(int nCode, IntPtr wParam, IntPtr lParam);
    private delegate IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    private const string User32 = "user32.dll";
    private static readonly IntPtr HwndMessage = new(-3);

    [DllImport(User32, SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelMouseProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport(User32, SetLastError = true)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport(User32, SetLastError = true)]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport(User32)]
    private static extern int GetMessage(out Msg lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport(User32)]
    private static extern bool TranslateMessage(ref Msg lpMsg);

    [DllImport(User32)]
    private static extern IntPtr DispatchMessage(ref Msg lpMsg);

    [DllImport(User32, SetLastError = true)]
    private static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

    [DllImport(User32)]
    private static extern void PostQuitMessage(int nExitCode);

    [DllImport(User32, CharSet = CharSet.Auto)]
    private static extern IntPtr RegisterClassEx(ref WndClassEx lpwcx);

    [DllImport(User32, CharSet = CharSet.Auto)]
    private static extern IntPtr UnregisterClass(IntPtr hClass, IntPtr hInstance);

    [DllImport(User32, CharSet = CharSet.Auto)]
    private static extern IntPtr CreateWindowEx(int dwExStyle, string lpClassName, string? lpWindowName,
        uint dwStyle, int x, int y, int nWidth, int nHeight, IntPtr hWndParent, IntPtr hMenu,
        IntPtr hInstance, IntPtr lpParam);

    [DllImport(User32)]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport(User32)]
    private static extern IntPtr DefWindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Auto)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct WndClassEx
    {
        public uint CbSize;
        public uint Style;
        public IntPtr LpfnWndProc;
        public int CbClsExtra;
        public int CbWndExtra;
        public IntPtr HInstance;
        public IntPtr HIcon;
        public IntPtr HCursor;
        public IntPtr HbrBackground;
        public string? LpszMenuName;
        public string LpszClassName;
        public IntPtr HIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Msg
    {
        public IntPtr Hwnd;
        public uint Message;
        public IntPtr WParam;
        public IntPtr LParam;
        public uint Time;
        public int PtX;
        public int PtY;
    }
}
