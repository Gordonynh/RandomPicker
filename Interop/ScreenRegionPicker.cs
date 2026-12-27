using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace ClassIsland.RandomPicker.Interop;

/// <summary>
/// 屏幕区域拾取器：点一次按钮进入拾取，随后在屏幕上点两下，记下矩形的两个角。
/// </summary>
/// <remarks>
/// 和手势恢复钩子是两套东西：那个只在悬浮窗隐藏时挂、负责识别连击/长按；
/// 这个在设置页录入时临时挂，抓的是全局鼠标点击本身。
/// 拾取期间吞掉左键消息（返回 1），免得点屏幕时误触别的窗口；右键 / Esc 取消。
/// 回调发生在钩子线程，只做最小动作，真正的界面更新由调用方切回 UI 线程。
/// </remarks>
internal sealed class ScreenRegionPicker : IDisposable
{
    private const int WhMouseLl = 14;
    private const int WhKeyboardLl = 13;
    private const int WmLButtonDown = 0x0201;
    private const int WmRButtonDown = 0x0204;
    private const int WmKeyDown = 0x0100;
    private const int VkEscape = 0x1B;
    private const int WmQuit = 0x0012;

    private readonly Action<int, int> _onPoint;
    private readonly Action _onCancel;
    private readonly Thread _thread;
    private readonly LowLevelMouseProc _mouseProc; // 必须保活
    private readonly LowLevelKeyboardProc _keyboardProc;
    private readonly WndProc _wndProc;
    private IntPtr _mouseHook;
    private IntPtr _keyboardHook;
    private IntPtr _hwnd;
    private IntPtr _classAtom;
    private volatile bool _disposed;
    private int _count;

    public ScreenRegionPicker(Action<int, int> onPoint, Action onCancel)
    {
        _onPoint = onPoint;
        _onCancel = onCancel;
        _mouseProc = MouseCallback;
        _keyboardProc = KeyboardCallback;
        _wndProc = WndProcCallback;
        _thread = new Thread(Run) { IsBackground = true, Name = "RandomPickerPickRegion" };
        _thread.Start();
    }

    private void Run()
    {
        var className = "RandomPickerPick_" + Guid.NewGuid().ToString("N");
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

        _mouseHook = SetWindowsHookEx(WhMouseLl, _mouseProc, GetModuleHandle(null), 0);
        if (_mouseHook == IntPtr.Zero)
        {
            Cleanup();
            return;
        }

        // 键盘钩子拿不到就算了，右键仍能取消。
        _keyboardHook = SetWindowsHookEx(WhKeyboardLl, _keyboardProc, GetModuleHandle(null), 0);

        // 低级钩子必须有消息泵，否则系统会在超时后自动摘掉钩子。
        while (!_disposed && GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            TranslateMessage(ref msg);
            DispatchMessage(ref msg);
        }

        Cleanup();
    }

    private void Cleanup()
    {
        if (_mouseHook != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_mouseHook);
            _mouseHook = IntPtr.Zero;
        }

        if (_keyboardHook != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_keyboardHook);
            _keyboardHook = IntPtr.Zero;
        }

        if (_hwnd != IntPtr.Zero)
        {
            DestroyWindow(_hwnd);
            _hwnd = IntPtr.Zero;
        }

        if (_classAtom != IntPtr.Zero)
        {
            UnregisterClass(_classAtom, GetModuleHandle(null));
            _classAtom = IntPtr.Zero;
        }
    }

    private IntPtr WndProcCallback(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WmQuit)
        {
            PostQuitMessage(0);
        }

        return DefWindowProc(hWnd, msg, wParam, lParam);
    }

    private IntPtr MouseCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode < 0 || _disposed)
        {
            return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
        }

        try
        {
            var msg = wParam.ToInt32();
            if (msg == WmLButtonDown)
            {
                var data = Marshal.PtrToStructure<Msllhookstruct>(lParam);
                _count++;
                _onPoint(data.X, data.Y);
                if (_count >= 2)
                {
                    Finish();
                }

                return new IntPtr(1); // 吞掉，别让这一下点到别的窗口
            }

            if (msg == WmRButtonDown)
            {
                _onCancel();
                Finish();
                return new IntPtr(1);
            }
        }
        catch (Exception)
        {
            // 钩子回调里异常绝不能往外抛，否则系统会摘掉钩子。
        }

        return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    private IntPtr KeyboardCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode < 0 || _disposed)
        {
            return CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
        }

        try
        {
            // lParam 最高位为 1 表示按键抬起，只认按下。
            if (wParam.ToInt32() == VkEscape && (lParam.ToInt64() & 0x80000000L) == 0)
            {
                _onCancel();
                Finish();
                return new IntPtr(1);
            }
        }
        catch (Exception)
        {
            // 同上。
        }

        return CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
    }

    /// <summary>只能从钩子线程调：让消息泵退出，绝不能在这里 Join 自己。</summary>
    private void Finish()
    {
        _disposed = true;
        if (_hwnd != IntPtr.Zero)
        {
            PostMessage(_hwnd, WmQuit, IntPtr.Zero, IntPtr.Zero);
        }
    }

    /// <summary>从 UI 线程调：停掉拾取。线程自己在消息泵里收尾。</summary>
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

        if (Environment.CurrentManagedThreadId != _thread.ManagedThreadId)
        {
            _thread.Join(500);
        }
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
    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);
    private delegate IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    private const string User32 = "user32.dll";
    private static readonly IntPtr HwndMessage = new(-3);

    [DllImport(User32, SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelMouseProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport(User32, SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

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
