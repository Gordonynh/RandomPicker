using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using ClassIsland.RandomPicker.Models;
using ClassIsland.RandomPicker.Services;
#if !STANDALONE
using ClassIsland.Core.Abstractions.Controls;
using ClassIsland.Core.Abstractions.Services;
using ClassIsland.Core.Attributes;
using ClassIsland.Core.Models.Automation;
using ClassIsland.RandomPicker.Automation;
using ClassIsland.RandomPicker.Interop;

using ClassIsland.Shared;
using ClassIsland.Shared.Models.Automation;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Rule = ClassIsland.Core.Models.Ruleset.Rule;
using RuleGroup = ClassIsland.Core.Models.Ruleset.RuleGroup;
using Ruleset = ClassIsland.Core.Models.Ruleset.Ruleset;
#endif

namespace ClassIsland.RandomPicker.Views;

/// <summary>
/// 名单权重编辑器里的一行。滑条双向绑到 <see cref="WeightValue"/>，
/// 旁边的数值文本随动，右侧按钮一键恢复名单里写的权重。
/// </summary>
/// <remarks>行自己实现 <see cref="INotifyPropertyChanged"/>：滑条一拖，
/// 数值文本立刻跟着刷新，不依赖整表重建。</remarks>
public sealed class WeightRow : INotifyPropertyChanged
{
    private readonly PickerSettings _settings;
    private readonly Action _save;
    private readonly double _inlineWeight;

    public WeightRow(PickerSettings settings, Action save, int index, string name, double inlineWeight)
    {
        _settings = settings;
        _save = save;
        Index = index;
        Name = name;
        _inlineWeight = inlineWeight;
    }

    public int Index { get; }

    public string Name { get; }

    /// <summary>名单文件里写的权重，给这一行做个说明。</summary>
    public string InlineHint => Math.Abs(_inlineWeight - 1.0) < 0.001
        ? "默认 1"
        : $"名单 *{_inlineWeight.ToString("G", CultureInfo.InvariantCulture)}";

    /// <summary>滑条绑定的权重值（0 ~ 10，0 表示不参与抽选）。拖完立刻写盘。</summary>
    public double WeightValue
    {
        get => _settings.GetWeight(Name, _inlineWeight);
        set
        {
            value = Math.Round(Math.Clamp(value, 0, 10.0), 2);
            if (Math.Abs(value - _settings.GetWeight(Name, _inlineWeight)) < 0.005)
            {
                return;
            }

            _settings.SetWeight(Name, value);
            _save();
            Raise(nameof(WeightValue), nameof(WeightText));
        }
    }

    /// <summary>当前生效的权重，显示用。和 <see cref="WeightValue"/> 同步刷新。</summary>
    public string WeightText => _settings.GetWeight(Name, _inlineWeight) is var w && w == 0
        ? "不抽"
        : w.ToString("F2", CultureInfo.InvariantCulture);

    /// <summary>删掉本行的覆盖值，回落到名单文件里写的权重。</summary>
    public void Reset()
    {
        _settings.SetWeight(Name, null);
        _save();
        Raise(nameof(WeightValue), nameof(WeightText));
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Raise(params string[] names)
    {
        foreach (var name in names)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }
    }
}

/// <summary>
/// 右键菜单自定义列表里的一行：勾选框改显隐，两个按钮调顺序。
/// 不缓存 Visible，永远从 <see cref="PickerSettings.ContextMenuItems"/> 现读，
/// 这样「全部显示」「恢复默认」之后行里的勾选状态自动就是新的。
/// </summary>
public sealed class ContextMenuRow : INotifyPropertyChanged
{
    private readonly PickerSettings _settings;
    private readonly Action _save;
    private readonly Action _changed;

    public ContextMenuRow(PickerSettings settings, Action save, Action changed, string key)
    {
        _settings = settings;
        _save = save;
        _changed = changed;
        Key = key;
    }

    public string Key { get; }

    public string Label => ContextMenuCatalog.Label(Key);

