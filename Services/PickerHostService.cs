using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using ClassIsland.RandomPicker.Interop;
using ClassIsland.RandomPicker.Models;
using ClassIsland.RandomPicker.Views;
using Microsoft.Extensions.Hosting;
#if !STANDALONE
using ClassIsland.Core.Abstractions.Services;
using ClassIsland.Core.Models.Notification;
using ClassIsland.Shared;
using ClassIsland.Shared.Enums;
using Microsoft.Extensions.DependencyInjection;
#endif

namespace ClassIsland.RandomPicker.Services;

/// <summary>
/// 插件主体：管住悬浮窗、设置、名单，以及抽中之后往哪儿显示。
/// </summary>
/// <remarks>
/// 所有抽选入口（悬浮窗点击、URL、本地 HTTP、自动化行动）最后都汇到
/// <see cref="RequestPick"/>。它统一切回 UI 线程再执行——拍照回调在后台线程，
/// HTTP 在 socket 线程，只有 UI 线程能碰窗口和提醒。
/// </remarks>
public class PickerHostService : IHostedService
{
    /// <summary>名单档案数上限。新装默认只有一份，这里是「最多能加几份」的保护值。</summary>
    public const int RosterSlots = 20;

    private readonly string _settingsPath;
    private readonly string _configFolder;
    private readonly PickerEventService _events;
    private readonly PickHistoryService _history;
    private readonly PickerSpeechService _speech;

    /// <summary>拍照抽人正在跑。摄像头开一次要一两秒，这期间再点就直接忽略。</summary>
    private bool _shooting;

    /// <summary>抽选动画正在播。这期间再点也直接忽略——不然结果会被后一次抽选顶掉。</summary>
    private bool _animating;

    private PickerSettings _settings = new();
    private RosterService? _roster;
    private RosterService? _textRoster;
    private PickerWindow? _window;
    private PickerHttpApi? _http;

    /// <summary>
    /// 供「按指定档案抽人」临时读取的非当前档案实例。不挂文件监视器，
    /// 每次按档案名解析时复用；档案删掉时一起清掉。
    /// </summary>
    private readonly Dictionary<int, RosterService> _profileRosters = new();

    /// <summary>切换档案本身也会触发 RosterChanged，这次内容变更不必再广播一次。</summary>
    private bool _suppressRosterContentEvent;

#if !STANDALONE
    /// <summary>上一条还在播的提醒。连着抽人时先把它取消掉，免得在主界面上排队堆积。</summary>
    private NotificationRequest? _lastRequest;
#endif

    /// <summary>上一次广播出去的悬浮窗可见状态，避免重复触发「当隐藏/显示时」。</summary>
    private bool _lastPublishedVisible = true;

#if !STANDALONE
    /// <summary>宿主的课程服务，用来判断现在是上课还是课间。可能拿不到（测试/老版本宿主）。</summary>
    private ILessonsService? _lessons;
#else
    /// <summary>独立版没有课表，课间相关功能（课间禁用、课间自动还原）恒不触发。</summary>
    private readonly object? _lessons = null;
#endif

    /// <summary>当前是否处于课间。由课程服务的状态事件实时更新。</summary>
    private volatile bool _onBreak;

    /// <summary>上一次抽选开始的时间戳（UTC）。打断点名关闭时用来判断上一次是否还在播。</summary>
    private DateTime _lastPickAt = DateTime.MinValue;

    /// <summary>每 15 秒瞄一眼是不是到了用户配置的定时还原时刻。</summary>
    private DispatcherTimer? _scheduleTimer;

    /// <summary>隐藏后靠自定义位置手势叫回悬浮窗的全局鼠标钩子。</summary>
    private GestureRestoreHook? _gestureHook;

    /// <summary>当天已经执行过的定时还原时刻，避免同一分钟里反复还原。</summary>
    private string _lastRestoreSlot = string.Empty;

    public PickerHostService(string pluginConfigFolder, PickerEventService events,
        PickHistoryService history, PickerSpeechService speech)
    {
        _configFolder = pluginConfigFolder;
        _events = events;
        _history = history;
        _speech = speech;
        _settingsPath = Path.Combine(pluginConfigFolder, "settings.json");
    }

    /// <summary>当前设置。设置页直接绑这上面。</summary>
    public PickerSettings Settings => _settings;

    /// <summary>抽选历史。设置页和本地 HTTP 接口都从这儿读。</summary>
    public PickHistoryService History => _history;

    /// <summary>朗读服务。设置页用它列出系统已安装的语音。</summary>
    public PickerSpeechService Speech => _speech;

    /// <summary>
    /// <c>classisland://</c> 与本地 HTTP 共用的朗读路由。返回 true 表示这条路径已处理，
    /// 调用方不必再把它当抽选请求解析。声音参数不写就跟随设置，和没这些参数时完全一样。
    /// </summary>
    public bool TryHandleSpeechRoute(string route, IReadOnlyDictionary<string, string> query)
    {
        switch ((route ?? string.Empty).ToLowerInvariant())
        {
            case "speak":
            {
                var text = query.GetValueOrDefault("text") ?? query.GetValueOrDefault("name");
                if (!string.IsNullOrWhiteSpace(text))
                {
                    var voice = query.GetValueOrDefault("voice");
                    if (string.IsNullOrWhiteSpace(voice))
                    {
                        voice = _settings.SpeechVoiceName;
                    }

                    var rate = query.TryGetValue("rate", out var rawRate) &&
                               int.TryParse(rawRate, out var parsedRate)
                        ? Math.Clamp(parsedRate, -10, 10)
                        : _settings.SpeechRate;
                    var volume = query.TryGetValue("volume", out var rawVolume) &&
                                 int.TryParse(rawVolume, out var parsedVolume)
                        ? Math.Clamp(parsedVolume, 0, 100)
                        : _settings.SpeechVolume;
                    _speech.Enqueue(text!, rate, volume, voice);
                }
                return true;
            }
            case "speaklast":
            {
                var names = _events.LastPick?.Names;
                if (names is not null && names.Count > 0)
                {
                    _speech.Enqueue(string.Join("、", names), _settings.SpeechRate,
                        _settings.SpeechVolume, _settings.SpeechVoiceName);
                }
                return true;
            }
            case "speechon":
                _settings.EnableSpeechOnPick = true;
                SaveSettingsInternal();
                return true;
            case "speechoff":
                _settings.EnableSpeechOnPick = false;
                SaveSettingsInternal();
                _speech.Cancel();
                return true;
            case "speechstop":
                _speech.Cancel();
                return true;
            default:
                return false;
        }
    }

    /// <summary>悬浮窗右键菜单「打开抽选记录」用。</summary>
    public void OpenHistoryFile() => _history.OpenFile();

    /// <summary>新建档案时用的默认文件名（1 号沿用老名字 <c>名单.txt</c>）。</summary>
    public static string RosterFileName(int index) =>
        index <= 1 ? "名单.txt" : $"名单{index}.txt";

    /// <summary>当前所有名单档案（顺序即菜单顺序）。</summary>
    public IReadOnlyList<RosterProfile> Profiles => _settings.RosterProfiles;

    private static int ClampIndex(int index, int count) =>
        Math.Clamp(index, 1, Math.Max(1, count));

    /// <summary>第 <paramref name="index"/> 份名单的完整路径（1 基，按档案里的文件名）。</summary>
    public string RosterPathFor(int index)
    {
        var profiles = _settings.RosterProfiles;
        if (profiles.Count == 0)
        {
            return Path.Combine(_configFolder, "名单.txt");
        }

        return Path.Combine(_configFolder, profiles[ClampIndex(index, profiles.Count) - 1].FileName);
    }

    /// <summary>当前正在使用的名单文件路径。</summary>
    public string RosterPath => RosterPathFor(_settings.ActiveRosterIndex);

    /// <summary>菜单和设置页里显示的一行标签：档案名 + 人数。</summary>
    public string RosterLabel(int index)
    {
        var profiles = _settings.RosterProfiles;
        if (profiles.Count == 0)
        {
            return "名单";
        }

        var profile = profiles[ClampIndex(index, profiles.Count) - 1];
        return $"{profile.Name}（{RosterService.CountNames(RosterPathFor(index))} 人）";
    }

