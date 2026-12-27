using System;
using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Threading;
using ClassIsland.PluginShared;

namespace ClassIsland.RandomPicker.Interop;

/// <summary>
/// 把窗口按在最顶层。
/// </summary>
/// <remarks>
/// 只设 <see cref="Window.Topmost"/> 是不够的：全屏应用、别的置顶窗口、
/// 甚至资源管理器重启，都会把窗口挤到下面去。所以这里额外做两件事：
/// <list type="number">
/// <item>加上 <c>WS_EX_TOOLWINDOW</c> 和 <c>WS_EX_NOACTIVATE</c>，
///       让它不进 Alt+Tab、不抢焦点——不抢焦点本身就减少了被系统降层的机会；</item>
/// <item>起一个秒级定时器反复调用 <c>SetWindowPos(HWND_TOPMOST)</c> 把它顶回去。</item>
/// </list>
/// 这套组合在 Windows 上足以稳定盖住任务栏和普通全屏窗口，而且全是文档化的公开 API，
/// 不需要改系统设置，也不用动别的进程。
/// </remarks>
public sealed class TopmostEnforcer : IDisposable
{
    private const int GwlExStyle = -20;
    private const int GwlStyle = -16;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExNoActivate = 0x08000000;
    private const int WsCaption = 0x00C00000;
    private const uint MonitorDefaultToNearest = 2;

    private static readonly IntPtr HwndTopmost = new(-1);
    private static readonly IntPtr HwndNoTopmost = new(-2);

    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoActivate = 0x0010;

    /// <summary>
    /// 全屏视频期间用的短间隔。普通 1 秒太慢——播放器切全屏时会在几帧内
    /// 把自己提到最前，悬浮窗要跟着在零点几秒内顶回去，否则看着就是「消失了」。
    /// </summary>
    private static readonly TimeSpan FullscreenInterval = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan NormalInterval = TimeSpan.FromSeconds(1);

    /// <summary>正常置顶的周期计数：每 5 个 tick 检一次前台是否全屏，省掉频繁 Win32 调用。</summary>
    private int _tickCount;
    // 注意：这里不能用 SWP_SHOWWINDOW(0x0040)。
    // 该标志会「显示窗口」，置顶定时器每隔一秒重申一次，用户刚 Hide() 掉的悬浮窗
    // 会被下一次 tick 重新显示出来——这就是「点击隐藏后不生效」的根因。
    // 窗口本来就是 Show() 出来的，重申层级完全不需要带它。

    private readonly Window _window;
    private readonly DispatcherTimer _timer;
    private readonly bool _preventActivation;
    private readonly bool _exclusive;
    private IntPtr _handle;
    /// <summary>本窗口句柄，用于排除「前台就是自己」的情况。</summary>
    private IntPtr _windowHandle;

    /// <summary>上一次让位之后有没有恢复置顶。避免每个 tick 都重复调同一个 SetWindowPos。</summary>
    private bool _yielded;

    /// <summary>
    /// 暂停置顶重申。窗口被隐藏期间必须置上，否则定时器仍会碰这个窗口，
    /// 而且一旦带了任何显示类标志就会把它又拉出来。
    /// </summary>
    private bool _suspended;

    /// <param name="window">要维持置顶的窗口。</param>
    /// <param name="interval">重申置顶的间隔。</param>
    /// <param name="preventActivation">
    /// 是否加 <c>WS_EX_NOACTIVATE</c>。悬浮钮要（不抢别人的焦点），
    /// 但菜单窗口**不能**加——它靠失焦来自动关闭，拿不到焦点就永远关不掉。
    /// </param>
    /// <param name="exclusive">
    /// 这个窗口是不是「独占的全屏窗口」（复原倒计时、整屏值日提醒）。
    /// 独占窗口开着的时候，其它窗口会主动让位，不再跟它抢置顶。
    /// </param>
    public TopmostEnforcer(Window window, TimeSpan? interval = null, bool preventActivation = true,
        bool exclusive = false)
    {
        _window = window;
        _preventActivation = preventActivation;
        _exclusive = exclusive;
        _timer = new DispatcherTimer { Interval = interval ?? TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) => Tick();
    }

    /// <summary>
    /// 每个 tick：检测前台全屏状态、必要时刷新句柄、重申置顶。
    /// 全屏视频时用短间隔把悬浮窗尽快顶回来，退出全屏后恢复普通间隔。
    /// </summary>
    private void Tick()
    {
        if (_tickCount++ % 5 == 0)
        {
            // 全屏切换有时会让顶层窗口的 HWND 变化（重建/换 monitor），顺手刷新一下。
            var current = _window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
            if (current != IntPtr.Zero && current != _handle)
            {
                _handle = current;
            }

            var wantsFast = IsForegroundFullscreen();
            var target = wantsFast ? FullscreenInterval : NormalInterval;
            if (_timer.Interval != target)
            {
                _timer.Interval = target;
            }
        }

        Reassert();
    }