    public bool Visible
    {
        get
        {
            var config = _settings.ContextMenuItems.FirstOrDefault(x => x.Key == Key);
            return config?.Visible ?? true;
        }
        set
        {
            var config = _settings.ContextMenuItems.FirstOrDefault(x => x.Key == Key);
            if (config is null || config.Visible == value)
            {
                return;
            }

            config.Visible = value;
            _save();
            _changed();
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Visible)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>
/// 随机抽选的设置页。
/// </summary>
/// <remarks>
/// 日常那些开关都在悬浮窗的右键菜单里，这一页承载：名单权重、悬浮窗显示、
/// URL / 本地接口、自动化示例，以及「拍照抽人」的实测数字。
/// <para/>
/// <b>数值类设置一律走本页的包装属性，不直接绑到 <see cref="PickerSettings"/> 上。</b>
/// 那个类是普通 POCO，不发变更通知；直接绑的话拖完滑块旁边的数字不会跟着变。
/// </remarks>
#if STANDALONE
// 独立版：同一份页面，放进程序自己的设置窗口里（见 Standalone/SettingsWindow.cs）。
public partial class PickerSettingsPage : UserControl, INotifyPropertyChanged
#else
[SettingsPageInfo("gordon.randompicker", "随机抽选", "\uD83C\uDFB2", "\uD83C\uDFB2")]
public partial class PickerSettingsPage : SettingsPageBase, INotifyPropertyChanged
#endif
{
    private readonly PickerHostService? _service;

    private List<CameraDevice> _cameras = [];
    private ShotResult? _lastShot;
    private bool _shooting;
    private string _sampleSummary = "可以直接在「应用设置 → 自动化」里选用本插件的触发器、行动和规则。";

    public PickerSettings Settings => _service?.Settings ?? new PickerSettings();

#if STANDALONE
    public PickerSettingsPage(PickerHostService service)
    {
        _service = service;
#else
    public PickerSettingsPage()
    {
        _service = IAppHost.Host?.Services
            .GetServices<IHostedService>()
            .OfType<PickerHostService>()
            .FirstOrDefault();
#endif

        DataContext = this;
        InitializeComponent();

        BuildWeightRows();
        BuildContextMenuRows();
        SyncRosterName();
        SyncHttpFields();
        RefreshSpeechVoices();
        RefreshHistory();
        // 记录变化就在设置页里实时刷新；页面卸载时退订，避免设置页被事件拽着不放。
        if (_service?.History is { } history)
        {
            history.Changed += OnHistoryChanged;
            Unloaded += (_, _) => history.Changed -= OnHistoryChanged;
        }
        // 页面被关掉时如果还在拾取，务必摘掉全局钩子。
        Unloaded += (_, _) => StopRegionPick();

        // 手势 / 快捷键 / URL / 自动化改了悬浮窗显隐时，设置页开关也要跟着变。
        var eventService = IAppHost.Host?.Services.GetService<PickerEventService>();
        if (eventService is not null)
        {
            eventService.FloatingWindowVisibilityChanged += OnFloatingWindowVisibilityChanged;
            Unloaded += (_, _) =>
                eventService.FloatingWindowVisibilityChanged -= OnFloatingWindowVisibilityChanged;
        }


        _ = LoadCamerasAsync();
    }

    #region 混合抽人 / 一次拍照多人

    /// <summary>混合模式下这一抽走拍照的概率（0 ~ 100）。</summary>
    public double MixedPhotoChance
    {
        get => Settings.MixedPhotoChance;
        set
        {
            Settings.MixedPhotoChance = (int)Math.Round(Math.Clamp(value, 0, 100));
            Save(nameof(MixedPhotoChanceText), nameof(MixSummary));
        }
    }

    public string MixedPhotoChanceText => $"{Math.Clamp(Settings.MixedPhotoChance, 0, 100)}%";

    /// <summary>混合模式抽到名单那一侧时，是否按「本轮内不重复」抽。</summary>
    public bool MixedRosterNoRepeat
    {
        get => Settings.MixedRosterNoRepeat;
        set
        {
            Settings.MixedRosterNoRepeat = value;
            Save(nameof(MixSummary));
        }
    }

    /// <summary>拍照时一次抽几个人像（1 ~ 12）。</summary>
    public double PhotoPickCount
    {
        get => Settings.PhotoPickCount;
        set
        {
            Settings.PhotoPickCount = (int)Math.Round(Math.Clamp(value, 1, 12));
            Save(nameof(PhotoPickCountText), nameof(MixSummary));
        }
    }

    public string PhotoPickCountText => $"{Math.Clamp(Settings.PhotoPickCount, 1, 12)} 人";

    /// <summary>两个新功能当前的实际行为，一眼能核对。</summary>
    public string MixSummary
    {
        get
        {
            var chance = Math.Clamp(Settings.MixedPhotoChance, 0, 100);
            return $"混合模式：每抽 {chance}% 概率拍照抽人，其余 {100 - chance}% 概率按名单抽人" +
                   $"（名单侧{(Settings.MixedRosterNoRepeat ? "本轮内不重复" : "纯随机，只回避上一次")}）。" +
                   $"拍照一次抽 {Math.Clamp(Settings.PhotoPickCount, 1, 12)} 人，" +
                   "超过当场检出的人脸数时按人脸数封顶；URL 的 ?count= 优先。";
        }
    }

    #endregion

    #region 常规与名单

    /// <summary>悬浮窗是否显示。关掉之后可以从这里随时叫回来，不用重启 ClassIsland。</summary>
    public bool FloatingWindowVisible
    {
        get => !Settings.HideFloatingWindow;
        set
        {
            Settings.HideFloatingWindow = !value;
            _service?.SetFloatingWindowVisible(value);
            Raise(nameof(FloatingWindowVisible), nameof(FloatingWindowSummary), nameof(HeroFloatingState));
        }
    }

    public string FloatingWindowSummary => FloatingWindowVisible
        ? "悬浮窗正在显示。也可以在悬浮窗右键菜单里选「隐藏悬浮窗」。"
        : "悬浮窗已隐藏。打开上面的开关即可叫回来，无需重启 ClassIsland。";

    /// <summary>顶部概览条：悬浮窗状态。</summary>
    public string HeroFloatingState => FloatingWindowVisible ? "已开启" : "已隐藏";

    /// <summary>顶部概览条：名单档案数量。</summary>
    public string HeroRosterState => _service is null ? "—" : $"{_service.Profiles.Count} 份";

    /// <summary>顶部概览条：当前抽选动画。</summary>
    public string HeroAnimationState => Settings.AnimationStyle switch
    {
        RevealAnimationStyle.None => "无动画",
        RevealAnimationStyle.Scroll => "滚动",
        RevealAnimationStyle.Csgo => "CSGO",
        RevealAnimationStyle.Slot => "老虎机",
        RevealAnimationStyle.Wheel => "转盘",
        _ => "—"
    };
    /// <summary>外部入口改了显隐（手势 / 快捷键 / URL / 自动化）后，刷新开关与摘要。</summary>
    private void OnFloatingWindowVisibilityChanged(object? sender, FloatingWindowVisibilityEventArgs e) =>
        Dispatcher.UIThread.Post(() =>
            Raise(nameof(FloatingWindowVisible), nameof(FloatingWindowSummary), nameof(HeroFloatingState)));


    /// <summary>悬浮窗缩放系数（0.5 ~ 2.0），乘在尺寸档位的直径上。</summary>
    public double FloatingScale
    {
        get => Settings.FloatingWindowScale;
        set
        {
            Settings.FloatingWindowScale = Math.Clamp(Math.Round(value, 2), 0.5, 2.0);
            Save(nameof(FloatingScaleText));
            _service?.ApplyFloatingScale();
        }
    }

    public string FloatingScaleText => $"{Settings.FloatingWindowScale:F2}×";

    #region 悬浮窗外观与位置

    /// <summary>日常显示时的不透明度（0.2 ~ 1.0）。</summary>
    public double FloatingOpacity
    {
        get => Settings.FloatingWindowOpacity;
        set
        {
            Settings.FloatingWindowOpacity = Math.Clamp(Math.Round(value, 2), 0.2, 1.0);
            Save(nameof(FloatingOpacityText));
            _service?.ApplyWindowAppearance();
        }
    }

    public string FloatingOpacityText => $"{Settings.FloatingWindowOpacity * 100:0}%";

    /// <summary>圆钮上是否显示人数；关掉只显示抽法。</summary>
    public bool ShowPickerCount
    {
        get => Settings.ShowPickerCount;
        set
        {
            Settings.ShowPickerCount = value;
            Save();
            _service?.ApplyWindowAppearance();
        }
    }

    /// <summary>是否启用闲置自动变淡。</summary>
    public bool IdleDimEnabled
    {
        get => Settings.IdleDimEnabled;
        set
        {
            Settings.IdleDimEnabled = value;
            Save(nameof(IdleDimSummary));
            _service?.ApplyWindowAppearance();
        }
    }

    /// <summary>闲置时的不透明度（0.1 ~ 1.0）。</summary>
    public double IdleOpacity
    {
        get => Settings.IdleOpacity;
        set
        {
            Settings.IdleOpacity = Math.Clamp(Math.Round(value, 2), 0.1, 1.0);
            Save(nameof(IdleOpacityText), nameof(IdleDimSummary));
            _service?.ApplyWindowAppearance();
        }
    }

    public string IdleOpacityText => $"{Settings.IdleOpacity * 100:0}%";

    /// <summary>
    /// 闲置判定秒数，直接输入 0 ~ 3600。用字符串绑，输入到一半的非法内容不会打断编辑。
    /// 0 秒 = 关闭闲置判定。
    /// </summary>
    public string IdleDelayText
    {
        get => Settings.IdleDelaySeconds.ToString(CultureInfo.InvariantCulture);
        set
        {
            if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds))
            {
                // 清空重输、或带空格/字母的半截输入：先不回写，别把光标顶回去。
                return;
            }

            var clamped = Math.Clamp(seconds, 0, 3600);
            Settings.IdleDelaySeconds = clamped;
            Save(nameof(IdleDimSummary));
            if (clamped != seconds)
            {
                // 超出范围时把规范后的值回显到输入框。
                Raise(nameof(IdleDelayText));
            }

            _service?.ApplyWindowAppearance();
        }
    }

    /// <summary>失焦时兜一次，避免不同 Avalonia 版本下 TextBox 绑定回写时机不一致。</summary>
    private void OnIdleDelayLostFocus(object? sender, RoutedEventArgs e) =>
        IdleDelayText = IdleDelayBox?.Text ?? string.Empty;

    public string IdleDimSummary => Settings.IdleDelaySeconds <= 0
        ? "闲置判定已关闭（判定时间为 0 秒）：不会变淡，也不会触发闲置还原。填 1 ~ 3600 秒重新启用。"
        : $"闲置 {Settings.IdleDelaySeconds} 秒后自动降到 " +
          $"{Settings.IdleOpacity * 100:0}% 透明度；鼠标移入、点击或抽人立即恢复。填 0 秒即关闭。";

    public string DefaultPositionSummary => Settings.HasDefaultPosition
        ? $"默认位置：X {Settings.DefaultWindowX}，Y {Settings.DefaultWindowY}。" +
          $"当前偏离约 {(_service?.PositionOffsetFromDefault ?? 0):0} 像素。"
        : "还没设置默认位置。把悬浮窗拖到想要的位置，点「设为当前位置」即可（右键菜单里也有）。";

    public bool AutoRestoreOnBreak
    {
        get => Settings.AutoRestoreOnBreak;
        set
        {
            Settings.AutoRestoreOnBreak = value;
            Save();
        }
    }

    public bool AutoRestoreOnIdle
    {
        get => Settings.AutoRestoreOnIdle;
        set
        {
            Settings.AutoRestoreOnIdle = value;
            Save();
            _service?.ApplyWindowAppearance();
        }
    }

    /// <summary>每天定时还原的时刻文本。</summary>
    public string AutoRestoreTimes
    {
        get => Settings.AutoRestoreTimes;
        set
        {
            Settings.AutoRestoreTimes = value ?? string.Empty;
            Save(nameof(AutoRestoreTimesSummary));
            _service?.RefreshAutoRestoreSchedule();
        }
    }

    public string AutoRestoreTimesSummary
    {
        get
        {
            var times = PickerHostService.ParseRestoreTimes(Settings.AutoRestoreTimes);
            return times.Count == 0
                ? "留空 = 关闭。填 24 小时制时刻，多个用逗号分隔，例如 12:00,17:30，到点自动挪回默认位置。"
                : $"已设置 {times.Count} 个时刻：{string.Join("、", times.OrderBy(x => x))}（每天到点各还原一次）";
        }
    }

    private void OnSetDefaultPosition(object? sender, RoutedEventArgs e)
    {
        _service?.SetDefaultWindowPosition();
        Dispatcher.UIThread.Post(() => Raise(nameof(DefaultPositionSummary)),
            DispatcherPriority.Background);
    }

    private void OnRestorePositionNow(object? sender, RoutedEventArgs e)
    {
        _service?.RestoreWindowPosition("manual");
        Dispatcher.UIThread.Post(() => Raise(nameof(DefaultPositionSummary)),
            DispatcherPriority.Background);
    }

    private void OnClearDefaultPosition(object? sender, RoutedEventArgs e)
    {
        _service?.ClearDefaultWindowPosition();
        Raise(nameof(DefaultPositionSummary));
    }

    #endregion

    /// <summary>课间禁用所有点名功能。</summary>
    public bool DisableDuringBreak
    {
        get => Settings.DisableDuringBreak;
        set
        {
            Settings.DisableDuringBreak = value;
            Save();
        }
    }

    /// <summary>打断上一次点名并触发新的点名；关闭时上一次播完前新的请求会被忽略。</summary>
    public bool InterruptPreviousPick
    {
        get => Settings.InterruptPreviousPick;
        set
        {
            Settings.InterruptPreviousPick = value;
            Save();
        }
    }

    #region 快捷键

    /// <summary>Win32 MOD_* 位掩码对应的可选组合。与 <see cref="ModifierMasks"/> 一一对应。</summary>
    public List<string> HotkeyModifierChoices { get; } =
    [
        "Ctrl + Alt", "Ctrl + Shift", "Shift + Alt", "Win + Alt", "Ctrl + Shift + Alt"
    ];

    private static readonly int[] ModifierMasks = [3, 6, 5, 9, 7];

    /// <summary>可选的触发热键的按键。与 <see cref="KeyCodes"/> 一一对应。</summary>
    public List<string> HotkeyKeyChoices { get; } = ["R", "P", "H", "M", "K", "空格"];

    private static readonly int[] KeyCodes = [0x52, 0x50, 0x48, 0x4D, 0x4B, 0x20];

    public bool HotkeyEnabled
    {
        get => Settings.HotkeyEnabled;
        set
        {
            Settings.HotkeyEnabled = value;
            Save(nameof(HotkeySummary));
            _service?.ApplyHotkey();
        }
    }

    public int HotkeyModifiersIndex
    {
        get
        {
            var index = Array.IndexOf(ModifierMasks, Settings.HotkeyModifiers);
            return index < 0 ? 0 : index;
        }
        set
        {
            Settings.HotkeyModifiers = ModifierMasks[Math.Clamp(value, 0, ModifierMasks.Length - 1)];
            Save(nameof(HotkeySummary));
            _service?.ApplyHotkey();
        }
    }

    public int HotkeyKeyIndex
    {
        get
        {
            var index = Array.IndexOf(KeyCodes, Settings.HotkeyVirtualKey);
            return index < 0 ? 0 : index;
        }
        set
        {
            Settings.HotkeyVirtualKey = KeyCodes[Math.Clamp(value, 0, KeyCodes.Length - 1)];
            Save(nameof(HotkeySummary));
            _service?.ApplyHotkey();
        }
    }

    public string HotkeySummary
    {
        get
        {
            if (!Settings.HotkeyEnabled)
            {
                return "已关闭。打开开关后，按下快捷键即可在任意界面显示 / 隐藏悬浮窗。";
            }

            var combo = $"{HotkeyModifierChoices[HotkeyModifiersIndex]} + {HotkeyKeyChoices[HotkeyKeyIndex]}";
            return $"当前 {combo}。悬浮窗被隐藏时也能一键叫回来，无需打开设置。热键被其它程序占用时自动失效。";
        }
    }

    #endregion

    /// <summary>当前选中档案的名字，改完点「改名」生效。</summary>
    public string RosterNameText { get; set; } = "名单 1";

    /// <summary>添加新档案时填的名字，留空则自动叫「名单 N」。</summary>
    public string NewRosterNameText { get; set; } = string.Empty;

    private bool _deleteRosterFile;

    /// <summary>本次删除是否连名单文件一起删。默认不勾，且刻意不存档，避免下次误删。</summary>
    public bool DeleteRosterFile
    {
        get => _deleteRosterFile;
        set
        {
            if (_deleteRosterFile == value)
            {
                return;
            }

            _deleteRosterFile = value;
            Raise(nameof(DeleteRosterFile), nameof(RemoveRosterButtonText));
        }
    }

    private string _rosterDeleteMessage = string.Empty;
    public string RosterDeleteMessage => _rosterDeleteMessage;
    public bool HasRosterDeleteMessage => !string.IsNullOrEmpty(_rosterDeleteMessage);

    private bool _removeRosterArmed;
    public string RemoveRosterButtonText => _removeRosterArmed
        ? (DeleteRosterFile ? "再点一次：连文件一起删" : "再点一次确认删除")
        : "删除档案";

    private void SyncRosterName()
    {
        var profiles = _service?.Profiles;
        RosterNameText = profiles is { Count: > 0 }
            ? profiles[Math.Clamp(Settings.ActiveRosterIndex, 1, profiles.Count) - 1].Name
            : string.Empty;
        Raise(nameof(RosterNameText));
    }

    public string RosterSummary => _service is null
        ? "插件未就绪。"
        : $"共 {_service.Profiles.Count} 份档案，当前第 {Settings.ActiveRosterIndex} 份：{_service.RosterPath}\n" +
          "一行一个名字，保存后立即生效。行尾写 *N 可加权。";

    /// <summary>实际存在的名单档案，顺带显示各份的人数。</summary>
    public List<string> RosterChoices
    {
        get
        {
            var list = new List<string>();
            var count = _service?.Profiles.Count ?? 1;
            for (var i = 1; i <= count; i++)
            {
                list.Add(_service is null ? $"名单 {i}" : _service.RosterLabel(i));
            }

            return list;
        }
    }

    /// <summary>下拉框用的是 0 基下标，设置里存的是 1 基编号。</summary>
    public int RosterIndex
    {
        get => Math.Clamp(Settings.ActiveRosterIndex, 1, _service?.Profiles.Count ?? 1) - 1;
        set
        {
            var count = _service?.Profiles.Count ?? 1;
            var index = Math.Clamp(value + 1, 1, count);
            _removeRosterArmed = false;
            DeleteRosterFile = false;
            _rosterDeleteMessage = string.Empty;
            Raise(nameof(RemoveRosterButtonText), nameof(RosterDeleteMessage), nameof(HasRosterDeleteMessage),
                nameof(DeleteRosterFile));
            if (Settings.ActiveRosterIndex == index)
            {
                SyncRosterName();
                return;
            }

            Settings.ActiveRosterIndex = index;
            _service?.SwitchRoster(index);
            SyncRosterName();
            Raise(nameof(RosterIndex), nameof(RosterSummary), nameof(RosterChoices),
                nameof(GroupSummary), nameof(WeightSummary));
            BuildWeightRows();
        }
    }

    private void OnRenameRoster(object? sender, RoutedEventArgs e)
    {
        if (_service is null || !_service.RenameRoster(Settings.ActiveRosterIndex, RosterNameText))
        {
            return;
        }

        SyncRosterName();
        Raise(nameof(RosterChoices), nameof(RosterSummary));
    }

    private void OnAddRoster(object? sender, RoutedEventArgs e)
    {
        if (_service is null || _service.AddRoster(NewRosterNameText) < 0)
        {
            return;
        }

        NewRosterNameText = string.Empty;
        _removeRosterArmed = false;
        DeleteRosterFile = false;
        _rosterDeleteMessage = string.Empty;
        SyncRosterName();
        Raise(nameof(RosterIndex), nameof(RosterSummary), nameof(RosterChoices),
            nameof(NewRosterNameText), nameof(RemoveRosterButtonText), nameof(RosterDeleteMessage), nameof(HasRosterDeleteMessage),
            nameof(DeleteRosterFile), nameof(GroupSummary), nameof(WeightSummary));
        BuildWeightRows();
    }

    private void OnRemoveRoster(object? sender, RoutedEventArgs e)
    {
        if (_service is null)
        {
            return;
        }

        // 默认只移出列表、不碰名单文件；勾选后连文件一起删。都要点两次，防误触。
        if (!_removeRosterArmed)
        {
            _removeRosterArmed = true;
            _rosterDeleteMessage = string.Empty;
            Raise(nameof(RemoveRosterButtonText), nameof(RosterDeleteMessage), nameof(HasRosterDeleteMessage));
            return;
        }

        _removeRosterArmed = false;
        var fileName = _service.Profiles.Count > 0
            ? _service.Profiles[Math.Clamp(Settings.ActiveRosterIndex, 1, _service.Profiles.Count) - 1].FileName
            : string.Empty;
        if (!_service.RemoveRoster(Settings.ActiveRosterIndex, DeleteRosterFile))
        {
            Raise(nameof(RemoveRosterButtonText));
            return;
        }

        _rosterDeleteMessage = _service.LastRosterFileDeleteError
            ?? (DeleteRosterFile && !string.IsNullOrEmpty(fileName)
                ? $"已删除档案和名单文件：{fileName}"
                : "已移除档案，名单文件保留在配置目录。");
        DeleteRosterFile = false;
        SyncRosterName();
        Raise(nameof(RosterIndex), nameof(RosterSummary), nameof(RosterChoices),
            nameof(RemoveRosterButtonText), nameof(RosterDeleteMessage), nameof(HasRosterDeleteMessage),
            nameof(DeleteRosterFile), nameof(GroupSummary), nameof(WeightSummary));
        BuildWeightRows();
    }

    /// <summary>小组抽选的每组人数。</summary>
    public int GroupSize
    {
        get => Settings.GroupSize;
        set
        {
            Settings.GroupSize = Math.Clamp(value, GroupService.MinGroupSize, GroupService.MaxGroupSize);
            Save();
            Raise(nameof(GroupSize), nameof(GroupSummary));
        }
    }

    public string GroupSummary
    {
        get
        {
            var count = _service?.Roster?.Names.Count ?? 0;
            var size = Math.Clamp(Settings.GroupSize, GroupService.MinGroupSize,
                GroupService.MaxGroupSize);
            var groups = GroupService.GroupCount(count, size);
            if (groups == 0)
            {
                return "当前名单是空的，先在名单里写几个名字。";
            }

            var last = count - (groups - 1) * size;
            return $"当前名单 {count} 人，每 {size} 人一组，共 {groups} 组，最后一组 {last} 人。";
        }
    }

    /// <summary>名单权重总开关。</summary>
    public bool EnableNameWeights
    {
        get => Settings.EnableNameWeights;
        set
        {
            Settings.EnableNameWeights = value;
            Save(nameof(WeightSummary));
            BuildWeightRows();
        }
    }

    #region 右键菜单自定义

    /// <summary>右键菜单可配置项的列表，顺序即菜单顺序。</summary>
    public List<ContextMenuRow> ContextMenuRows { get; private set; } = [];

    /// <summary>菜单里现在显示几项，给设置页标题做说明。</summary>
    public string ContextMenuSummary =>
        $"已显示 {Settings.ContextMenuItems.Count(x => x.Visible)} / {ContextMenuCatalog.Items.Count} 项，顺序就是右键菜单里的顺序";

    /// <summary>按当前配置重建菜单行；顺手把新版本新增的项补进配置里。</summary>
    private void BuildContextMenuRows()
    {
        Settings.ContextMenuItems = ContextMenuCatalog.Normalize(Settings.ContextMenuItems);
        ContextMenuRows = Settings.ContextMenuItems
            .Select(x => new ContextMenuRow(Settings, () => Save(),
                () => Raise(nameof(ContextMenuSummary)), x.Key))
            .ToList();
        Raise(nameof(ContextMenuRows), nameof(ContextMenuSummary));
    }

    private void OnContextMenuAll(object? sender, RoutedEventArgs e)
    {
        foreach (var config in Settings.ContextMenuItems)
        {
            config.Visible = true;
        }

        Save();
        BuildContextMenuRows();
    }

    private void OnContextMenuReset(object? sender, RoutedEventArgs e)
    {
        Settings.ContextMenuItems = ContextMenuCatalog.DefaultConfigs();
        Save();
        BuildContextMenuRows();
    }

    private void OnContextMenuMoveUp(object? sender, RoutedEventArgs e) => MoveContextMenuRow(sender, -1);

    private void OnContextMenuMoveDown(object? sender, RoutedEventArgs e) => MoveContextMenuRow(sender, 1);

    /// <summary>把这一行和相邻行交换位置，边界处不动。</summary>
    private void MoveContextMenuRow(object? sender, int delta)
    {
        if ((sender as Control)?.Tag is not ContextMenuRow row)
        {
            return;
        }

        var list = Settings.ContextMenuItems;
        var from = list.FindIndex(x => x.Key == row.Key);
        var to = from + delta;
        if (from < 0 || to < 0 || to >= list.Count)
        {
            return;
        }

        (list[from], list[to]) = (list[to], list[from]);
        Save();
        BuildContextMenuRows();
    }

    #endregion

    public List<WeightRow> WeightRows { get; private set; } = [];

    public string WeightSummary
    {
        get
        {
            var total = _service?.Roster?.Names.Count ?? 0;
            var overridden = Settings.NameWeights.Count;
            var inline = _service?.Roster?.Entries.Count(x => Math.Abs(x.Weight - 1.0) > 0.001) ?? 0;
            return $"共 {total} 人；{overridden} 人在这里单独设过权重，{inline} 人在名单文件里写了 *N。" +
                   (Settings.EnableNameWeights ? "" : "\n权重总开关已关闭，目前所有人等概率。");
        }
    }

    /// <summary>按当前名单重建权重行。</summary>
    private void BuildWeightRows()
    {
        var entries = _service?.Roster?.Entries ?? Array.Empty<RosterEntry>();
        WeightRows = entries
            .Select((x, i) => new WeightRow(Settings, () => Save(nameof(WeightSummary)),
                i + 1, x.Name, x.Weight))
            .ToList();
        Raise(nameof(WeightRows), nameof(WeightSummary));
    }

    private void OnRefreshWeights(object? sender, RoutedEventArgs e)
    {
        _service?.ReloadRoster();
        BuildWeightRows();
        Raise(nameof(RosterChoices), nameof(GroupSummary));
    }

    private void OnResetWeights(object? sender, RoutedEventArgs e)
    {
        Settings.ClearWeights();
        Save();
        BuildWeightRows();
    }

    /// <summary>单行权重旁的恢复按钮：删掉这一个人的覆盖值。</summary>
    private void OnResetRowWeight(object? sender, RoutedEventArgs e)
    {
        if ((sender as Avalonia.Controls.Button)?.Tag is WeightRow row)
        {
            row.Reset();
        }
    }

    private void OnOpenRoster(object? sender, RoutedEventArgs e)
    {
        if (_service is null)
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(_service.RosterPath) { UseShellExecute = true });
        }
        catch (Exception)
        {
            // 没有关联程序就算了，路径就写在上面。
        }
    }

    #endregion

    #region URL 与本地接口

    /// <summary>总开关：一键切断 URL 与本地 HTTP 两种外部控制。</summary>
    public bool EnableExternalControl
    {
        get => Settings.EnableExternalControl;
        set
        {
            Settings.EnableExternalControl = value;
            Save(nameof(ExternalControlSummary), nameof(UriSummary), nameof(HttpStatus));
            // 关掉时立刻停监听；重新打开时按分开关的原设置恢复。
            _service?.RestartHttpApi();
            Raise(nameof(ExternalControlSummary), nameof(UriSummary), nameof(HttpStatus));
        }
    }

    public string ExternalControlSummary => Settings.EnableExternalControl
        ? "已启用。classisland:// 链接与本地 HTTP 接口均可用，两者仍各有独立开关。"
        : "已关闭。所有 URL 与网络控制均已切断；下面的分开关保持原设置，重新打开总开关即恢复。";

    public bool EnableUriPick
    {
        get => Settings.EnableUriPick;
        set
        {
            Settings.EnableUriPick = value;
            Save(nameof(UriSummary));
        }
    }

    public string UriSummary => !Settings.EnableExternalControl
        ? "总开关已关闭：所有 classisland:// 链接（含显示 / 隐藏）都不生效。"
        : Settings.EnableUriPick
            ? "已启用。用浏览器、快捷方式或命令行打开下面的 classisland:// 链接即可抽人。"
            : "已关闭。classisland:// 链接不会触发抽选（本地 HTTP 接口是独立开关）。";

    public string UriExamples =>
        "classisland://plugins/randompicker/pick                 按当前模式抽一人\n" +
        "classisland://plugins/randompicker/roster?count=3      名单一次抽 3 人\n" +
        "classisland://plugins/randompicker/group               抽一个小组\n" +
        "classisland://plugins/randompicker/photo               拍照抽一人\n" +
        "classisland://plugins/randompicker/photo?count=2       拍照一次抽 2 人\n" +
        "classisland://plugins/randompicker/photomulti          拍照一次抽多人（人数见设置）\n" +
        "classisland://plugins/randompicker/photomulti?count=4  拍照一次抽 4 人\n" +
        "classisland://plugins/randompicker/mixed               混合抽人（拍照 / 名单随机二选一）\n" +
        "classisland://plugins/randompicker/mixed?count=3       混合抽 3 人（路线仍随机）\n" +
        "classisland://plugins/randompicker/multi               一次抽多人（人数见设置）\n" +
        "classisland://plugins/randompicker/show                显示悬浮窗\n" +
        "classisland://plugins/randompicker/hide                隐藏悬浮窗\n" +
        "classisland://plugins/randompicker/toggle              切换悬浮窗显隐\n" +
        "classisland://plugins/randompicker/speak?text=张三，请上台  朗读指定文字\n" +
        "classisland://plugins/randompicker/speaklast           重念最近抽中的名字\n" +
        "classisland://plugins/randompicker/speechon            开启抽中后朗读\n" +
        "classisland://plugins/randompicker/speechoff           关闭抽中后朗读\n" +
        "classisland://plugins/randompicker/speechstop          打断当前朗读\n" +
        "classisland://plugins/randompicker/pick?speech=1       这一抽强制朗读（不改全局开关）\n" +
        "classisland://plugins/randompicker/pick?kind=roster&roster=text&count=2\n" +
        "                                                      用「名单-文字.txt」抽 2 人\n" +
        "查询参数：kind=auto|roster|photo|group|mixed、mode=random|norepeat|photo|group|mixed、\n" +
        "          count=人数、roster=default|main|text、reveal/notify=0|1、\n" +
        "          speech=0|1（只影响这一抽）、voice=语音名、rate=-10~10、volume=0~100\n" +
        "          /speak 的 voice / rate / volume 不写时跟随设置；文本记得做 URL 编码";

    public bool EnableHttpApi
    {
        get => Settings.EnableHttpApi;
        set
        {
            Settings.EnableHttpApi = value;
            Save(nameof(HttpStatus));
            _service?.RestartHttpApi();
            Raise(nameof(HttpStatus));
        }
    }

    /// <summary>端口用字符串绑，避免逐字符输入时反复重启监听。</summary>
    public string HttpApiPortText { get; set; } = "17890";

    public string HttpApiTokenText { get; set; } = string.Empty;

    public string HttpStatus
    {
        get
        {
            var api = _service?.HttpApi;
            if (!Settings.EnableExternalControl)
            {
                return "总开关已关闭：本地 HTTP 接口已停止监听。";
            }

            if (!Settings.EnableHttpApi)
            {
                return "未开启。只监听 127.0.0.1，不会暴露到局域网。";
            }

            if (api is null)
            {
                return "插件未就绪。";
            }

            return api.IsRunning
                ? $"正在监听 http://127.0.0.1:{Settings.HttpApiPort}/randompicker/…"
                : (api.LastError ?? "未启动。");
        }
    }

    public string HttpExamples =>
        "http://127.0.0.1:17890/randompicker/roster?count=3\n" +
        "http://127.0.0.1:17890/randompicker/photo?count=2\n" +
        "http://127.0.0.1:17890/randompicker/photomulti?count=4\n" +
        "http://127.0.0.1:17890/randompicker/mixed\n" +
        "http://127.0.0.1:17890/randompicker/group\n" +
        "http://127.0.0.1:17890/randompicker/status\n" +
        "http://127.0.0.1:17890/randompicker/history?limit=20   最近 20 条抽选记录\n" +
        "设了令牌就加 &token=你的令牌（或 X-Picker-Token 请求头）。";

    private void SyncHttpFields()
    {
        HttpApiPortText = Settings.HttpApiPort.ToString(CultureInfo.InvariantCulture);
        HttpApiTokenText = Settings.HttpApiToken;
        Raise(nameof(HttpApiPortText), nameof(HttpApiTokenText), nameof(HttpStatus));
    }

    private void OnRestartHttp(object? sender, RoutedEventArgs e)
    {
        if (!int.TryParse(HttpApiPortText, out var port) || port is < 1024 or > 65535)
        {
            port = 17890;
            HttpApiPortText = port.ToString(CultureInfo.InvariantCulture);
        }

        Settings.HttpApiPort = port;
        Settings.HttpApiToken = HttpApiTokenText?.Trim() ?? string.Empty;
        Save();
        _service?.RestartHttpApi();
        SyncHttpFields();
    }

    #endregion

    #region 抽选记录

    private bool _clearArmed;
    private string _historyActionSummary = string.Empty;

    private PickHistoryService? History => _service?.History;

    /// <summary>界面只列最近 100 条；文件里保留多少条由「最多保留条数」决定。</summary>
    public List<PickRecord> HistoryRecords { get; private set; } = [];

    public string HistorySummary => History is null
        ? "插件未就绪。"
        : $"共 {History.Count} 条记录，文件：{History.FilePath}\n" +
          "每条记录有抽选时间、抽中的名字、当时的课程 / 课间状态、抽选方式和来源；" +
          "拍照抽人且开启「保存照片」时，还会列出 B 版特写图片的完整位置。";

    /// <summary>是否记录每次抽选。关掉后已有的记录仍在，可随时导出或清空。</summary>
    public bool EnablePickHistory
    {
        get => Settings.EnablePickHistory;
        set
        {
            Settings.EnablePickHistory = value;
            Save(nameof(HistorySummary));
        }
    }

    /// <summary>最多保留条数（10 ~ 10000）。用字符串绑，输入到一半不打断编辑。</summary>
    public string MaxPickHistoryText
    {
        get => Settings.MaxPickHistory.ToString(CultureInfo.InvariantCulture);
        set
        {
            if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var max))
            {
                return;
            }

            var clamped = Math.Clamp(max, 10, 10000);
            Settings.MaxPickHistory = clamped;
            Save(nameof(HistorySummary));
            if (clamped != max)
            {
                Raise(nameof(MaxPickHistoryText));
            }
        }
    }

    private void OnMaxHistoryLostFocus(object? sender, RoutedEventArgs e) =>
        MaxPickHistoryText = MaxHistoryBox?.Text ?? string.Empty;
    #region 自动清理旧记录

    private string _cleanupResult = string.Empty;

    /// <summary>自动清理总开关。改完立刻按新规则扫一遍已有记录。</summary>
    public bool AutoCleanupHistory
    {
        get => Settings.AutoCleanupHistory;
        set
        {
            Settings.AutoCleanupHistory = value;
            Save(nameof(CleanupSummary));
            ApplyCleanupNow(quiet: true);
        }
    }

    /// <summary>清理方式：0=按时间，1=按占用空间，2=两者都要。</summary>
    public int CleanupModeIndex
    {
        get => Math.Clamp(Settings.HistoryCleanupMode, 0, 2);
        set
        {
            Settings.HistoryCleanupMode = Math.Clamp(value, 0, 2);
            Save(nameof(CleanupSummary));
            ApplyCleanupNow(quiet: true);
        }
    }

    /// <summary>保留最近多少天（1 ~ 3650）。用字符串绑，输入到一半不打断编辑。</summary>
    public string HistoryKeepDaysText
    {
        get => Settings.HistoryKeepDays.ToString(CultureInfo.InvariantCulture);
        set
        {
            if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var days))
            {
                return;
            }

            var clamped = Math.Clamp(days, 1, 3650);
            Settings.HistoryKeepDays = clamped;
            Save(nameof(CleanupSummary));
            if (clamped != days)
            {
                Raise(nameof(HistoryKeepDaysText));
            }
            // 不在这里清理：TextBox 每敲一个字符都会触发 setter，
            // 输入 3650 时中间值 3 会把历史一下删掉大半。等失焦再清。
        }
    }

    private void OnKeepDaysLostFocus(object? sender, RoutedEventArgs e)
    {
        HistoryKeepDaysText = KeepDaysBox?.Text ?? string.Empty;
        ApplyCleanupNow(quiet: true);
    }

    /// <summary>记录最多占用多少 MB（0.1 ~ 100）。</summary>
    public string HistoryKeepSizeMbText
    {
        get => Settings.HistoryKeepSizeMb.ToString(CultureInfo.InvariantCulture);
        set
        {
            if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var size))
            {
                return;
            }

            var clamped = Math.Clamp(size, 0.1, 100);
            Settings.HistoryKeepSizeMb = clamped;
            Save(nameof(CleanupSummary));
            if (Math.Abs(clamped - size) > 0.0001)
            {
                Raise(nameof(HistoryKeepSizeMbText));
            }
            // 同天数：失焦后再清，避免逐字符输入时误删。
        }
    }

    private void OnKeepSizeLostFocus(object? sender, RoutedEventArgs e)
    {
        HistoryKeepSizeMbText = KeepSizeBox?.Text ?? string.Empty;
        ApplyCleanupNow(quiet: true);
    }

    public string CleanupSummary
    {
        get
        {
            if (!Settings.AutoCleanupHistory)
            {
                return "关闭：旧记录只受「最多保留条数」限制。" +
                       (string.IsNullOrEmpty(_cleanupResult) ? string.Empty : "\n" + _cleanupResult);
            }

            var rule = Settings.HistoryCleanupMode switch
            {
                0 => $"按时间：保留最近 {Settings.HistoryKeepDays} 天",
                1 => $"按占用空间：记录最多 {Settings.HistoryKeepSizeMb:F1} MB",
                _ => $"按时间 + 按占用空间：最近 {Settings.HistoryKeepDays} 天、最多 {Settings.HistoryKeepSizeMb:F1} MB"
            };
            return $"已开启：{rule}。抽选后、启动时自动执行。" +
                   (string.IsNullOrEmpty(_cleanupResult) ? string.Empty : "\n" + _cleanupResult);
        }
    }

    private void ApplyCleanupNow(bool quiet)
    {
        var removed = History?.ApplyAutoCleanup(Settings) ?? 0;
        _cleanupResult = removed > 0
            ? (quiet ? $"刚才自动清理了 {removed} 条。" : $"已清理 {removed} 条旧记录。")
            : (quiet ? string.Empty : "没有需要清理的记录。");
        Raise(nameof(CleanupSummary));
        RefreshHistory();
    }

    private void OnCleanupHistoryNow(object? sender, RoutedEventArgs e)
    {
        if (!Settings.AutoCleanupHistory)
        {
            _cleanupResult = "请先打开「自动清理旧记录」开关。";
            Raise(nameof(CleanupSummary));
            return;
        }

        ApplyCleanupNow(quiet: false);
    }

    #endregion


    public string HistoryActionSummary
    {
        get => _historyActionSummary;
        private set
        {
            _historyActionSummary = value;
            Raise(nameof(HistoryActionSummary));
        }
    }

    private void RefreshHistory()
    {
        HistoryRecords = History?.Records.Take(100).ToList() ?? [];
        Raise(nameof(HistoryRecords), nameof(HistorySummary));
    }

    private void OnHistoryChanged(object? sender, EventArgs e) =>
        Dispatcher.UIThread.Post(RefreshHistory);

    private void OnRefreshHistory(object? sender, RoutedEventArgs e)
    {
        RefreshHistory();
        HistoryActionSummary = "已刷新。";
    }

    private void OnOpenHistoryFile(object? sender, RoutedEventArgs e)
    {
        History?.OpenFile();
        HistoryActionSummary = "记录文件：" + (History?.FilePath ?? "插件未就绪");
    }

    private void OnOpenHistoryFolder(object? sender, RoutedEventArgs e) =>
        History?.OpenFolder();

    private void OnExportHistoryCsv(object? sender, RoutedEventArgs e)
    {
        if (History is null)
        {
            HistoryActionSummary = "插件未就绪。";
            return;
        }

        HistoryActionSummary = History.ExportCsv()
            ? $"已导出两份：\n通用版（UTF-8）：{History.CsvPath}\nExcel 版（UTF-16，双击不乱码）：{History.CsvExcelPath}\n" +
              "用 Excel / WPS 请打开「Excel 版」；若显示乱码，请用「所在文件夹」里的 _Excel.csv，或点下面的「打开 Excel 版」。"
            : "导出失败，请检查插件配置目录是否可写。";
    }

    private void OnOpenExcelCsv(object? sender, RoutedEventArgs e)
    {
        if (History is null)
        {
            HistoryActionSummary = "插件未就绪。";
            return;
        }

        History.OpenExcelCsv();
        HistoryActionSummary = "已用系统关联程序打开 Excel 版 CSV（UTF-16，中文不乱码）：" + History.CsvExcelPath;
    }

    /// <summary>清空要点两次：第一次只是把后果说清楚，第二次才真的删。</summary>
    private void OnClearHistory(object? sender, RoutedEventArgs e)
    {
        if (History is null)
        {
            return;
        }

        if (!_clearArmed)
        {
            _clearArmed = true;
            HistoryActionSummary = "再点一次「清空记录」确认删除全部历史（不可恢复，建议先导出 CSV）。";
            return;
        }

        _clearArmed = false;
        History.Clear();
        HistoryActionSummary = "已清空全部抽选记录。";
        RefreshHistory();
    }

    /// <summary>记录行里每条照片路径旁的「打开」。</summary>
    private void OnOpenRecordPhoto(object? sender, RoutedEventArgs e)
    {
        var path = (sender as Avalonia.Controls.Button)?.Tag as string;
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        if (!File.Exists(path))
        {
            HistoryActionSummary = "图片已不存在：" + path;
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception)
        {
            HistoryActionSummary = "打不开图片，路径：" + path;
        }
    }

    #endregion

    #region 抽中后朗读名字

    public bool EnableSpeechOnPick
    {
        get => Settings.EnableSpeechOnPick;
        set
        {
            Settings.EnableSpeechOnPick = value;
            Save(nameof(SpeechSummary));
        }
    }

    public double SpeechRate
    {
        get => Settings.SpeechRate;
        set
        {
            Settings.SpeechRate = (int)Math.Round(Math.Clamp(value, -10, 10));
            Save(nameof(SpeechRateText));
        }
    }

    public string SpeechRateText => Settings.SpeechRate.ToString("+0;-0;0", CultureInfo.InvariantCulture);

    public double SpeechVolume
    {
        get => Settings.SpeechVolume;
        set
        {
            Settings.SpeechVolume = (int)Math.Round(Math.Clamp(value, 0, 100));
            Save(nameof(SpeechVolumeText));
        }
    }

    public string SpeechVolumeText => $"{Settings.SpeechVolume}%";

    /// <summary>系统语音列表，第 0 项是「系统默认」。</summary>
    public string[] SpeechVoices { get; private set; } = new[] { "（系统默认）" };

    public int SpeechVoiceIndex
    {
        get
        {
            if (string.IsNullOrWhiteSpace(Settings.SpeechVoiceName))
            {
                return 0;
            }

            var index = Array.IndexOf(SpeechVoices, Settings.SpeechVoiceName);
            return index > 0 ? index : 0;
        }
        set
        {
            Settings.SpeechVoiceName = value > 0 && value < SpeechVoices.Length
                ? SpeechVoices[value]
                : null;
            Save(nameof(SpeechSummary));
        }
    }

    public string SpeechSummary
    {
        get
        {
            if (!EnableSpeechOnPick)
            {
                return "已关闭。名单抽中后只显示名字，不会出声。";
            }

            var voice = string.IsNullOrWhiteSpace(Settings.SpeechVoiceName)
                ? "自动优先中文语音"
                : Settings.SpeechVoiceName;
            // 下拉里除「系统默认」外没有可选语音：朗读仍会用系统默认出声，
            // 只是没法在这里切换，别再误说成「没有语音引擎」。
            var tail = SpeechVoices.Length <= 1
                ? "；系统只提供默认语音，没有可切换的语音包"
                : "";
            return $"已开启。名单抽中后朗读名字（{voice}）{tail}；拍照抽人与小组抽选不朗读。";
        }
    }

    public void RefreshSpeechVoices()
    {
        var names = _service?.Speech.GetVoiceNames() ?? Array.Empty<string>();
        var list = new List<string> { "（系统默认）" };
        list.AddRange(names);
        SpeechVoices = list.ToArray();
        Raise(nameof(SpeechVoices), nameof(SpeechVoiceIndex), nameof(SpeechSummary));
    }

    /// <summary>按当前选中的语音 / 语速 / 音量念一句示例，方便课堂上挑一个听得清的声音。</summary>
    private void OnSpeechPreview(object? sender, RoutedEventArgs e) =>
        _service?.Speech.Preview("张三，李四，王五。现在开始点名。",
            Settings.SpeechRate, Settings.SpeechVolume, Settings.SpeechVoiceName);

    #endregion

    #region 自动化 / 规则集

    public string AutomationSummary =>
        "触发器：抽中人选时、名单抽人时、拍照抽人时、一次抽多人时、当抽中指定名字时、\n" +
        "        当悬浮窗隐藏时、当悬浮窗显示时、当悬浮窗位置还原时。\n" +
        "行动：抽选一次、名单抽人、拍照抽人、拍照抽多人、一次抽多人、混合抽人、抽一个小组、\n" +
        "      隐藏悬浮窗、显示悬浮窗、还原悬浮窗位置（在「添加行动 → 随机抽选」）。\n" +
        "      「拍照抽多人」「混合抽人」不填人数时按本页设置，填了以填的为准。\n" +
        "规则：最近抽中的人是、最近一次抽选方式是、本轮剩余人数不超过、悬浮窗偏离默认位置。\n" +
        "例：当悬浮窗位置还原时 → 行动「隐藏悬浮窗」（位置归位后自动收起）。";

    public string SampleSummary
    {
        get => _sampleSummary;
        private set
        {
            _sampleSummary = value;
            Raise(nameof(SampleSummary));
        }
    }

    /// <summary>
    /// 往当前自动化配置里加一条示例工作流（含规则集）。
    /// </summary>
    /// <remarks>
    /// 默认把行动组设为<b>不启用</b>，避免用户还没看清就真的开始连锁抽人；
    /// 想用的时候在自动化设置里打开即可。重复点不会加第二份。
    /// </remarks>
    private void OnAddSampleWorkflow(object? sender, RoutedEventArgs e)
    {
#if STANDALONE
        SampleSummary = "独立版没有 ClassIsland 自动化，这一项只在插件里可用。";
#else
        var automation = IAppHost.Host?.Services.GetService<IAutomationService>();
        if (automation is null)
        {
            SampleSummary = "自动化服务还没就绪，稍后再试。";
            return;
        }

        const string workflowName = "随机抽选 · 示例规则集";
        if (automation.Workflows.Any(x => x.ActionSet.Name == workflowName))
        {
            SampleSummary = "示例规则集已经在自动化里了，去「应用设置 → 自动化」查看。";
            return;
        }

        var workflow = new Workflow
        {
            IsConditionEnabled = true,
            ActionSet = new ActionSet
            {
                Name = workflowName,
                IsEnabled = false,
                ActionItems =
                [
                    new ActionItem
                    {
                        Id = "gordon.randompicker.action.roster",
                        Settings = new PickerActionSettings { Count = 1 }
                    }
                ]
            },
            Ruleset = new Ruleset
            {
                Groups =
                [
                    new RuleGroup
                    {
                        Rules =
                        [
                            new Rule
                            {
                                Id = PickerRules.LastNameId,
                                Settings = new PickerRuleSettings { Name = "张三" }
                            }
                        ]
                    }
                ]
            }
        };

        workflow.Triggers.Add(new TriggerSettings
        {
            Id = "gordon.randompicker.trigger.pickedName",
            Settings = new PickerNameMatchSettings { Name = "张三" }
        });

        automation.Workflows.Add(workflow);
        automation.SaveConfig("添加随机抽选示例规则集");
        SampleSummary = "已添加。到「应用设置 → 自动化」里把行动组启用即可生效（已改成你想要的规则）。";
#endif
    }

    #endregion

    #region 抽选动画

    /// <summary>动画样式下拉框的选项文案。</summary>
    /// <remarks>顺序必须和 <see cref="RevealAnimationStyle"/> 的枚举值一一对应，改了要两边一起改。</remarks>
    public List<string> AnimationStyleNames { get; } =
        ["无动画", "滚动名字", "CSGO 开箱", "老虎机", "拼多多转盘"];

    /// <summary>下拉框当前选中的下标。</summary>
    public int AnimationStyleIndex
    {
        // 枚举值本身就是下标。
        get => (int)Settings.AnimationStyle;
        set
        {
            // 喵~防御：下拉框理论上不会给出越界下标，但配置被手改坏时可能，直接忽略。
            if (value < 0 || value > (int)RevealAnimationStyle.Wheel)
            {
                return;
            }

            Settings.AnimationStyle = (RevealAnimationStyle)value;
            // 存盘并刷新说明文字，以及四个时长滑块各自的可用状态。
            Save(nameof(AnimationSummary), nameof(HeroAnimationState),
                nameof(IsScrollStyle), nameof(IsCsgoStyle), nameof(IsSlotStyle), nameof(IsWheelStyle));
        }
    }

    /// <summary>当前选的是不是滚动名字（决定对应那个时长滑块能不能拖）。</summary>
    public bool IsScrollStyle => Settings.AnimationStyle == RevealAnimationStyle.Scroll;

    /// <summary>当前选的是不是 CSGO 开箱。</summary>
    public bool IsCsgoStyle => Settings.AnimationStyle == RevealAnimationStyle.Csgo;

    /// <summary>当前选的是不是老虎机。</summary>
    public bool IsSlotStyle => Settings.AnimationStyle == RevealAnimationStyle.Slot;

    /// <summary>当前选的是不是转盘。</summary>
    public bool IsWheelStyle => Settings.AnimationStyle == RevealAnimationStyle.Wheel;

    /// <summary>样式下面那行说明。</summary>
    public string AnimationSummary => Settings.AnimationStyle switch
    {
        RevealAnimationStyle.None => "抽完直接出结果，没有动画。",
        RevealAnimationStyle.Scroll => "中央大字快速换名字，线性减速后定格。",
        RevealAnimationStyle.Csgo => "名字方块横向滚过，指针停在中间那一个上。",
        RevealAnimationStyle.Slot => "逐格抽字，每格从还有可能的字里挑。名单里一旦有超过四个字的名字，会自动改用滚动名字。",
        RevealAnimationStyle.Wheel => "指针先停在两个名字的缝上，再滑进中选的那一格。",
        _ => string.Empty
    };

    /// <summary>滚动名字的时长，单位：秒。</summary>
    public double ScrollDuration
    {
        get => Settings.ScrollDurationSeconds;
        set
        {
            // 保留一位小数，滑块的刻度就是 0.5。
            Settings.ScrollDurationSeconds = Math.Round(value, 1);
            Save(nameof(ScrollDurationText));
        }
    }

    /// <summary>滚动名字时长的显示文字。</summary>
    public string ScrollDurationText => $"{Settings.ScrollDurationSeconds:F1} 秒";

    /// <summary>CSGO 开箱的时长，单位：秒。</summary>
    public double CsgoDuration
    {
        get => Settings.CsgoDurationSeconds;
        set
        {
            Settings.CsgoDurationSeconds = Math.Round(value, 1);
            Save(nameof(CsgoDurationText));
        }
    }

    /// <summary>CSGO 开箱时长的显示文字。</summary>
    public string CsgoDurationText => $"{Settings.CsgoDurationSeconds:F1} 秒";

    /// <summary>老虎机每一格的时长，单位：秒。</summary>
    public double SlotStep
    {
        get => Settings.SlotStepSeconds;
        set
        {
            Settings.SlotStepSeconds = Math.Round(value, 1);
            Save(nameof(SlotStepText));
        }
    }

    /// <summary>老虎机每格时长的显示文字。</summary>
    public string SlotStepText => $"{Settings.SlotStepSeconds:F1} 秒/格";

    /// <summary>转盘转到边界的时长，单位：秒。</summary>
    public double WheelDuration
    {
        get => Settings.WheelDurationSeconds;
        set
        {
            Settings.WheelDurationSeconds = Math.Round(value, 1);
            Save(nameof(WheelDurationText));
        }
    }

    /// <summary>转盘时长的显示文字。</summary>
    public string WheelDurationText => $"{Settings.WheelDurationSeconds:F1} 秒";

    /// <summary>CSGO 动画里各档品质的名字，给设置页那几个滑块当标题用。</summary>
    /// <remarks>顺序必须和 <see cref="ItemRarity"/> 的枚举一致，改了要两边一起改。</remarks>
    public List<string> RarityNames { get; } =
        ItemRarityTable.Tiers.Select(tier => tier.Name).ToList();

    /// <summary>某一档品质的默认权重（百分数）。</summary>
    /// <param name="index">档位下标，0 是最常见的军规级。</param>
    public double RarityWeightOf(int index) => ItemRarityTable.DefaultWeightOf((ItemRarity)index);

    /// <summary>某一档品质当前配的权重（百分数）。</summary>
    /// <param name="index">档位下标。</param>
    /// <remarks>
    /// 喵~防御：配置被手改坏、<c>RarityWeights</c> 长度不足时返回默认值，
    /// 而不是让设置页直接抛异常打不开。
    /// </remarks>
    public double RarityWeight(int index) =>
        Settings.RarityWeights is { } weights && index >= 0 && index < weights.Count
            ? weights[index]
            : RarityWeightOf(index);

    /// <summary>把某一档的权重写回去。</summary>
    /// <param name="index">档位下标。</param>
    /// <param name="value">新的权重（百分数）。</param>
    /// <remarks>
    /// 五个滑块各自独立写入，不做归一化：用户可以把总数拖成任何值，
    /// 抽的时候按相对比例算。这样调概率时不用一边拖一边心算总和。
    /// </remarks>
    public void SetRarityWeight(int index, double value)
    {
        // 喵~防御：越界下标直接忽略，别把整个列表改坏。
        if (index < 0 || index >= ItemRarityTable.Tiers.Count)
        {
            return;
        }

        // 配置里的列表长度不足时先补齐，免得后面按下标写入时越界。
        while (Settings.RarityWeights.Count <= index)
        {
            Settings.RarityWeights.Add(0);
        }

        // 保留两位小数：0.26% 这种值只留一位就没了。
        Settings.RarityWeights[index] = Math.Round(value, 2);
        Save(nameof(RaritySummary), nameof(RarityWeight0), nameof(RarityWeight1),
            nameof(RarityWeight2), nameof(RarityWeight3), nameof(RarityWeight4));
    }

    /// <summary>各档权重的显示值，给界面绑定用。</summary>
    public double RarityWeight0
    {
        get => RarityWeight(0);
        set => SetRarityWeight(0, value);
    }

    /// <summary>第二档（受限级）的权重。</summary>
    public double RarityWeight1
    {
        get => RarityWeight(1);
        set => SetRarityWeight(1, value);
    }

    /// <summary>第三档（保密级）的权重。</summary>
    public double RarityWeight2
    {
        get => RarityWeight(2);
        set => SetRarityWeight(2, value);
    }

    /// <summary>第四档（隐秘级）的权重。</summary>
    public double RarityWeight3
    {
        get => RarityWeight(3);
        set => SetRarityWeight(3, value);
    }

    /// <summary>第五档（罕见特殊物品）的权重。</summary>
    public double RarityWeight4
    {
        get => RarityWeight(4);
        set => SetRarityWeight(4, value);
    }

    /// <summary>各档权重的显示文字。</summary>
    public List<string> RarityWeightTexts =>
        ItemRarityTable.Tiers
            .Select((tier, index) => $"{tier.Name} {RarityWeight(index):0.##}%")
            .ToList();

    /// <summary>品质那一段下面的说明。</summary>
    public string RaritySummary
    {
        get
        {
            // 把当前权重按相对比例换算成「每几抽见一次」，比一串百分数直观得多。
            var buckets = ItemRarityTable.ToBuckets(Settings.RarityWeights);
            var total = buckets.Sum();
            if (total <= 0)
            {
                // 全是 0 的时候抽不出来，抽的时候会退回最常见那一档。
                return "五个权重全是 0，抽的时候会一律按军规级处理。";
            }

            // 逐档算出「平均几抽见一次」。
            var parts = ItemRarityTable.Tiers
                .Select((tier, index) => buckets[index] <= 0
                    ? $"{tier.Name} 不出"
                    : $"{tier.Name} 约 1/{total / (double)buckets[index]:0} 抽")
                .ToList();

            return "只影响方块颜色，不影响抽到谁。" + string.Join("　", parts);
        }
    }

    #endregion

    #region 摄像头

    public List<string> CameraNames { get; private set; } = [];

    public int CameraIndex
    {
        get
        {
            var index = _cameras.FindIndex(x => x.Id == Settings.CameraDeviceId);
            return index < 0 ? 0 : index;
        }
        set
        {
            if (value < 0 || value >= _cameras.Count)
            {
                return;
            }

            Settings.CameraDeviceId = _cameras[value].Id;
            Settings.CameraDeviceName = _cameras[value].Name;
            Save(nameof(CameraSummary));
        }
    }

    public string CameraSummary => _cameras.Count == 0
        ? "未检测到摄像头。需在系统设置中允许桌面应用访问相机。"
        : $"检测到 {_cameras.Count} 个摄像头，拍摄使用其最高分辨率。";

    /// <summary>抽完之后摄像头继续开着多少秒。</summary>
    public double KeepAlive
    {
        get => Settings.CameraKeepAliveSeconds;
        set
        {
            Settings.CameraKeepAliveSeconds = (int)Math.Round(value);
            Save(nameof(KeepAliveText), nameof(KeepAliveSummary));
        }
    }

    public string KeepAliveText => Settings.CameraKeepAliveSeconds <= 0
        ? "用后即关"
        : $"{Settings.CameraKeepAliveSeconds} 秒";

    public string KeepAliveSummary =>
        "默认用后即关。保持开启可加快连续抽取，但期间指示灯常亮、摄像头被占用；" +
        "超时自动关闭，看班需要摄像头时立即关闭。" +
        (CameraPicker.IsWarm ? "\n当前:已开启。" : "\n当前:未开启。");

    #endregion

    #region 检测

    public double Threshold
    {
        get => Settings.FaceScoreThreshold;
        set
        {
            Settings.FaceScoreThreshold = Math.Round(value, 2);
            Save(nameof(ThresholdText));
        }
    }

    public string ThresholdText => $"{Settings.FaceScoreThreshold:F2}";

    public double TileGrid
    {
        get => Settings.TileGrid;
        set
        {
            Settings.TileGrid = (int)Math.Round(value);
            Save(nameof(TileGridText));
        }
    }

    public string TileGridText => $"{Settings.TileGrid}×{Settings.TileGrid}";

    public double AvoidRecent
    {
        get => Settings.PhotoAvoidRecent;
        set
        {
            Settings.PhotoAvoidRecent = (int)Math.Round(value);
            CameraPicker.ForgetRecent();
            Save(nameof(AvoidRecentText));
        }
    }

    public string AvoidRecentText =>
        Settings.PhotoAvoidRecent <= 0 ? "不回避" : $"{Settings.PhotoAvoidRecent} 人";

    public double TextChance
    {
        get => Settings.PhotoTextChance;
        set
        {
            Settings.PhotoTextChance = (int)Math.Round(value);
            Save(nameof(TextChanceText));
        }
    }

    public string TextChanceText =>
        Settings.PhotoTextChance <= 0 ? "不混入" : $"{Settings.PhotoTextChance}%";

    public bool SeparateTextRoster
    {
        get => Settings.SeparateTextRoster;
        set
        {
            Settings.SeparateTextRoster = value;
            Save();
        }
    }

    public double CropWidth
    {
        get => Settings.CropWidthFactor;
        set
        {
            Settings.CropWidthFactor = Math.Round(value, 1);
            Save(nameof(CropText));
        }
    }

    public double CropHeight
    {
        get => Settings.CropHeightFactor;
        set
        {
            Settings.CropHeightFactor = Math.Round(value, 1);
            Save(nameof(CropText));
        }
    }

    public string CropText => $"{Settings.CropWidthFactor:F1}× / {Settings.CropHeightFactor:F1}×";

    public bool UseTiled
    {
        get => Settings.UseTiledDetection;
        set
        {
            Settings.UseTiledDetection = value;
            Save(nameof(UseTiled));
        }
    }

    public bool SavePhotos
    {
        get => Settings.SavePhotos;
        set
        {
            Settings.SavePhotos = value;
            Save(nameof(SavePhotos));
        }
    }

    /// <summary>照片保存目录。留空 = 插件配置目录下的「照片」子目录。</summary>
    public string PhotoSaveDirectory
    {
        get => Settings.PhotoSaveDirectory;
        set
        {
            Settings.PhotoSaveDirectory = value?.Trim() ?? string.Empty;
            Save(nameof(PhotoSaveDirectory), nameof(PhotoSaveDirectorySummary));
        }
    }
    #region 全屏可见 / 姿态优先 / 手势恢复

    private string _poseDownloadStatus = string.Empty;
    private double _poseDownloadProgress;
    private bool _poseDownloading;
    // 下载结束后置位，挡住排在 UI 队列里的迟到进度回调（否则 100% 会盖掉「已下载」）。
    private bool _poseDownloadSettled;

    /// <summary>全屏视频播放时保持悬浮窗可见。</summary>
    public bool FullscreenKeepVisible
    {
        get => Settings.FullscreenKeepVisible;
        set
        {
            Settings.FullscreenKeepVisible = value;
            _service?.ApplyNewFeatureSettings();
            Save();
        }
    }

    public string FullscreenSummary => Settings.FullscreenKeepVisible
        ? "已开启：检测到全屏独占窗口（视频/网课全屏）时，悬浮窗会加快置顶重申，保持可见。"
        : "已关闭：全屏窗口可能盖住悬浮窗。";

    // ---- 姿态优先抽取 ----

    public bool EnablePosePriority
    {
        get => Settings.EnablePosePriority;
        set
        {
            // 没模型就开不了：界面上开关是禁用的，这里再挡一道，防止绑定/老配置绕过。
            if (value && !PoseModeToggleEnabled)
            {
                _poseDownloadStatus = _service?.IsPoseModelPresent == true
                    ? "姿态模型正在下载，请等下载完成后再开启姿态模式。"
                    : "请先下载姿态模型（约 13 MB），再开启姿态优先。";
                Raise(nameof(PoseModelStatus), nameof(EnablePosePriority));
                return;
            }

            Settings.EnablePosePriority = value;
            _service?.ApplyNewFeatureSettings();
            Save(nameof(PoseSummary), nameof(PoseModelStatus));
        }
    }

    /// <summary>姿态模型就绪且不在下载中，才允许开启姿态优先。</summary>
    public bool PoseModeToggleEnabled => !_poseDownloading && _service?.IsPoseModelPresent == true;

    public bool PosePreferSleeping
    {
        get => Settings.PosePreferSleeping;
        set { Settings.PosePreferSleeping = value; Save(nameof(PoseSummary)); }
    }

    public bool PosePreferHeadDown
    {
        get => Settings.PosePreferHeadDown;
        set { Settings.PosePreferHeadDown = value; Save(nameof(PoseSummary)); }
    }

    public bool PosePreferHiding
    {
        get => Settings.PosePreferHiding;
        set { Settings.PosePreferHiding = value; Save(nameof(PoseSummary)); }
    }

    public double PoseConfidence
    {
        get => Settings.PoseConfidence;
        set { Settings.PoseConfidence = Math.Clamp(value, 0.1, 0.95); Save(nameof(PoseConfidenceText)); }
    }

    public string PoseConfidenceText => $"{Settings.PoseConfidence:F2}";

    /// <summary>关键点置信度：低于此值的身体点视为看不见。调低可减少正常坐姿被误判为遮挡。</summary>
    public double PoseKeyPointConfidence
    {
        get => Settings.PoseKeyPointConfidence;
        set { Settings.PoseKeyPointConfidence = Math.Clamp(value, 0.15, 0.80); Save(nameof(PoseKeyPointConfidenceText)); }
    }

    public string PoseKeyPointConfidenceText => $"{Settings.PoseKeyPointConfidence:F2}";

    public string PoseSummary
    {
        get
        {
            if (!Settings.EnablePosePriority)
            {
                return "关闭：拍照抽人按原逻辑从所有人里随机抽。";
            }

            var list = new List<string>();
            if (Settings.PosePreferSleeping) list.Add("趴桌/睡觉");
            if (Settings.PosePreferHeadDown) list.Add("低头");
            if (Settings.PosePreferHiding) list.Add("躲藏/被遮挡");
            var which = list.Count > 0 ? string.Join("、", list) : "（未选任何姿态）";
            return $"拍照抽人时，检测到 {which} 的人会优先被抽中；画面里没有命中这些姿态时照常从全体抽。" +
                   "只识别画面里看得到的人，闭眼、完全躲到桌下等识别不到。";
        }
    }

    /// <summary>姿态模型下载状态文案。</summary>
    public string PoseModelStatus =>
        _poseDownloadStatus.Length > 0
            ? _poseDownloadStatus
            : (_service?.IsPoseModelPresent == true
                ? "姿态模型已下载，可以开启姿态优先。"
                : "姿态模型未下载（约 13 MB）。下载后才能开启姿态优先；不开这个功能就不下载、不占空间。");

    public bool PoseDownloading
    {
        get => _poseDownloading;
        set
        {
            _poseDownloading = value;
            Raise(nameof(PoseDownloading), nameof(PoseDownloadButtonEnabled), nameof(PoseModeToggleEnabled));
        }
    }

    public bool PoseDownloadButtonEnabled => !_poseDownloading;

    public double PoseDownloadProgress => _poseDownloadProgress;

    /// <summary>设置页「下载姿态模型」按钮。</summary>
    public async void OnDownloadPoseModel(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_service is null || PoseDownloading)
        {
            return;
        }

        // 模型已经在的话直接报完成，别再下载一遍，也别把状态写成 100%。
        if (_service.IsPoseModelPresent)
        {
            _poseDownloadStatus = "姿态模型已下载，可以开启姿态优先。";
            _poseDownloadProgress = 1;
            Raise(nameof(PoseModelStatus), nameof(PoseModeToggleEnabled));
            return;
        }

        _poseDownloadSettled = false;
        PoseDownloading = true;
        var progress = new Progress<double>(p =>
        {
            // 进度回调走 UI 队列，可能排在结束动作后面才到；那时不能再改状态。
            if (_poseDownloadSettled)
            {
                return;
            }

            _poseDownloadProgress = p;
            _poseDownloadStatus = p >= 1
                ? "正在保存姿态模型…"
                : $"正在下载姿态模型：{p:P0}";
            Raise(nameof(PoseDownloadProgress), nameof(PoseModelStatus));
        });

        bool ok;
        try
        {
            ok = await _service.DownloadPoseModelAsync(progress);
        }
        catch (Exception)
        {
            ok = false;
        }

        // 先关掉回调通道，再写最终状态；顺序反了就会被迟到的 100% 覆盖。
        _poseDownloadSettled = true;
        PoseDownloading = false;
        _poseDownloadStatus = ok
            ? "姿态模型已下载，可以开启姿态优先。"
            : "下载失败，请检查网络后重试（不影响其它功能）。";
        Raise(nameof(PoseModelStatus), nameof(PoseSummary), nameof(PoseModeToggleEnabled));
    }

    // ---- 自定义位置手势恢复 ----

    public bool EnableGestureRestore
    {
        get => Settings.EnableGestureRestore;
        set
        {
            Settings.EnableGestureRestore = value;
            _service?.ApplyGestureRestore();
            Save(nameof(GestureSummary));
        }
    }

    public int GestureRestoreMode
    {
        get => Settings.GestureRestoreMode;
        set
        {
            Settings.GestureRestoreMode = Math.Clamp(value, 0, 1);
            _service?.ApplyGestureRestore();
            Save(nameof(GestureSummary), nameof(GestureHoldVisible), nameof(GestureClickVisible));
        }
    }

    public bool GestureHoldVisible => Settings.GestureRestoreMode == 1;
    public bool GestureClickVisible => Settings.GestureRestoreMode == 0;

    public double GestureClickCount
    {
        get => Settings.GestureClickCount;
        set
        {
            Settings.GestureClickCount = (int)Math.Round(Math.Clamp(value, 2, 20));
            _service?.ApplyGestureRestore();
            Save(nameof(GestureClickCountText), nameof(GestureSummary));
        }
    }

    public string GestureClickCountText => $"{Settings.GestureClickCount} 次";

    public double GestureClickWindow
    {
        get => Settings.GestureClickWindow;
        set
        {
            Settings.GestureClickWindow = Math.Clamp(value, 0.2, 30);
            _service?.ApplyGestureRestore();
            Save(nameof(GestureClickWindowText), nameof(GestureSummary));
        }
    }

    public string GestureClickWindowText => $"{Settings.GestureClickWindow:F1} 秒";

    public double GestureHoldSeconds
    {
        get => Settings.GestureHoldSeconds;
        set
        {
            Settings.GestureHoldSeconds = Math.Clamp(value, 0.1, 30);
            _service?.ApplyGestureRestore();
            Save(nameof(GestureHoldSecondsText), nameof(GestureSummary));
        }
    }

    public string GestureHoldSecondsText => $"{Settings.GestureHoldSeconds:F1} 秒";

    public string GestureSummary
    {
        get
        {
            if (!Settings.EnableGestureRestore)
            {
                return "关闭：悬浮窗隐藏后只能用快捷键、设置页或 URL / 自动化叫回。";
            }

            var action = Settings.GestureRestoreMode == 1
                ? $"长按 {Settings.GestureHoldSeconds:F1} 秒"
                : $"{Settings.GestureClickWindow:F1} 秒内连击 {Settings.GestureClickCount} 次";
            return $"已开启：悬浮窗隐藏后，在屏幕坐标 ({Settings.GestureRegionLeft},{Settings.GestureRegionTop})" +
                   $" 到 ({Settings.GestureRegionRight},{Settings.GestureRegionBottom}) 的区域里{action}，即可叫回悬浮窗。" +
                   "仅在悬浮窗隐藏时生效，平时点击不影响正常操作。";
        }
    }

    public double GestureRegionLeft
    {
        get => Settings.GestureRegionLeft;
        set { Settings.GestureRegionLeft = (int)Math.Round(value); _service?.ApplyGestureRestore(); Save(nameof(GestureSummary), nameof(GestureRegionText)); }
    }

    public double GestureRegionTop
    {
        get => Settings.GestureRegionTop;
        set { Settings.GestureRegionTop = (int)Math.Round(value); _service?.ApplyGestureRestore(); Save(nameof(GestureSummary), nameof(GestureRegionText)); }
    }

    public double GestureRegionRight
    {
        get => Settings.GestureRegionRight;
        set { Settings.GestureRegionRight = (int)Math.Round(value); _service?.ApplyGestureRestore(); Save(nameof(GestureSummary), nameof(GestureRegionText)); }
    }

    public double GestureRegionBottom
    {
        get => Settings.GestureRegionBottom;
        set { Settings.GestureRegionBottom = (int)Math.Round(value); _service?.ApplyGestureRestore(); Save(nameof(GestureSummary), nameof(GestureRegionText)); }
    }

    public string GestureRegionText =>
        $"({Settings.GestureRegionLeft}, {Settings.GestureRegionTop}) → ({Settings.GestureRegionRight}, {Settings.GestureRegionBottom})";

    // TextBox 绑定用的字符串桥接，解析失败时保留原值，不打断输入。
    public string GestureLeftText
    {
        get => Settings.GestureRegionLeft.ToString();
        set { if (int.TryParse(value, out var v)) GestureRegionLeft = v; else Raise(nameof(GestureLeftText)); }
    }

    public string GestureTopText
    {
        get => Settings.GestureRegionTop.ToString();
        set { if (int.TryParse(value, out var v)) GestureRegionTop = v; else Raise(nameof(GestureTopText)); }
    }

    public string GestureRightText
    {
        get => Settings.GestureRegionRight.ToString();
        set { if (int.TryParse(value, out var v)) GestureRegionRight = v; else Raise(nameof(GestureRightText)); }
    }

    public string GestureBottomText
    {
        get => Settings.GestureRegionBottom.ToString();
        set { if (int.TryParse(value, out var v)) GestureRegionBottom = v; else Raise(nameof(GestureBottomText)); }
    }

    private ScreenRegionPicker? _regionPicker;
    private int _regionPickStep;
    private int _pickX, _pickY;
    private string _regionPickHint = string.Empty;

    /// <summary>拾取提示：告诉用户现在该点哪里、怎么取消。</summary>
    public string RegionPickHint
    {
        get => _regionPickHint;
        private set { _regionPickHint = value; Raise(nameof(RegionPickHint)); }
    }

    public bool RegionPicking => _regionPicker is not null;

    public string RegionPickButtonText => RegionPicking ? "拾取中…（右键 / Esc 取消）" : "点击选取恢复区域";

    /// <summary>点按钮进入拾取；到屏幕上点两下，自动写成区域矩形。</summary>
    private void OnPickRegion(object? sender, RoutedEventArgs e)
    {
        if (RegionPicking)
        {
            CancelRegionPick();
            return;
        }

        if (!OperatingSystem.IsWindows())
        {
            RegionPickHint = "点击拾取仅支持 Windows，请手动填写坐标。";
            return;
        }

        _regionPickStep = 0;
        RegionPickHint = "第 1 次点击：请在屏幕上点区域的一角（通常是左上）。右键或 Esc 取消。";
        Raise(nameof(RegionPickButtonText));
        try
        {
            _regionPicker = new ScreenRegionPicker(OnRegionPointCaptured, OnRegionPickCancelled);
        }
        catch (Exception)
        {
            _regionPicker = null;
            RegionPickHint = "无法启动鼠标拾取，请手动填写坐标。";
            Raise(nameof(RegionPickButtonText));
        }
    }

    /// <summary>钩子线程回调，先切回 UI 线程再改设置。</summary>
    private void OnRegionPointCaptured(int x, int y)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_regionPickStep == 0)
            {
                _pickX = x;
                _pickY = y;
                _regionPickStep = 1;
                RegionPickHint = $"已记下 ({x}, {y})。第 2 次点击：请点区域的另一角（通常是右下）。";
                return;
            }

            Settings.GestureRegionLeft = Math.Min(_pickX, x);
            Settings.GestureRegionTop = Math.Min(_pickY, y);
            Settings.GestureRegionRight = Math.Max(_pickX, x);
            Settings.GestureRegionBottom = Math.Max(_pickY, y);
            _service?.ApplyGestureRestore();
            Save(nameof(GestureSummary), nameof(GestureRegionText), nameof(GestureLeftText),
                nameof(GestureTopText), nameof(GestureRightText), nameof(GestureBottomText));
            RegionPickHint = $"已录入区域：{GestureRegionText}";
            StopRegionPick();
        });
    }

    private void OnRegionPickCancelled() =>
        Dispatcher.UIThread.Post(CancelRegionPick);

    private void CancelRegionPick()
    {
        StopRegionPick();
        RegionPickHint = "已取消拾取，区域坐标未改动。";
    }

    private void StopRegionPick()
    {
        _regionPicker?.Dispose();
        _regionPicker = null;
        Raise(nameof(RegionPickButtonText));
    }

    #endregion


    /// <summary>当前实际生效的保存目录，界面上直接显示出来。</summary>
    public string PhotoSaveDirectorySummary =>
        "当前：" + EffectivePhotoDirectory() +
        "。留空则存到插件配置目录下的「照片」文件夹；目录不存在会自动创建。";

    private string EffectivePhotoDirectory()
    {
        // 直接从输入框取值，不依赖 TextBox 绑定的回写时机。
        var custom = (PhotoDirBox?.Text ?? Settings.PhotoSaveDirectory ?? string.Empty).Trim();
        return custom.Length > 0
            ? custom
            : Path.Combine(_service?.ConfigFolder ?? string.Empty, "照片");
    }

    private async void OnBrowsePhotoDir(object? sender, RoutedEventArgs e)
    {
        try
        {
            var provider = TopLevel.GetTopLevel(this)?.StorageProvider;
            if (provider is null)
            {
                return;
            }

            var folders = await provider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "选择照片保存目录",
                AllowMultiple = false
            });
            if (folders.Count == 0)
            {
                return;
            }

            var path = folders[0].TryGetLocalPath();
            if (string.IsNullOrEmpty(path))
            {
                return;
            }

            PhotoSaveDirectory = path;
            if (PhotoDirBox is not null)
            {
                PhotoDirBox.Text = path;
            }
        }
        catch (Exception)
        {
            // 选不了目录就继续手填路径，不打断设置页。
        }
    }

    private void OnOpenPhotoDir(object? sender, RoutedEventArgs e)
    {
        try
        {
            var dir = EffectivePhotoDirectory();
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
        }
        catch (Exception)
        {
            // 目录打不开不影响其它设置。
        }
    }

    #endregion

    #region 试拍

    public bool CanShoot => !_shooting && _cameras.Count > 0;

    /// <summary>试拍结果。这里的数字就是判断「能不能用」的全部依据。</summary>
    public string ShotSummary
    {
        get
        {
            if (_shooting)
            {
                return "正在拍摄……";
            }

            if (_lastShot is null)
            {
                return "拍摄一张，检查检测效果。";
            }

            return (_lastShot.Success ? "✓ " : "⚠ ") + _lastShot.Message + "\n" + _lastShot.Diagnostics;
        }
    }

    public Bitmap? Preview => _lastShot?.Annotated;

    public bool HasPreview => _lastShot?.Annotated is not null;
    /// <summary>试拍时是否显示识别到的姿态（动作）信息。</summary>
    public bool TrialShowPoseInfo
    {
        get => Settings.TrialShowPoseInfo;
        set { Settings.TrialShowPoseInfo = value; Save(); }
    }


    /// <summary>预览图按 MaxHeight=420 / MaxWidth=620 等比缩放后的尺寸。</summary>
    private double PreviewScale => _lastShot is null
        ? 1
        : Math.Min(1, Math.Min(420.0 / Math.Max(1, _lastShot.FrameHeight),
            620.0 / Math.Max(1, _lastShot.FrameWidth)));

    public double PreviewDisplayWidth => _lastShot is null ? 0 : _lastShot.FrameWidth * PreviewScale;
    public double PreviewDisplayHeight => _lastShot is null ? 0 : _lastShot.FrameHeight * PreviewScale;

    #endregion

    private async Task LoadCamerasAsync()
    {
        var found = await CameraPicker.ListCamerasAsync();
        Dispatcher.UIThread.Post(() =>
        {
            _cameras = found;
            CameraNames = found.Select(x => x.Name).ToList();
            Raise(nameof(CameraNames), nameof(CameraIndex), nameof(CameraSummary), nameof(CanShoot));
        });
    }

    private void OnRefreshCameras(object? sender, RoutedEventArgs e) => _ = LoadCamerasAsync();

    private void OnCloseCamera(object? sender, RoutedEventArgs e) =>
        _ = CameraPicker.ShutdownCameraAsync().ContinueWith(_ =>
            Dispatcher.UIThread.Post(() => Raise(nameof(KeepAliveSummary))));

    private async void OnTestShot(object? sender, RoutedEventArgs e)
    {
        if (_service is null || _shooting)
        {
            return;
        }

        _shooting = true;
        _lastShot = null;
        Raise(nameof(ShotSummary), nameof(CanShoot), nameof(Preview), nameof(HasPreview),
            nameof(PreviewDisplayWidth), nameof(PreviewDisplayHeight));

        try
        {
            // annotate: true —— 把检测框画在缩略图上，「漏了谁」是看得见的，不用凭数字猜。
            _lastShot = await CameraPicker.CaptureAndPickAsync(
                Settings, PickerHostService.PluginDirectory, _service.ConfigFolder, annotate: true);
        }
        catch (Exception ex)
        {
            _lastShot = new ShotResult { Success = false, Message = ex.Message };
        }
        finally
        {
            _shooting = false;
            Raise(nameof(ShotSummary), nameof(CanShoot), nameof(Preview), nameof(HasPreview),
                nameof(KeepAliveSummary),
                nameof(PreviewDisplayWidth), nameof(PreviewDisplayHeight));
        }
    }

    /// <summary>写盘并通知界面。数值类设置改完都走这儿。</summary>
    private void Save(params string[] alsoChanged)
    {
        // 打个标记：这次落盘是自己引起的，回声不用再刷一遍自己。
        // 不这么做的话，拖滑块时每动一格都会触发一次「重读全部设置」，
        // 滑块会被刚落盘的四舍五入值拽回去，手感一顿一顿的。
        _savingFromPage = true;
        try
        {
            _service?.SaveSettings();
        }
        finally
        {
            _savingFromPage = false;
        }

        Raise(alsoChanged);
    }

    /// <summary>自己正在写盘。</summary>
    private bool _savingFromPage;

    /// <summary>设置从别处（悬浮钮右键菜单）被改了。</summary>
    private void OnSettingsSaved(object? sender, EventArgs e)
    {
        // 自己改的不算「别处」，跳过——理由见 <see cref="Save"/>。
        if (_savingFromPage)
        {
            return;
        }

        // 把和设置有关的那几个绑定全部重读一遍。
        // 界面是按 PropertyChanged 重读的，所以这里只要喊一声，控件就会自己回去取值。
        Raise(nameof(AnimationStyleIndex), nameof(AnimationSummary), nameof(HeroAnimationState),
            nameof(IsScrollStyle), nameof(IsCsgoStyle), nameof(IsSlotStyle), nameof(IsWheelStyle),
            nameof(ScrollDuration), nameof(ScrollDurationText),
            nameof(CsgoDuration), nameof(CsgoDurationText),
            nameof(SlotStep), nameof(SlotStepText),
            nameof(WheelDuration), nameof(WheelDurationText),
            nameof(RarityWeight0), nameof(RarityWeight1), nameof(RarityWeight2),
            nameof(RarityWeight3), nameof(RarityWeight4), nameof(RaritySummary),
            nameof(RosterSummary), nameof(SeparateTextRoster), nameof(SavePhotos), nameof(UseTiled));
    }

    /// <summary>
    /// 页面挂进可视树时开始听设置改动。
    /// </summary>
    /// <remarks>
    /// 在挂载/卸载里订阅而不是构造函数里，是因为设置窗口可能反复开关、重建页面实例。
    /// 在构造函数里订阅而不取消，会让已经作废的页面一直被宿主服务引用着，是一次真泄漏。
    /// </remarks>
    protected override void OnAttachedToVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_service is not null)
        {
            _service.SettingsSaved += OnSettingsSaved;
        }
    }

    /// <summary>页面离开可视树时停止监听。</summary>
    protected override void OnDetachedFromVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        if (_service is not null)
        {
            _service.SettingsSaved -= OnSettingsSaved;
        }

        base.OnDetachedFromVisualTree(e);
    }

    /// <summary>从程序集版本读取插件版本，避免关于页与包版本脱节。</summary>
    public string PluginVersion { get; } =
        typeof(PickerSettingsPage).Assembly.GetName().Version is { } v
            ? $"{v.Major}.{v.Minor}.{v.Build}.{v.Revision}"
            : "4.0.3.4";

    /// <summary>设置页与关于页显示插件自带的 icon.png，与 ClassIsland 插件列表保持一致。</summary>
    public Bitmap? PluginIcon { get; } = LoadPluginIcon();

    private static Bitmap? LoadPluginIcon()
    {
        try
        {
            var path = Path.Combine(PickerHostService.PluginDirectory, "icon.png");
            if (!File.Exists(path))
            {
                return null;
            }

            using var stream = File.OpenRead(path);
            return new Bitmap(stream);
        }
        catch
        {
            return null;
        }
    }

    private void OnNavClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not string raw ||
            !int.TryParse(raw, out var index))
        {
            return;
        }

        var tabs = SettingsTabs ?? this.FindControl<Carousel>("SettingsTabs");
        if (tabs is null || index >= tabs.Items.Count)
        {
            return;
        }

        tabs.SelectedIndex = index;
        var nav = NavList ?? this.FindControl<StackPanel>("NavList") ?? button.Parent as Panel;
        if (nav is not null)
        {
            var i = 0;
            foreach (var child in nav.Children.OfType<Button>())
            {
                child.Classes.Set("nav-active", i++ == index);
            }
        }
    }

    private void Raise(params string[] names)
    {
        foreach (var name in names)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }
    }

    public new event PropertyChangedEventHandler? PropertyChanged;
}