    /// <summary>当前档案的显示名，规则集「当前档案是」用。</summary>
    public string CurrentRosterName
    {
        get
        {
            var profiles = _settings.RosterProfiles;
            if (profiles.Count == 0)
            {
                return string.Empty;
            }

            return profiles[ClampIndex(_settings.ActiveRosterIndex, profiles.Count) - 1].Name;
        }
    }

    /// <summary>档案数量，规则集「档案数量达到」用。</summary>
    public int ProfileCount => _settings.RosterProfiles.Count;

    /// <summary>按显示名找档案序号（1 基）；找不到返回 0。</summary>
    public int FindProfileIndex(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return 0;
        }

        var wanted = name.Trim();
        var profiles = _settings.RosterProfiles;
        for (var i = 0; i < profiles.Count; i++)
        {
            if (string.Equals(profiles[i].Name, wanted, StringComparison.OrdinalIgnoreCase))
            {
                return i + 1;
            }
        }

        return 0;
    }

    /// <summary>规则集「当前档案是」：名字为空时视为不匹配，避免误命中全部。</summary>
    public bool IsCurrentProfile(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        var index = FindProfileIndex(name);
        return index > 0 && index == ClampIndex(_settings.ActiveRosterIndex, _settings.RosterProfiles.Count);
    }

    /// <summary>规则集「最近一次抽选来自指定档案」。</summary>
    public bool LastPickFromProfile(string? name)
    {
        var last = _events.LastPick;
        if (last is null || string.IsNullOrWhiteSpace(last.RosterName))
        {
            return false;
        }

        return string.IsNullOrWhiteSpace(name) ||
               string.Equals(last.RosterName, name.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>规则集用：按档案名数人头，不建文件监视器；找不到该档案返回 0。</summary>
    public int CountNamesInProfile(string? name)
    {
        var index = FindProfileIndex(name);
        return index > 0 ? RosterService.CountNames(RosterPathFor(index)) : 0;
    }

    /// <summary>组装档案类自动化事件的参数。</summary>
    private RosterEventArgs BuildRosterArgs(int index, string origin)
    {
        var profiles = _settings.RosterProfiles;
        if (profiles.Count == 0)
        {
            var fallback = Path.Combine(_configFolder, "名单.txt");
            return new RosterEventArgs
            {
                Name = "名单", Index = 1, FileName = "名单.txt", Path = fallback, Origin = origin
            };
        }

        var i = ClampIndex(index, profiles.Count);
        var profile = profiles[i - 1];
        return new RosterEventArgs
        {
            Name = profile.Name,
            Index = i,
            FileName = profile.FileName,
            Path = Path.Combine(_configFolder, profile.FileName),
            Origin = origin
        };
    }

    /// <summary>
    /// 取指定档案对应的名单服务。当前档案直接复用带监视器的那一份；
    /// 其它档案用不带监视器的缓存实例，轮换着抽也不会互相抢文件变更通知。
    /// </summary>
    private RosterService ProfileRoster(int index)
    {
        var current = ClampIndex(_settings.ActiveRosterIndex, _settings.RosterProfiles.Count);
        if (index == current && _roster is not null)
        {
            return _roster;
        }

        if (!_profileRosters.TryGetValue(index, out var service))
        {
            service = new RosterService(RosterPathFor(index), watch: false);
            _profileRosters[index] = service;
        }

        return service;
    }

    /// <summary>按档案名解析这一抽实际用的名单；名字找不到就回落当前档案。</summary>
    private (RosterService Service, int Index, string Name, string FileName) ResolveProfile(string? name)
    {
        var profiles = _settings.RosterProfiles;
        if (profiles.Count == 0)
        {
            return (_roster!, 1, "名单", "名单.txt");
        }

        var index = FindProfileIndex(name);
        if (index == 0 || profiles.Count == 0)
        {
            index = ClampIndex(_settings.ActiveRosterIndex, profiles.Count);
        }

        var profile = profiles[index - 1];
        return (ProfileRoster(index), index, profile.Name, profile.FileName);
    }

    /// <summary>插件配置目录。拍照要存原图时用。</summary>
    public string ConfigFolder => _configFolder;

    /// <summary>主名单服务。设置页的权重编辑器读它。</summary>
    public RosterService? Roster => _roster;

    /// <summary>本地 HTTP 接口，设置页改端口/开关后要重启它。</summary>
    public PickerHttpApi? HttpApi => _http;

    /// <summary>本轮还剩多少人（小组模式下是还剩多少组）。</summary>
    public int RemainingInRound => _settings.Mode == PickMode.Group
        ? Math.Max(0, GroupService.GroupCount(_roster?.Names.Count ?? 0, _settings.GroupSize)
                      - (_settings.DrawnGroupsThisRound?.Count ?? 0))
        : _roster?.RemainingInRound(_settings) ?? 0;

    /// <summary>插件自己所在的目录。ONNX Runtime 和人脸模型都在这儿。</summary>
#if STANDALONE
    // 独立版打成单文件 exe，运行时整包解压到临时目录，Assembly.Location 可能是空的；
    // AppContext.BaseDirectory 指向的就是解压目录，模型和 onnxruntime.dll 都在那儿。
    public static string PluginDirectory => AppContext.BaseDirectory;
#else
    public static string PluginDirectory =>
        Path.GetDirectoryName(typeof(PickerHostService).Assembly.Location) ?? string.Empty;
#endif

    /// <summary>把设置存盘。设置页改完调一下。</summary>
    public void SaveSettings() => SaveSettingsInternal();

    /// <summary>
    /// 收敛名单档案列表。新装只留一份；老配置里确实存在的 2~5 号名单文件会自动纳入，
    /// 但绝不为了凑数创建空文件。删除过的档案也不会在下次启动时冒出来。
    /// </summary>
    private void NormalizeRosters()
    {
        var list = _settings.RosterProfiles ??= new List<RosterProfile>();

        // 一个都没有（老配置刚升级）时兜底建第一份，并把老版本已写好内容的名单收进来。
        if (list.Count == 0)
        {
            list.Add(new RosterProfile());
            for (var i = 2; i <= 5; i++)
            {
                var name = RosterFileName(i);
                if (File.Exists(Path.Combine(_configFolder, name)))
                {
                    list.Add(new RosterProfile { Name = $"名单 {i}", FileName = name });
                }
            }
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < list.Count; i++)
        {
            var profile = list[i] ??= new RosterProfile();
            if (string.IsNullOrWhiteSpace(profile.Name))
            {
                profile.Name = $"名单 {i + 1}";
            }

            profile.Name = profile.Name.Trim();
            if (profile.Name.Length > 40)
            {
                profile.Name = profile.Name[..40];
            }

            if (string.IsNullOrWhiteSpace(profile.FileName))
            {
                profile.FileName = RosterFileName(i + 1);
            }

            // 只接受纯文件名，别让配置里的路径指向别的目录。
            profile.FileName = Path.GetFileName(profile.FileName.Trim());
            if (profile.FileName.Length == 0)
            {
                profile.FileName = RosterFileName(i + 1);
            }

            var duplicate = 2;
            while (!seen.Add(profile.FileName))
            {
                profile.FileName = $"名单副本{duplicate++}.txt";
            }
        }

        if (list.Count > RosterSlots)
        {
            list.RemoveRange(RosterSlots, list.Count - RosterSlots);
        }

        _settings.ActiveRosterIndex = ClampIndex(_settings.ActiveRosterIndex, list.Count);
    }
    /// 设置被改动并落盘之后触发。
    /// </summary>
    /// <remarks>
    /// 右键菜单和设置页改的是<b>同一份</b>设置，但两边都是「谁改谁负责刷新自己」——
    /// 于是从菜单改完动画样式，已经打开着的设置页不会知道，下拉框还停在旧的一档上，
    /// 看起来就是「两处选择不一致」。这条事件用来把改动广播出去。
    /// </remarks>
    public event EventHandler? SettingsSaved;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _settings = PickerSettings.Load(_settingsPath);
        NormalizeRosters();
        // 姿态模式必须有模型：老配置开着但模型文件不在时自动关掉，免得开关显示开着却识别不了。
        if (_settings.EnablePosePriority && !PoseModel.IsModelPresent(_configFolder))
        {
            _settings.EnablePosePriority = false;
            SaveSettingsInternal();
        }

        // 启动时按设置清理一次：改完规则不抽人也能生效，不必等到下一次抽选。
        _history.ApplyAutoCleanup(_settings);
        // 用已存的隐藏状态初始化，避免启动瞬间误触发「当显示/隐藏时」。
        _lastPublishedVisible = !_settings.HideFloatingWindow;
        _roster = new RosterService(RosterPath);
        _roster.RosterChanged += OnRosterFileChanged;

        // 自动化行动和 URL 都通过事件服务请求抽选，把执行器挂上。
        _events.PickExecutor = RequestPick;

        _http = new PickerHttpApi(_events, this);
        _http.Restart();

        // 挂上课程服务：课间禁用要实时知道现在是上课还是课间。
        // ILessonsService 取不到就不挂——闸门永远放行，等于功能没开。
#if !STANDALONE
        _lessons = IAppHost.Host?.Services.GetService<ILessonsService>();
        if (_lessons is not null)
        {
            _lessons.OnClass += MarkNotBreaking;
            _lessons.OnAfterSchool += MarkAfterSchool;
            _lessons.OnBreakingTime += MarkBreaking;
            _lessons.CurrentTimeStateChanged += OnTimeStateChanged;
            _onBreak = _lessons.CurrentState == TimeState.Breaking;
        }
#endif

        // Alesco 班级要用摄像头时会发信号，收到就让出来。
        AlescoCameraSignal.Start();

        // 宿主启动 IHostedService 的时候 Avalonia 主窗口不一定已经就绪，
        // 用 Background 优先级排队，等 UI 空下来再开窗口。
        // 记住上次的隐藏状态：藏起来了就不建窗口，而不是建完再藏（会闪一下）。
        if (!_settings.HideFloatingWindow)
        {
            Dispatcher.UIThread.Post(ShowPickerWindow, DispatcherPriority.Background);
        }

        StartScheduleTimer();
        ApplyGestureRestore();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _events.PickExecutor = null;
        _http?.Dispose();
        _http = null;
        _scheduleTimer?.Stop();
        _scheduleTimer = null;
        _gestureHook?.Dispose();
        _gestureHook = null;

        SaveSettingsInternal();
        Dispatcher.UIThread.Post(() =>
        {
            // 插件要停了，正在播的动画会被掐掉——同一个理由，标记得手动清。
            ReleaseAnimation();
            RevealWindow.CloseCurrent();
            _window?.Close();
            _window = null;
        });

        if (_roster is not null)
        {
            _roster.RosterChanged -= OnRosterFileChanged;
        }

        _roster?.Dispose();
        _textRoster?.Dispose();

#if !STANDALONE
        if (_lessons is not null)
        {
            _lessons.OnClass -= MarkNotBreaking;
            _lessons.OnAfterSchool -= MarkAfterSchool;
            _lessons.OnBreakingTime -= MarkBreaking;
            _lessons.CurrentTimeStateChanged -= OnTimeStateChanged;
            _lessons = null;
        }
#endif

        AlescoCameraSignal.Stop();
        // 摄像头可能还热着，一定要关掉，否则指示灯会一直亮。
        return CameraPicker.DisposeAllAsync();
    }

    private void OnRosterFileChanged(object? sender, EventArgs e) =>
        Dispatcher.UIThread.Post(OnRosterChanged);

    private void OnRosterChanged()
    {
        // 权重是按名字全局存的，多份名单共用一本字典。切到名单 2 时不能把
        // 只在名单 1 里出现过的权重删掉，所以清理范围取所有名单的并集。
        var valid = new HashSet<string>(StringComparer.Ordinal);
        foreach (var profile in _settings.RosterProfiles)
        {
            foreach (var name in RosterService.ReadNames(Path.Combine(_configFolder, profile.FileName)))
            {
                valid.Add(name);
            }
        }

        foreach (var name in _textRoster?.Names ?? Array.Empty<string>())
        {
            valid.Add(name);
        }

        _settings.PruneWeights(valid);
        _window?.RefreshCounter();
        SaveSettingsInternal();

        if (_suppressRosterContentEvent)
        {
            // 这次刷新是 SwitchRoster 的副作用，只发「切换」不发「内容变化」。
            _suppressRosterContentEvent = false;
            return;
        }

        _events.PublishRosterContentChanged(
            BuildRosterArgs(_settings.ActiveRosterIndex, "file"));
    }

    #region 悬浮窗与名单

    private void ShowPickerWindow()
    {
        if (_roster is null)
        {
            return;
        }

        // 已经建过窗口（只是被 Hide 了）就直接叫回来，趁便恢复置顶重申。
        if (_window is not null)
        {
            if (_window.IsHidden)
            {
                _window.SetHidden(false);
            }

            return;
        }

        _window = new PickerWindow(_settings, _roster, this);
        _window.PickRequested += (_, _) => RequestPick(PickRequest.FromWindow());
        _window.PhotoRegionPickRequested += (_, _) => OpenPhotoRegionPick();
        // 动画播到一半时点钮，含义是「跳过动画」，而不是「再抽一次」。
        _window.SkipRequested += (_, _) => RevealWindow.SkipAnimation();
        _window.SettingsChanged += (_, _) => SaveSettingsInternal();
        _window.HideRequested += (_, _) => SetFloatingWindowVisible(false);
#if STANDALONE
        _window.SettingsRequested += (_, _) => SettingsRequested?.Invoke(this, EventArgs.Empty);
        _window.ExitRequested += (_, _) => ExitRequested?.Invoke(this, EventArgs.Empty);
#endif
        _window.Show();
    }

    /// <summary>
    /// 显示 / 隐藏悬浮窗，并把状态写进设置，重启后仍然记得。
    /// </summary>
    /// <remarks>
    /// 以前隐藏只调 <c>Hide()</c>，还会被置顶定时器带 <c>SWP_SHOWWINDOW</c> 拉回来；
    /// 现在 <see cref="PickerWindow.SetHidden"/> 会同时挂起定时器，设置页也能随时叫回来，
    /// 不用再重启 ClassIsland。
    /// </remarks>
    public void SetFloatingWindowVisible(bool visible)
    {
        _settings.HideFloatingWindow = !visible;
        SaveSettingsInternal();

        if (visible)
        {
            Dispatcher.UIThread.Post(ShowPickerWindow, DispatcherPriority.Background);
        }
        else
        {
            // 藏起来时正在播的动画会被掐掉，掐掉的动画不会再回调收尾，「正在播」的标记得手动清。
            ReleaseAnimation();
            RevealWindow.CloseCurrent();
            _window?.SetHidden(true);
        }

        // 广播状态变化，自动化「当隐藏时 / 当显示时」触发器据此触发。
        PublishVisibility(visible);
    }

    /// <summary>切换悬浮窗显隐，全局快捷键用。当前隐藏就显示，当前显示就隐藏。</summary>
    public void ToggleFloatingWindowVisible() => SetFloatingWindowVisible(_settings.HideFloatingWindow);

    /// <summary>悬浮窗当前是否可见（未隐藏）。</summary>
    public bool IsFloatingWindowVisible => !_settings.HideFloatingWindow;

    private void PublishVisibility(bool visible)
    {
        if (_lastPublishedVisible == visible)
        {
            return;
        }

        _lastPublishedVisible = visible;
        _events.PublishFloatingWindowVisibility(visible);
    }

    /// <summary>设置页改了快捷键后，让快捷键服务重新注册（找不到服务就静默忽略）。</summary>
    public void ApplyHotkey()
    {
#if STANDALONE
        HotkeyChanged?.Invoke(this, EventArgs.Empty);
#else
        var svc = IAppHost.Host?.Services
            .GetServices<IHostedService>()
            .OfType<PickerHotkeyService>()
            .FirstOrDefault();
        svc?.ApplyHotkey();
#endif
    }

    /// <summary>设置页改动后统一热应用：全屏置顶开关、姿态模型缓存、手势钩子。</summary>
    public void ApplyNewFeatureSettings()
    {
        _window?.SetFullscreenKeepVisible(_settings.FullscreenKeepVisible);
        RefreshPoseModel();
        ApplyGestureRestore();
    }

    /// <summary>姿态模型是否已在配置目录里（设置页显示下载状态）。</summary>
    public bool IsPoseModelPresent => PoseModel.IsModelPresent(_configFolder);

    /// <summary>
    /// 按需下载姿态模型。返回是否成功；下载完释放旧实例，下次拍照会用新模型。
    /// </summary>
    public async Task<bool> DownloadPoseModelAsync(IProgress<double>? progress = null)
    {
        var ok = await PoseModel.EnsureModelAsync(_configFolder, progress);
        if (ok)
        {
            CameraPicker.ResetPoseModel();
        }
        return ok;
    }

    /// <summary>开启/关闭姿态优先后，设置页调用以释放模型缓存（关闭时省内存）。</summary>
    public void RefreshPoseModel()
    {
        if (!_settings.EnablePosePriority)
        {
            CameraPicker.ResetPoseModel();
        }
    }

    /// <summary>
    /// 按当前设置启用/停用「自定义位置手势恢复」全局鼠标钩子。
    /// 设置页改完区域、方式或参数后调用即可热更新，无需重启。
    /// </summary>
    public void ApplyGestureRestore()
    {
        _gestureHook?.Dispose();
        _gestureHook = null;

        if (!_settings.EnableGestureRestore)
        {
            return;
        }

        try
        {
            _gestureHook = new GestureRestoreHook(
                _settings.GestureRegionLeft, _settings.GestureRegionTop,
                _settings.GestureRegionRight, _settings.GestureRegionBottom,
                _settings.GestureRestoreMode, _settings.GestureClickCount,
                _settings.GestureClickWindow, _settings.GestureHoldSeconds,
                () =>
                {
                    // 钩子回调在系统线程上，必须切回 UI 线程再碰窗口。
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (_settings.HideFloatingWindow)
                        {
                            SetFloatingWindowVisible(true);
                        }
                    });
                });
        }
        catch (Exception)
        {
            // 钩子注册失败（权限/平台）就静默失效，不影响其它入口。
            _gestureHook = null;
        }
    }