    /// <summary>
    /// 前台窗口是否处于全屏独占状态（覆盖整个虚拟屏且无边框）。
    /// 用于在该状态下加快置顶重申，抵消播放器把悬浮窗压下去的行为。
    /// </summary>
    /// <summary>由创建方注入：全屏视频时是否加快置顶（对应设置开关）。默认开。</summary>
    public bool FullscreenKeepVisible { get; set; } = true;

    private bool IsForegroundFullscreen()
    {
        if (!FullscreenKeepVisible || !OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            var hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero || hwnd == _windowHandle)
            {
                return false;
            }

            var monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
            var info = new MonitorInfo { CbSize = (uint)Marshal.SizeOf<MonitorInfo>() };
            if (!GetMonitorInfo(monitor, ref info))
            {
                return false;
            }

            GetWindowRect(hwnd, out var rect);
            var style = GetWindowLong(hwnd, GwlStyle);
            var hasCaption = (style & WsCaption) != 0;
            var m = info.Monitor;

            return !hasCaption && rect.Left <= m.Left && rect.Top <= m.Top &&
                   rect.Right >= m.Right - 1 && rect.Bottom >= m.Bottom - 1;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// 开始维持置顶。窗口必须已经显示出来，否则拿不到句柄。
    /// </summary>
    public void Attach()
    {
        if (!OperatingSystem.IsWindows())
        {
            // 非 Windows 平台就只靠 Avalonia 自己的 Topmost。
            return;
        }

        _handle = _window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        _windowHandle = _handle;
        if (_handle == IntPtr.Zero)
        {
            return;
        }

        try
        {
            var style = GetWindowLong(_handle, GwlExStyle) | WsExToolWindow;
            if (_preventActivation)
            {
                style |= WsExNoActivate;
            }

            SetWindowLong(_handle, GwlExStyle, style);
        }
        catch (Exception)
        {
            // 拿不到扩展样式不影响后面的置顶重申。
        }

        Reassert();
        if (!_suspended)
        {
            _timer.Start();
        }
    }

    /// <summary>暂停维持置顶（悬浮窗隐藏时调用，可重复调用）。</summary>
    public void Suspend()
    {
        _suspended = true;
        _timer.Stop();
    }

    /// <summary>恢复维持置顶（悬浮窗重新显示时调用）。</summary>
    public void Resume()
    {
        if (!_suspended)
        {
            return;
        }

        _suspended = false;
        _yielded = false;
        Reassert();
        _timer.Start();
    }

    /// <summary>
    /// 立刻把窗口顶回最上层。位置和大小都不动，也不抢焦点。
    /// </summary>
    /// <remarks>
    /// <b>有独占全屏窗口开着时会主动让位</b>，把自己降到普通层。
    /// 不这么做的话两边的定时器会互相把对方顶下去，画面一直闪；
    /// 更要命的是悬浮钮一旦压在复原倒计时上面，用户点屏幕想取消，
    /// 点到的会是「抽一个人」。
    /// </remarks>
    public void Reassert()
    {
        if (_suspended || !OperatingSystem.IsWindows() || _handle == IntPtr.Zero)
        {
            return;
        }

        // 窗口被 Hide() 藏起来时不能再顶：SetWindowPos 带 SWP_SHOWWINDOW 会把它在系统层面
        // 重新显示出来，而 Avalonia 仍认为它是隐藏的——结果就是一个置顶却点不动的空壳（issue #5）。
        if (!_window.IsVisible)
        {
            _yielded = false;
            return;
        }

        var yield = !_exclusive && ExclusiveOverlay.IsActive;
        if (yield && _yielded)
        {
            // 已经让过位了，不用每个 tick 重复调。
            return;
        }

        try
        {
            // 只调整 Z 序：SWP_NOMOVE / SWP_NOSIZE / SWP_NOACTIVATE。
            // 不带 SWP_SHOWWINDOW，隐藏状态才不会被定时器悄悄改掉。
            SetWindowPos(_handle, yield ? HwndNoTopmost : HwndTopmost, 0, 0, 0, 0,
                SwpNoMove | SwpNoSize | SwpNoActivate);
            _yielded = yield;
        }
        catch (Exception)
        {
            // 单次失败不要紧，下一个 tick 会再来一次。
        }
    }

    public void Dispose()
    {
        _suspended = true;
        _timer.Stop();
        _handle = IntPtr.Zero;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter,
        int x, int y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll", SetLastError = true, EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true, EntryPoint = "SetWindowLongW")]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out Rect lpRect);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MonitorInfo lpmi);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MonitorInfo
    {
        public uint CbSize;
        public Rect Monitor;
        public Rect WorkArea;
        public uint Flags;
    }
}
