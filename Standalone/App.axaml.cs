using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using Avalonia.Threading;
using ClassIsland.RandomPicker.Services;

namespace ClassIsland.RandomPicker.Standalone;

/// <summary>
/// 独立版的应用对象：替代 ClassIsland 宿主做的那几件事。
/// </summary>
/// <remarks>
/// <list type="number">
/// <item>配置目录：插件版是宿主给的 PluginConfigFolder，独立版放在 <c>%APPDATA%\RandomPicker</c>，
///       里面同样是 <c>settings.json</c>、<c>名单.txt</c>、<c>名单-文字.txt</c>。</item>
/// <item>启动/停止 <see cref="PickerHostService"/>：插件版由宿主当 IHostedService 调，这里手动调。</item>
/// <item>设置页的宿主窗口：见 <see cref="SettingsWindow"/>。</item>
/// <item>托盘图标：悬浮窗藏起来之后从这里叫回来，也从这里退出。</item>
/// </list>
/// </remarks>
public partial class App : Application
{
    private PickerHostService? _host;
    private PickerHotkeyService? _hotkey;
    private SettingsWindow? _settingsWindow;
    private bool _exiting;

    /// <summary>配置目录。</summary>
    public static string ConfigFolder { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RandomPicker");

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            Directory.CreateDirectory(ConfigFolder);
            SeedBuiltInRoster(Path.Combine(ConfigFolder, "名单.txt"));

            _host = new PickerHostService(ConfigFolder, new PickerEventService(),
                new PickHistoryService(ConfigFolder), new PickerSpeechService());
            _host.SettingsRequested += (_, _) => OpenSettings();
            _host.ExitRequested += (_, _) => _ = ExitAsync(desktop);
            _ = _host.StartAsync(CancellationToken.None);

            // 全局快捷键：插件版由宿主当 IHostedService 启动，这里自己持有；设置页改了快捷键靠事件重新注册。
            _hotkey = new PickerHotkeyService(_host);
            _host.HotkeyChanged += (_, _) => _hotkey?.ApplyHotkey();
            _ = _hotkey.StartAsync(CancellationToken.None);

            SetupTray(desktop);
            ListenForShowSignal();

            // 注销 / 关机：设置在每次改动时就已经落盘，这里不再存一遍——
            // 关机过程中窗口可能已被系统挪走或屏幕信息已失效，此时记下的位置是错的。
            // 只把摄像头关掉，免得指示灯一直亮到进程被杀。
            desktop.ShutdownRequested += (_, _) =>
            {
                if (!_exiting)
                {
                    _ = CameraPicker.DisposeAllAsync();
                }
            };
        }

        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>
    /// 把构建时内置的名单写进名单文件。
    /// </summary>
    /// <remarks>
    /// 只在名单文件还不存在、或者还是那份「张三 李四 王五」示例时写入；
    /// 用户自己改过的名单不会被覆盖。没有内置名单（仓库里的默认构建）时什么都不做。
    /// </remarks>
    private static void SeedBuiltInRoster(string rosterPath)
    {
        try
        {
            using var stream = typeof(App).Assembly.GetManifestResourceStream("BuiltInRoster.txt");
            if (stream is null)
            {
                return;
            }

            using var reader = new StreamReader(stream, Encoding.UTF8);
            var builtIn = reader.ReadToEnd()
                .Split('\n')
                .Select(x => x.Trim())
                .Where(x => x.Length > 0 && !x.StartsWith('#'))
                .ToList();
            if (builtIn.Count == 0)
            {
                return;
            }

            if (File.Exists(rosterPath))
            {
                string[] sample = ["张三", "李四", "王五"];
                var current = File.ReadAllLines(rosterPath, Encoding.UTF8)
                    .Select(x => x.Trim())
                    .Where(x => x.Length > 0 && !x.StartsWith('#'));
                if (current.Any(x => !sample.Contains(x)))
                {
                    return;
                }
            }

            File.WriteAllLines(rosterPath,
                new[] { "# 内置名单。一行一个名字，保存后自动生效。", "# 以 # 开头的行和空行会被忽略。", "" }
                    .Concat(builtIn),
                new UTF8Encoding(false));
        }
        catch (Exception)
        {
            // 写不进去就用原来的名单，不影响启动。
        }
    }

    private void SetupTray(IClassicDesktopStyleApplicationLifetime desktop)
    {
        var show = new NativeMenuItem("显示悬浮窗");
        show.Click += (_, _) => _host?.ShowPicker();

        var settings = new NativeMenuItem("设置…");
        settings.Click += (_, _) => OpenSettings();

        var roster = new NativeMenuItem("打开名单文件");
        roster.Click += (_, _) => OpenRosterFile();

        var exit = new NativeMenuItem("退出");
        exit.Click += (_, _) => _ = ExitAsync(desktop);

        var tray = new TrayIcon
        {
            Icon = LoadIcon(),
            ToolTipText = "随机抽选",
            Menu = new NativeMenu
            {
                Items = { show, settings, roster, new NativeMenuItemSeparator(), exit }
            }
        };
        // 左键单击托盘图标 = 把悬浮窗叫出来。
        tray.Clicked += (_, _) => _host?.ShowPicker();

        TrayIcon.SetIcons(this, [tray]);
    }

    /// <summary>后台线程等「再次双击 exe」的信号，收到就把悬浮窗叫出来。</summary>
    private void ListenForShowSignal()
    {
        var signal = Program.ShowSignal;
        if (signal is null)
        {
            return;
        }

        var thread = new Thread(() =>
        {
            try
            {
                while (signal.WaitOne())
                {
                    Dispatcher.UIThread.Post(() => _host?.ShowPicker());
                }
            }
            catch (Exception)
            {
                // 句柄在退出时被释放，线程随之结束。
            }
        })
        {
            IsBackground = true,
            Name = "RandomPicker.ShowSignal"
        };
        thread.Start();
    }

    internal static WindowIcon LoadIcon() =>
        new(AssetLoader.Open(new Uri("avares://RandomPicker/Assets/icon.png")));

    private void OpenSettings()
    {
        if (_host is null)
        {
            return;
        }

        if (_settingsWindow is null)
        {
            _settingsWindow = new SettingsWindow(_host);
            _settingsWindow.Closed += (_, _) => _settingsWindow = null;
            _settingsWindow.Show();
            return;
        }

        if (_settingsWindow.WindowState == WindowState.Minimized)
        {
            _settingsWindow.WindowState = WindowState.Normal;
        }

        _settingsWindow.Activate();
    }

    private void OpenRosterFile()
    {
        if (_host is null)
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(_host.RosterPath) { UseShellExecute = true });
        }
        catch (Exception)
        {
            // 没有关联程序就算了，路径在设置窗口里写着。
        }
    }

    private async Task ExitAsync(IClassicDesktopStyleApplicationLifetime desktop)
    {
        if (_exiting)
        {
            return;
        }

        _exiting = true;
        _settingsWindow?.Close();
        _ = _hotkey?.StopAsync(CancellationToken.None);

        if (_host is not null)
        {
            try
            {
                // 存设置、关窗口、关摄像头。摄像头偶尔关得慢，最多等 3 秒。
                await Task.WhenAny(_host.StopAsync(CancellationToken.None), Task.Delay(3000));
            }
            catch (Exception)
            {
                // 退出路上的错误不重要。
            }
        }

        desktop.Shutdown();
    }
}