#if STANDALONE
    /// <summary>独立版没有宿主容器，快捷键服务由程序入口持有，改了快捷键靠这个事件通知它。</summary>
    public event EventHandler? HotkeyChanged;

    /// <summary>右键菜单里点了「设置」。独立版没有宿主的设置窗口，由程序入口自己开。</summary>
    public event EventHandler? SettingsRequested;

    /// <summary>右键菜单里点了「退出」。</summary>
    public event EventHandler? ExitRequested;

    /// <summary>把藏起来的悬浮窗叫回来。托盘图标和「再次双击 exe」都走这里。</summary>
    public void ShowPicker() => SetFloatingWindowVisible(true);
#endif

    /// <summary>
    /// 切换到第 <paramref name="index"/> 份名单。
    /// </summary>
    /// <remarks>
    /// 走 <see cref="RosterService.SwitchTo"/> 换路径而不是换实例，悬浮窗持有的名单引用
    /// 一直有效；切换后自动触发一次名单变更，权重清理和圆钮计数都会跟着刷新。
    /// </remarks>
    public void SwitchRoster(int index, string reason = "manual")
    {
        if (_roster is null)
        {
            return;
        }

        index = ClampIndex(index, _settings.RosterProfiles.Count);
        var target = RosterPathFor(index);
        // SwitchTo 在路径真的变了时才发 RosterChanged。那一次内容变更是切换的副作用，
        // 不该让「当档案内容变化时」也跟着响一次；路径没变时则照常放行。
        _suppressRosterContentEvent = !string.Equals(
            Path.GetFullPath(target), Path.GetFullPath(_roster.RosterPath),
            StringComparison.OrdinalIgnoreCase);
        _settings.ActiveRosterIndex = index;
        _roster.SwitchTo(target);
        SaveSettingsInternal();
        _window?.RefreshCounter();
        _events.PublishRosterSwitched(BuildRosterArgs(index, reason));
    }

    /// <summary>
    /// 加一份名单档案：分配一个没被占用的文件名，建好示例文件后直接切过去。
    /// </summary>
    /// <returns>新档案的 1 基序号；已达上限或未就绪时返回 -1。</returns>
    public int AddRoster(string? name)
    {
        var profiles = _settings.RosterProfiles;
        if (profiles.Count >= RosterSlots || _roster is null)
        {
            return -1;
        }

        var index = profiles.Count + 1;
        var display = string.IsNullOrWhiteSpace(name) ? $"名单 {index}" : name.Trim();
        if (display.Length > 40)
        {
            display = display[..40];
        }

        var used = new HashSet<string>(profiles.Select(x => x.FileName),
            StringComparer.OrdinalIgnoreCase);
        string fileName;
        var candidate = index;
        do
        {
            fileName = RosterFileName(candidate++);
        } while (used.Contains(fileName));

        profiles.Add(new RosterProfile { Name = display, FileName = fileName });
        // 档案列表变长了，缓存里的序号仍有意义，但新档案绝不能命中旧缓存。
        _profileRosters.Clear();
        // RosterService.SwitchTo 会在文件不存在时建一份带说明的示例名单。
        SwitchRoster(index, "add");
        return index;
    }

    /// <summary>给档案改名。只改显示名，名单文件与其中的内容都不动。</summary>
    public bool RenameRoster(int index, string? name)
    {
        var profiles = _settings.RosterProfiles;
        if (profiles.Count == 0 || string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        var display = name.Trim();
        if (display.Length == 0)
        {
            return false;
        }

        if (display.Length > 40)
        {
            display = display[..40];
        }

        profiles[ClampIndex(index, profiles.Count) - 1].Name = display;
        SaveSettingsInternal();
        return true;
    }

    /// <summary>上一次删除名单文件时出的问题，设置页里显示给用户。</summary>
    public string? LastRosterFileDeleteError { get; private set; }

    /// <summary>
    /// 删掉一份名单档案，至少保留一份。<paramref name="deleteFile"/> 为真时连名单文件一起删；
    /// 默认只从列表移除，避免一次误点就把写好的名单抹掉。
    /// </summary>
    public bool RemoveRoster(int index, bool deleteFile = false)
    {
        var profiles = _settings.RosterProfiles;
        if (profiles.Count <= 1 || _roster is null)
        {
            return false;
        }

        var i = ClampIndex(index, profiles.Count) - 1;
        // 先把文件名记下来：RemoveAt 之后就取不到了。
        var fileToDelete = deleteFile
            ? Path.Combine(_configFolder, profiles[i].FileName)
            : null;
        profiles.RemoveAt(i);
        // 后面的档案序号整体前移，按旧序号缓存的名单实例全部作废。
        _profileRosters.Clear();
        if (_settings.ActiveRosterIndex > i + 1)
        {
            _settings.ActiveRosterIndex--;
        }

        _settings.ActiveRosterIndex = ClampIndex(_settings.ActiveRosterIndex, profiles.Count);
        // 即使删的是别的档案，也顺手确认一次路径——权重清理和计数都要跟着刷新。
        _roster.SwitchTo(RosterPathFor(_settings.ActiveRosterIndex));
        OnRosterChanged();

        LastRosterFileDeleteError = null;
        if (fileToDelete is not null)
        {
            try
            {
                // 只删插件配置目录里的文件。配置万一被改过指向别处，绝不跟着删。
                var configRoot = Path.GetFullPath(_configFolder)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) +
                    Path.DirectorySeparatorChar;
                var full = Path.GetFullPath(fileToDelete);
                if (!full.StartsWith(configRoot, StringComparison.OrdinalIgnoreCase))
                {
                    LastRosterFileDeleteError = "名单文件路径不在插件目录内，为安全起见没有删除文件。";
                }
                else if (File.Exists(full))
                {
                    File.Delete(full);
                }
            }
            catch (Exception ex)
            {
                LastRosterFileDeleteError = $"名单文件没删掉（档案已移除）：{ex.Message}";
            }
        }

        return true;
    }

    /// <summary>
    /// 重新读名单（设置页「刷新名单」按钮 / 自动化「重新载入指定档案」）。
    /// 指定档案名时只重读那一份，不切当前档案；名字找不到就退回刷新当前档案。
    /// </summary>
    public void ReloadRoster(string? profileName = null)
    {
        var index = FindProfileIndex(profileName);
        if (index > 0 && index != ClampIndex(_settings.ActiveRosterIndex, _settings.RosterProfiles.Count))
        {
            if (_profileRosters.TryGetValue(index, out var cached))
            {
                cached.Reload();
            }

            _events.PublishRosterContentChanged(BuildRosterArgs(index, "automation"));
            OnRosterChanged();
            return;
        }

        _roster?.Reload();
        _textRoster?.Reload();
        OnRosterChanged();
    }

    #region 自动化：抽选限制与禁用

    /// <summary>把抽选限制成「只能拍照」或「只能名单」；首次限制时记下当时的模式。</summary>
    public void SetPickRestriction(string restriction)
    {
        var value = restriction == "photo" ? "photo"
            : restriction == "roster" ? "roster"
            : "none";

        if (value == "none")
        {
            RestorePickMode();
            return;
        }

        if (_settings.PickRestriction == "none")
        {
            _settings.ModeBeforeRestriction = (int)_settings.Mode;
        }

        _settings.PickRestriction = value;
        // 菜单和圆钮都跟着变：照片模式直接进 Photo；名单侧沿用之前的不重复设置，
        // 之前是拍照 / 小组 / 混合这类与名单无关的模式就退回纯随机。
        var previous = (PickMode)_settings.ModeBeforeRestriction;
        _settings.Mode = value == "photo"
            ? PickMode.Photo
            : previous is PickMode.Random or PickMode.NoRepeat ? previous : PickMode.Random;

        SaveSettingsInternal();
        _window?.RefreshCounter();
    }

    /// <summary>还原到「仅允许 …」行动触发之前的抽人模式。</summary>
    public void RestorePickMode()
    {
        if (_settings.PickRestriction == "none")
        {
            return;
        }

        if (_settings.ModeBeforeRestriction >= 0)
        {
            _settings.Mode = (PickMode)_settings.ModeBeforeRestriction;
        }

        _settings.PickRestriction = "none";
        _settings.ModeBeforeRestriction = -1;
        SaveSettingsInternal();
        _window?.RefreshCounter();
    }

    /// <summary>禁用 / 启用所有抽选入口。显隐、位置等其它入口不受影响。</summary>
    public void SetPickDisabled(bool disabled)
    {
        _settings.PickDisabled = disabled;
        SaveSettingsInternal();
        if (disabled)
        {
            _window?.FlashMessage("随机抽人已禁用");
        }
        else
        {
            _window?.FlashMessage("随机抽人已启用");
        }
    }

    #endregion

    /// <summary>设置页改了 HTTP 端口/开关之后调一下。</summary>
    public void RestartHttpApi() => _http?.Restart();

    /// <summary>设置页改了悬浮窗缩放系数之后调一下，让圆钮按新直径重排。</summary>
    public void ApplyFloatingScale() => Dispatcher.UIThread.Post(() => _window?.ApplySize());

    /// <summary>设置页改了透明度 / 闲置设置后，让悬浮窗立刻重刷外观与计时器。</summary>
    public void ApplyWindowAppearance() =>
        Dispatcher.UIThread.Post(() => _window?.ApplyAppearance());

    #region 位置与自动还原

    /// <summary>把悬浮窗此刻的位置记为默认位置。</summary>
    public void SetDefaultWindowPosition()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_window is not null && !_window.IsHidden)
            {
                _window.CapturePosition();
            }

            _settings.DefaultWindowX = _settings.WindowX;
            _settings.DefaultWindowY = _settings.WindowY;
            SaveSettingsInternal();
        });
    }

    /// <summary>清掉默认位置，自动还原相关开关随之失效。</summary>
    public void ClearDefaultWindowPosition()
    {
        _settings.DefaultWindowX = int.MinValue;
        _settings.DefaultWindowY = int.MinValue;
        SaveSettingsInternal();
    }

    /// <summary>
    /// 把悬浮窗挪回默认位置，并广播一次「位置还原」事件供自动化触发器使用。
    /// 没设过默认位置时什么也不做，返回 false。
    /// </summary>
    public bool RestoreWindowPosition(string reason = "manual")
    {
        if (!_settings.HasDefaultPosition)
        {
            return false;
        }

        var x = _settings.DefaultWindowX;
        var y = _settings.DefaultWindowY;
        Dispatcher.UIThread.Post(() =>
        {
            if (_window is not null && !_window.IsHidden)
            {
                _window.RestorePosition(x, y);
            }
            else
            {
                // 窗口还藏着：先把位置记下，等它显示出来时自然落在默认位。
                _settings.WindowX = x;
                _settings.WindowY = y;
            }

            SaveSettingsInternal();
        });

        _events.PublishWindowPositionRestored(reason);
        return true;
    }

    /// <summary>当前位置离默认位置有多远（像素）；没设默认位置时返回 0。</summary>
    public double PositionOffsetFromDefault
    {
        get
        {
            if (!_settings.HasDefaultPosition ||
                _settings.WindowX == int.MinValue || _settings.WindowY == int.MinValue)
            {
                return 0;
            }

            var dx = (double)_settings.WindowX - _settings.DefaultWindowX;
            var dy = (double)_settings.WindowY - _settings.DefaultWindowY;
            return Math.Sqrt(dx * dx + dy * dy);
        }
    }

    /// <summary>悬浮窗进入闲置状态时的回调：必要时顺手还原位置。</summary>
    public void OnWindowIdle()
    {
        if (_settings.AutoRestoreOnIdle)
        {
            RestoreWindowPosition("idle");
        }
    }

    /// <summary>设置页改了定时时刻后调一下，让新时刻可以立刻生效。</summary>
    public void RefreshAutoRestoreSchedule() => _lastRestoreSlot = string.Empty;

    private void StartScheduleTimer()
    {
        _scheduleTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        _scheduleTimer.Tick -= OnScheduleTick;
        _scheduleTimer.Tick += OnScheduleTick;
        _scheduleTimer.Start();
    }

    private void OnScheduleTick(object? sender, EventArgs e)
    {
        var now = DateTime.Now;
        if (!ParseRestoreTimes(_settings.AutoRestoreTimes).Contains(now.ToString("HH:mm")))
        {
            return;
        }

        var slot = now.ToString("yyyyMMdd-HHmm");
        if (_lastRestoreSlot == slot)
        {
            return;
        }

        _lastRestoreSlot = slot;
        RestoreWindowPosition("schedule");
    }

    /// <summary>把「12:00,17:30」这样的文本解析成 HH:mm 集合，无效项直接忽略。</summary>
    public static HashSet<string> ParseRestoreTimes(string text)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var part in (text ?? string.Empty).Split(
                     new[] { ',', '，', ';', '；', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (TimeSpan.TryParse(part.Trim(), out var t) &&
                t >= TimeSpan.Zero && t < TimeSpan.FromDays(1))
            {
                set.Add(t.ToString(@"hh\:mm"));
            }
        }

        return set;
    }

    #endregion

    #region 课间状态

    private void MarkNotBreaking(object? sender, EventArgs e) =>
        Dispatcher.UIThread.Post(() => _onBreak = false);

    /// <summary>放学也按「下课后」处理：同样把悬浮窗还原到默认位置。</summary>
    private void MarkAfterSchool(object? sender, EventArgs e) =>
        Dispatcher.UIThread.Post(() =>
        {
            _onBreak = false;
            if (_settings.AutoRestoreOnBreak)
            {
                RestoreWindowPosition("afterSchool");
            }
        });

    private void MarkBreaking(object? sender, EventArgs e) =>
        Dispatcher.UIThread.Post(() => EnterBreaking());

    /// <summary>兜底：不管状态变成了什么，直接按当前状态重算，避免漏接事件后状态卡死。</summary>
    private void OnTimeStateChanged(object? sender, EventArgs e) =>
        Dispatcher.UIThread.Post(() =>
        {
#if STANDALONE
            const bool breaking = false;
#else
            var breaking = _lessons is not null && _lessons.CurrentState == TimeState.Breaking;
#endif
            if (breaking && !_onBreak)
            {
                EnterBreaking();
            }

            _onBreak = breaking;
        });

    /// <summary>进入课间：按设置自动还原位置（只在这次状态跳变时做）。</summary>
    private void EnterBreaking()
    {
        if (_onBreak)
        {
            return;
        }

        _onBreak = true;
        if (_settings.AutoRestoreOnBreak)
        {
            RestoreWindowPosition("break");
        }
    }

    #endregion

    #endregion

    private void SaveSettingsInternal()
    {
        _window?.CapturePosition();
        _settings.Save(_settingsPath);
        // 广播出去，让设置页把自己刷成最新值。
        // 悬浮钮右键菜单和设置页是同一份设置的两个入口，两边显示必须一致。
        SettingsSaved?.Invoke(this, EventArgs.Empty);
    }

    #region 抽选记录与课程状态

    /// <summary>
    /// 描述抽选当下的时间状态：能读到课程服务就写「数学 · 上课」这类文本，
    /// 读不到科目名也至少留下「上课 / 课间 / 放学」。
    /// </summary>
    /// <remarks>
    /// 科目名走反射读 <c>CurrentSubject.Name</c>——不同宿主版本里这个属性的
    /// 声明位置不完全一样；反射读不到只是少一段科目名，不会让插件编译或运行失败。
    /// </remarks>
    public string DescribeLessonState()
    {
#if STANDALONE
        return "独立版（无课表）";
#else
        if (_lessons is null)
        {
            return "未获取课程状态";
        }

        var stateText = _lessons.CurrentState switch
        {
            TimeState.OnClass => "上课",
            TimeState.PrepareOnClass => "准备上课",
            TimeState.Breaking => "课间",
            TimeState.AfterSchool => "放学",
            _ => "未排课"
        };

        var subject = ReadSubjectName(_lessons);
        return string.IsNullOrWhiteSpace(subject) ? stateText : subject + " · " + stateText;
#endif
    }

    private static string? ReadSubjectName(object lessons)
    {
        try
        {
            var subject = lessons.GetType().GetProperty("CurrentSubject")?.GetValue(lessons);
            var name = subject?.GetType().GetProperty("Name")?.GetValue(subject) as string;
            return string.IsNullOrWhiteSpace(name) ? null : name!.Trim();
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// 所有抽选结果的统一出口：补上时间状态 → 广播给自动化触发器 → 写一条历史。
    /// 三条抽选路线（名单 / 小组 / 拍照）都从这儿过，不会漏记。
    /// </summary>
    private void PublishPick(PickEventArgs args)
    {
        args.LessonState = DescribeLessonState();
        _events.Publish(args);
        _history.Append(args, _settings);
        SpeakPickedNames(args);
    }

    /// <summary>
    /// 名单抽中后朗读名字；拍照抽人和小组抽选不朗读。
    /// 朗读排进后台队列，这里不会被语音引擎拖住。
    /// </summary>
    private void SpeakPickedNames(PickEventArgs args)
    {
        // URL 的 speech=0/1 只覆盖这一抽，不改用户的日常设置。
        var enabled = args.SpeechEnabled ?? _settings.EnableSpeechOnPick;
        var canSpeak = enabled &&
            (args.Source == PickSource.Roster || args.Source == PickSource.Text) &&
            args.Names.Count > 0;

        if (!canSpeak)
        {
            // 拍照 / 小组 / 没开朗读也算新一轮抽人：把上一句没念完的打断。
            _speech.Cancel();
            return;
        }

        // Enqueue 自带打断逻辑，把新名字排进去即可。
        _speech.Enqueue(string.Join("、", args.Names),
            args.SpeechRate ?? _settings.SpeechRate,
            args.SpeechVolume ?? _settings.SpeechVolume,
            string.IsNullOrWhiteSpace(args.SpeechVoice)
                ? _settings.SpeechVoiceName
                : args.SpeechVoice);
    }

    #endregion

    #region 抽选入口

    /// <summary>
    /// 请求抽一次。可以从任何线程调用，内部统一切回 UI 线程。
    /// </summary>
    public void RequestPick(PickRequest request)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            ExecutePick(request);
            return;
        }

        Dispatcher.UIThread.Post(() => ExecutePick(request));
    }

    private void ExecutePick(PickRequest request)
    {
        // 上一轮还在演的时候再点没有意义：结果已经定好了，硬插进去只会让画面和中选者对不上。
        if (_animating)
        {
            return;
        }

        if (_roster is null)
        {
            return;
        }

        // 自动化「禁用随机抽人」：所有抽选入口一处闸门全拦，
        // 显示 / 隐藏悬浮窗等其它行动不受影响。
        if (_settings.PickDisabled)
        {
            _window?.FlashMessage("随机抽人已禁用");
            return;
        }

        // 课间禁用：所有入口（悬浮窗 / URL / HTTP / 自动化）都汇到这里，一处闸门全拦。
        if (_settings.DisableDuringBreak && _onBreak)
        {
            _window?.FlashMessage("课间禁用");
            return;
        }

        // 自动化「仅允许拍照 / 仅允许名单」是硬限制：哪怕 URL 明确要另一种，
        // 也按当前限制改写这一抽。名单侧沿用日常的不重复设置。
        if (_settings.PickRestriction is "photo" or "roster")
        {
            var rosterMode = _settings.Mode is PickMode.Random or PickMode.NoRepeat
                ? _settings.Mode
                : PickMode.Random;
            request = request.With(
                kind: _settings.PickRestriction == "photo" ? PickKind.Photo : PickKind.Roster,
                mode: rosterMode,
                // 「仅允许拍照」时连混入文字抽选也要关掉，否则限制会被概率绕过。
                honorPhotoTextChance: false);
        }

        // 打断点名：开着时新抽选立刻关掉上一条还没播完的中央大字
        //（上一条提醒在 SendNotification 里本来就取消了）；关着时上一次点名
        // 还在播（约等于大字停留时长内）就忽略新的请求，不去打断它。
        var sinceLast = (DateTime.UtcNow - _lastPickAt).TotalSeconds;
        if (!_settings.InterruptPreviousPick && sinceLast < Math.Max(0.5, _settings.RevealSeconds))
        {
            return;
        }

        if (_settings.InterruptPreviousPick)
        {
            RevealWindow.CloseCurrent();
        }

        _lastPickAt = DateTime.UtcNow;

        // 外部明确要小组时，压过插件当前的日常模式。
        if (request.Kind == PickKind.Group || request.Mode == PickMode.Group)
        {
            PickFromGroup(request);
            return;
        }

        var kind = request.Kind == PickKind.Auto
            ? _settings.Mode switch
            {
                PickMode.Photo => PickKind.Photo,
                PickMode.Group => PickKind.Group,
                PickMode.Mixed => PickKind.Mixed,
                _ => PickKind.Roster
            }
            : request.Kind;

        if (kind == PickKind.Group)
        {
            PickFromGroup(request);
            return;
        }

        if (kind == PickKind.Mixed)
        {
            // 名单侧按设置选「本轮内不重复」还是「纯随机」，抽完由 PickFromRoster 还原，
            // 不会把用户的日常模式改掉。
            var rosterMode = _settings.MixedRosterNoRepeat
                ? PickMode.NoRepeat
                : PickMode.Random;

            // 混合模式：这一抽先掷一次骰子，决定整条路线是拍照还是名单。
            // 走拍照时关掉「混入文字抽选」——混合本身已经是一次随机，
            // 再叠一层概率会让实际拍照率远低于设置里的数字。
            if (RollMixedPhoto())
            {
                // 带上名单侧模式：万一拍照失败退回名单，那一抽也按同样的轮次规则。
                PickFromPhoto(ApplyPhotoCount(request)
                    .With(mode: rosterMode, honorPhotoTextChance: false));
                return;
            }

            PickFromRoster(request.With(mode: rosterMode));
            return;
        }

        if (kind == PickKind.Photo)
        {
            // 按设定的概率改成抽名字。掷骰子用密码学随机数，
            // 和抽人用的是同一个源，不会出现「每次开机前几抽都一样」。
            // 外部明确指定拍照时（HonorPhotoTextChance=false）不做这件事。
            if (request.HonorPhotoTextChance && RollTextChance())
            {
                PickFromRoster(request);
                return;
            }

            PickFromPhoto(ApplyPhotoCount(request));
            return;
        }

        PickFromRoster(request);
    }

    private bool RollTextChance()
    {
        var chance = Math.Clamp(_settings.PhotoTextChance, 0, 100);
        return chance > 0 && RandomNumberGenerator.GetInt32(100) < chance;
    }

    /// <summary>混合模式这一抽是否走拍照。0 = 永远名单，100 = 永远拍照。</summary>
    private bool RollMixedPhoto()
    {
        var chance = Math.Clamp(_settings.MixedPhotoChance, 0, 100);
        return chance > 0 && RandomNumberGenerator.GetInt32(100) < chance;
    }

    /// <summary>
    /// 悬浮窗点击等「没写人数」的请求，在拍照时按设置里的「一次抽几人」补齐。
    /// URL 的 <c>?count=</c> / <c>/photomulti</c>、以及填了人数的自动化行动写了人数，原样保留。
    /// </summary>
    private PickRequest ApplyPhotoCount(PickRequest request)
    {
        if (request.CountSpecified)
        {
            return request;
        }

        var count = Math.Clamp(_settings.PhotoPickCount, 1, 12);
        return count > 1 ? request.With(count: count) : request;
    }

    /// <summary>
    /// 抽一个小组：按设置里的「每组人数」把当前名单切组，从本轮没抽过的组里挑一组，
    /// 大字显示组名和组员。组有独立的轮次记录，不占按人抽选的「本轮已抽」。
    /// </summary>
    private void PickFromGroup(PickRequest request)
    {
        if (_roster is null)
        {
            return;
        }

        var groups = GroupService.Build(_roster.Names, _settings.GroupSize);
        var reveal = request.ShowCenterReveal ?? _settings.ShowCenterReveal;
        var notify = request.ShowNotification ?? _settings.ShowNotification;

        if (groups.Count == 0)
        {
            if (reveal)
            {
                Reveal("名单是空的", isHint: true);
            }

            return;
        }

        var group = GroupService.Pick(groups, _settings);
        SaveSettingsInternal();
        _window?.RefreshCounter();

        var members = string.Join("、", group.Members);
        // 组名一行、组员一行。中央大字会逐行独立居中，行宽不同也不会歪。
        var lines = group.Label + "\n" + members;

        if (reveal)
        {
            Reveal(lines, isHint: false, null, 0.5);
        }

        if (notify)
        {
            SendNotification(group.Label + "：" + members);
        }

        var rosterInfo = BuildRosterArgs(_settings.ActiveRosterIndex, "group");
        PublishPick(new PickEventArgs
        {
            Names = group.Members,
            DisplayText = lines,
            Source = PickSource.Group,
            Mode = PickMode.Group,
            Count = 1,
            Origin = request.Origin,
            SpeechEnabled = request.SpeechEnabled,
            SpeechVoice = request.SpeechVoice,
            SpeechRate = request.SpeechRate,
            SpeechVolume = request.SpeechVolume,
            RosterName = rosterInfo.Name,
            RosterIndex = rosterInfo.Index,
            RosterFileName = rosterInfo.FileName
        });
    }

    /// <summary>
    /// 按名单抽（支持一次抽多人、加权、以及 URL 指定的名单）。
    /// </summary>
    /// <param name="note">附带说明，比如从拍照模式退回来的原因。</param>
    private void PickFromRoster(PickRequest request, string? note = null)
    {
        if (_roster is null)
        {
            return;
        }

        var (roster, rosterName, rosterIndex, rosterFileName) = ResolvePickTarget(request);
        var count = request.NormalizedCount(Math.Max(1, roster.Names.Count));
        var reveal = request.ShowCenterReveal ?? _settings.ShowCenterReveal;
        var notify = request.ShowNotification ?? _settings.ShowNotification;

        // 外部可以临时指定「随机 / 不重复」，抽完就还原，不改动用户的日常模式。
        var originalMode = _settings.Mode;
        if (request.Mode is { } overrideMode)
        {
            _settings.Mode = overrideMode;
        }

        List<string> names;
        try
        {
            names = roster.PickMany(_settings, count);
        }
        finally
        {
            _settings.Mode = originalMode;
        }

        SaveSettingsInternal();

        if (names.Count == 0)
        {
            _window?.RefreshCounter();
            // 名单是空的——与其静悄悄什么都不发生，不如直接把话说清楚。
            if (reveal)
            {
                Reveal(note ?? "名单是空的", isHint: true);
            }

            return;
        }

        var text = string.Join("、", names);

        // 抽选动画（来自 #2）：只给「中央大字、一次抽一人」这一种情况演。
        // 结果上面已经定好了，动画只负责演；提醒、朗读、自动化事件都等动画结束才发，免得提前剧透。
        var plan = reveal && names.Count == 1
            ? RevealAnimationPlanner.Build(_settings.AnimationStyle, roster.Names, names[0], _settings)
            : null;
        if (plan is not null)
        {
            _animating = true;
            _window?.SetBusy(PickerBusyKind.Animating);
            var hold = TimeSpan.FromSeconds(Math.Clamp(_settings.RevealSeconds, 0.5, 30));
            RevealWindow.Play(plan, _settings.RevealFontSize, _window?.Accent ?? DefaultAccent, hold, () =>
            {
                _animating = false;
                // SetBusy(None) 会顺手刷新剩余人数，这一刻才刷，否则等于提前剧透。
                _window?.SetBusy(PickerBusyKind.None);
                // 动画演完才算「这一抽」结束，打断判定从这一刻起算。
                _lastPickAt = DateTime.UtcNow;
                FinishRosterPick();
            });
            return;
        }

        _window?.RefreshCounter();
        FinishRosterPick();

        void FinishRosterPick()
        {
            if (reveal)
            {
                // 一次抽多人时名字会很长，字小一点才放得下。
                Reveal(text, isHint: false, note, names.Count > 1 ? 0.66 : 1.0);
            }

            if (notify)
            {
                SendNotification(text);
            }

            PublishPick(new PickEventArgs
            {
                Names = names,
                DisplayText = text,
                Source = ReferenceEquals(roster, _roster) ? PickSource.Roster : PickSource.Text,
                Mode = request.Mode ?? originalMode,
                Count = names.Count,
                Note = note,
                Origin = request.Origin,
                SpeechEnabled = request.SpeechEnabled,
                SpeechVoice = request.SpeechVoice,
                SpeechRate = request.SpeechRate,
                SpeechVolume = request.SpeechVolume,
                RosterName = rosterName,
                RosterIndex = rosterIndex,
                RosterFileName = rosterFileName
            });
        }
    }

    /// <summary>
    /// 解开「正在播动画」的封锁，并把悬浮钮恢复成剩余人数。
    /// </summary>
    /// <remarks>只在动画被中途掐掉的地方调用（藏窗口、插件停止）；正常播完的回调自己会解。</remarks>
    private void ReleaseAnimation()
    {
        if (!_animating)
        {
            return;
        }

        _animating = false;
        _window?.SetBusy(PickerBusyKind.None);
    }

    /// <summary>
    /// 拍照抽人：开摄像头、拍一张、检测、随机挑一个或多个裁出来。
    /// </summary>
    /// <remarks>
    /// 整个过程要一两秒，全程在后台线程上跑，UI 只负责显示忙碌态。
    /// 检测不到人脸就退回按名单抽，并在卡片上说明原因——静默失败比抽错人更让人摸不着头脑。
    /// 摄像头正让给 Alesco 班级（看班）时同样退回名单，不去抢摄像头。
    /// </remarks>
    private void PickFromPhoto(PickRequest request)
    {
        if (_shooting)
        {
            return;
        }

        if (CameraPicker.IsYielding)
        {
            PickFromRoster(request, YieldNote);
            return;
        }

        _shooting = true;
        _window?.SetBusy(PickerBusyKind.Shooting);

        var count = Math.Clamp(request.Count <= 0 ? 1 : request.Count, 1, 12);
        var reveal = request.ShowCenterReveal ?? _settings.ShowCenterReveal;
        var notify = request.ShowNotification ?? _settings.ShowNotification;

        _ = Task.Run(async () =>
        {
            var result = await CameraPicker.CaptureAndPickAsync(
                _settings, PluginDirectory, _configFolder, count);
            Dispatcher.UIThread.Post(() =>
            {
                _shooting = false;
                _window?.SetBusy(PickerBusyKind.None);

                if (result.Success && result.Portraits.Count > 0)
                {
                    PublishPhotoResult(result, request, reveal, notify);
                    return;
                }

                // 拍不到 / 认不出来就退回名单，但要把原因说清楚。
                PickFromRoster(request, result.Yielded
                    ? YieldNote
                    : $"拍照失败:{result.Message}，已改为按名单抽取");
            });
        });
    }

    /// <summary>摄像头让给看班时，退回名单抽取附带的说明。</summary>
    private const string YieldNote = "摄像头正被看班使用，已改为按名单抽取";

    /// <summary>
    /// 拍照抽到人了：弹人像、发提醒、记一条历史。普通拍照和局部框选都从这儿过，展示口径一致。
    /// </summary>
    private void PublishPhotoResult(ShotResult result, PickRequest request, bool reveal, bool notify)
    {
        if (reveal)
        {
            RevealWindow.Show(result.Portraits, null,
                _settings.PortraitHeight,
                TimeSpan.FromSeconds(Math.Clamp(_settings.RevealSeconds, 0.5, 30)),
                _window?.Accent ?? DefaultAccent);
        }

        if (notify)
        {
            SendNotification(result.Message);
        }

        PublishPick(new PickEventArgs
        {
            Names = Array.Empty<string>(),
            DisplayText = result.Message,
            Source = PickSource.Photo,
            Mode = PickMode.Photo,
            Count = result.Portraits.Count,
            Origin = request.Origin,
            SpeechEnabled = request.SpeechEnabled,
            SpeechVoice = request.SpeechVoice,
            SpeechRate = request.SpeechRate,
            SpeechVolume = request.SpeechVolume,
            // B 版特写是「抽到的人」，A 版是整帧原图；记录里都要能找到位置。
            PhotoPaths = result.CloseupPhotoPaths,
            FullPhotoPath = result.FullPhotoPath
        });
    }

    /// <summary>
    /// 打开「局部拍照抽人」窗口：实时画面 + 手动拖框。抽完由窗口回调走正常的展示 / 记录链路。
    /// </summary>
    /// <remarks>
    /// 框选抽人不像普通拍照那样「认不出就退回名单」——用户明确框了那一块，
    /// 框里没人就该如实说没人，偷偷改成名单抽反而莫名其妙。所以失败只在悬浮钮上闪一句提示。
    /// </remarks>
    public void OpenPhotoRegionPick()
    {
        var window = new PhotoRegionWindow(_settings, PluginDirectory, _configFolder);
        window.PickFinished += (_, result) =>
        {
            if (result.Success && result.Portraits.Count > 0)
            {
                PublishPhotoResult(result, PickRequest.FromWindow(),
                    _settings.ShowCenterReveal, _settings.ShowNotification);
            }
            else
            {
                _window?.FlashMessage("框内无人");
            }
        };
        window.Show();
    }

    /// <summary>
    /// 文字抽选用的名单。
    /// </summary>
    /// <remarks>
    /// 开了「文字抽选用单独名单」就读那一份，否则还是主名单。
    /// 两份各自有各自的「本轮已抽」状态吗？——没有，共用一套。
    /// 名单隔离是为了圈定范围，不是为了各记各的进度。
    /// </remarks>
    private RosterService TextRoster
    {
        get
        {
            if (!_settings.SeparateTextRoster)
            {
                return _roster!;
            }

            _textRoster ??= new RosterService(
                Path.Combine(_configFolder, "名单-文字.txt"));

            return _textRoster;
        }
    }

    private RosterService ChooseRoster(PickRequest request) => request.Roster switch
    {
        PickRosterSource.Main => _roster!,
        PickRosterSource.Text => TextRoster,
        _ => TextRoster
    };

    /// <summary>
    /// 这一抽实际用哪份名单，以及该写进事件 / 自动化的档案信息。
    /// 指定档案名优先于「主名单 / 文字名单」；文字名单单独记名字，不冒充某份档案。
    /// </summary>
    private (RosterService Service, string Name, int Index, string FileName) ResolvePickTarget(
        PickRequest request)
    {
        if (!string.IsNullOrWhiteSpace(request.RosterProfile))
        {
            var resolved = ResolveProfile(request.RosterProfile);
            return (resolved.Service, resolved.Name, resolved.Index, resolved.FileName);
        }

        var service = ChooseRoster(request);
        if (_textRoster is not null && ReferenceEquals(service, _textRoster))
        {
            return (service, "文字名单", 0, "名单-文字.txt");
        }

        var info = BuildRosterArgs(_settings.ActiveRosterIndex, request.Origin);
        return (service, info.Name, info.Index, info.FileName);
    }

    #endregion

    #region 展示

    private void Reveal(string text, bool isHint, string? note = null, double sizeScale = 1.0)
    {
        // 复用已经开着的那个窗口（内部会处理），连点也不会叠出一摞。
        RevealWindow.Show(
            text,
            note,
            _settings.RevealFontSize * (isHint ? 0.42 : 1.0) * sizeScale,
            TimeSpan.FromSeconds(Math.Clamp(_settings.RevealSeconds, 0.5, 30)),
            _window?.Accent ?? DefaultAccent);
    }

    private static readonly Avalonia.Media.Color DefaultAccent =
        Avalonia.Media.Color.FromRgb(0x5B, 0x8D, 0xEF);

    private void SendNotification(string name)
    {
#if STANDALONE
        // 独立版没有 ClassIsland 主界面可以发提醒。
        _ = name;
#else
        // 提供方是宿主用 AddHostedService 建的，这里按类型把那一份取回来。
        var provider = IAppHost.Host?.Services
            .GetServices<IHostedService>()
            .OfType<PickerNotificationProvider>()
            .FirstOrDefault();
        if (provider is null)
        {
            return;
        }

        // 连着抽人时，上一条还没播完就来了下一条，主界面上会排队堆积。
        // 直接把上一条取消掉——用户只关心最新抽到的那个人。
        _lastRequest?.Cancel();

        var request = new NotificationRequest
        {
            MaskContent = NotificationContent.CreateTwoIconsMask("随机抽选", hasRightIcon: false, factory: x =>
            {
                // 遮罩只是个引子，压得短一点，让名字尽快出来；连着抽时也不至于一直卡在遮罩上。
                x.Duration = TimeSpan.FromSeconds(0.9);
                x.IsSpeechEnabled = false;
            }),
            OverlayContent = NotificationContent.CreateSimpleTextContent(name, factory: x =>
            {
                x.Duration = TimeSpan.FromSeconds(Math.Clamp(_settings.RevealSeconds + 2.0, 2.0, 30));
                x.IsSpeechEnabled = false;
            })
        };

        _lastRequest = request;
        provider.ShowNotification(request);
#endif
    }

    #endregion
}
