using System;
using System.Threading;
using Avalonia;
using Avalonia.Controls;

namespace ClassIsland.RandomPicker.Standalone;

/// <summary>
/// 独立版入口。
/// </summary>
/// <remarks>
/// 插件版由 ClassIsland 宿主拉起；独立版自己就是一个 Avalonia 桌面程序。
/// 只允许开一个：再次双击 exe 时不会多出第二个圆钮，而是让已经在跑的那个把悬浮窗叫出来。
/// </remarks>
internal static class Program
{
    // Local\ 前缀 = 当前登录会话内可见，多用户登录互不干扰。
    private const string MutexName = @"Local\Gordon.RandomPicker.Standalone";
    private const string ShowEventName = @"Local\Gordon.RandomPicker.Standalone.Show";

    /// <summary>别的实例要求「把悬浮窗叫出来」时置位。</summary>
    public static EventWaitHandle? ShowSignal { get; private set; }

    [STAThread]
    public static int Main(string[] args)
    {
        using var mutex = new Mutex(true, MutexName, out var createdNew);
        if (!createdNew)
        {
            try
            {
                if (EventWaitHandle.TryOpenExisting(ShowEventName, out var signal))
                {
                    using (signal)
                    {
                        signal.Set();
                    }
                }
            }
            catch (Exception)
            {
                // 通知不到就算了，反正已经有一个在跑。
            }

            return 0;
        }

        ShowSignal = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        try
        {
            return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args, ShutdownMode.OnExplicitShutdown);
        }
        finally
        {
            ShowSignal.Dispose();
        }
    }

    /// <summary>设计器也会用到这个方法，别改签名。</summary>
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .LogToTrace();
}
