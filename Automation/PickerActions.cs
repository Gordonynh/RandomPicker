using System;
using System.Threading.Tasks;
using ClassIsland.Core.Abstractions.Automation;
using ClassIsland.Core.Attributes;
using ClassIsland.RandomPicker.Models;
using ClassIsland.RandomPicker.Services;

namespace ClassIsland.RandomPicker.Automation;

/// <summary>把行动设置翻译成一次抽选请求。</summary>
internal static class PickerActionBuilder
{
    /// <param name="forced">行动自己强制的抽选方式；Auto 表示读设置里的 Kind。</param>
    public static PickRequest Build(PickerActionSettings? settings, PickKind forced)
    {
        var s = settings ?? new PickerActionSettings();
        var kind = forced != PickKind.Auto ? forced : PickerMatch.ParseKind(s.Kind);
        // Count <= 0 表示「没填人数、跟随设置」：拍照类行动据此用插件里的「一次抽几人」，
        // 名单类行动则自然落到 1 人。填了人数就原样生效，不被设置覆盖。
        var countSpecified = s.Count > 0;

        return new PickRequest
        {
            Kind = kind,
            Count = countSpecified ? Math.Clamp(s.Count, 1, 50) : 1,
            CountSpecified = countSpecified,
            Roster = PickerMatch.ParseRoster(s.Roster),
            RosterProfile = string.IsNullOrWhiteSpace(s.RosterProfile)
                ? null
                : s.RosterProfile.Trim(),
            ShowCenterReveal = s.ShowCenterReveal,
            ShowNotification = s.ShowNotification,
            // 行动里明确选了「拍照抽人」就该真的拍照，不要被混入文字的概率改掉。
            HonorPhotoTextChance = false,
            Origin = "automation"
        };
    }

    public static void Run(PickerEventService events, PickerActionSettings? settings, PickKind forced) =>
        events.Request(Build(settings, forced));
}

/// <summary>
/// 四个抽选类行动共用一个设置类型和一个设置控件，只是各自强制一种抽选方式，
/// 这样「添加行动 → 随机抽选」里能直接挑到想要的那个。
/// </summary>
/// <remarks>
/// <b>每个行动必须直接继承 <see cref="ActionBase{TSettings}"/>。</b>
/// 宿主 <c>ActionBase.GetInstance</c> 只看 <c>GetType().BaseType.GetGenericArguments()</c>
/// 来推断设置类型；中间再插一层非泛型基类会让它拿不到 TSettings，
/// 结果 <c>SettingsInternal</c> 不被赋值，运行期间 <c>Settings</c> 一直是 null。
/// </remarks>

/// <summary>按插件当前模式抽一次（人数可调）。</summary>
[ActionInfo("gordon.randompicker.action.pick", "抽选一次", "\uE8A5",
    defaultGroupToMenu: "随机抽选")]
public sealed class PickOnceAction(PickerEventService events) : ActionBase<PickerActionSettings>
{
    protected override async Task OnInvoke()
    {
        await base.OnInvoke();
        PickerActionBuilder.Run(events, Settings, PickKind.Auto);
    }
}

/// <summary>名单抽人。</summary>
[ActionInfo("gordon.randompicker.action.roster", "名单抽人", "\uE8A5",
    defaultGroupToMenu: "随机抽选")]
public sealed class RosterPickAction(PickerEventService events) : ActionBase<PickerActionSettings>
{
    protected override async Task OnInvoke()
    {
        await base.OnInvoke();
        PickerActionBuilder.Run(events, Settings, PickKind.Roster);
    }
}

/// <summary>拍照抽人。</summary>
[ActionInfo("gordon.randompicker.action.photo", "拍照抽人", "\uE722",
    defaultGroupToMenu: "随机抽选")]
public sealed class PhotoPickAction(PickerEventService events) : ActionBase<PickerActionSettings>
{
    protected override async Task OnInvoke()
    {
        await base.OnInvoke();
        PickerActionBuilder.Run(events, Settings, PickKind.Photo);
    }
}

/// <summary>一次抽多人。没填人数时默认 3 人。</summary>
[ActionInfo("gordon.randompicker.action.multi", "一次抽多人", "\uE902",
    defaultGroupToMenu: "随机抽选")]
public sealed class MultiPickAction(PickerEventService events) : ActionBase<PickerActionSettings>
{
    protected override async Task OnInvoke()
    {
        await base.OnInvoke();
        var settings = Settings ?? new PickerActionSettings();
        PickerActionBuilder.Run(events,
            new PickerActionSettings
            {
                Kind = settings.Kind,
                Count = settings.Count > 1 ? settings.Count : 3,
                Roster = settings.Roster,
                ShowCenterReveal = settings.ShowCenterReveal,
                ShowNotification = settings.ShowNotification
            }, PickKind.Roster);
    }
}

/// <summary>
/// 混合抽人：每一抽按插件设置里的概率随机决定拍照还是名单。
/// </summary>
/// <remarks>
/// 没填人数时把 <c>Count</c> 留 0，交给宿主按设置补：名单侧抽 1 人，
/// 拍照侧按「拍照一次抽几人」。填了人数就以填的为准。
/// </remarks>
[ActionInfo("gordon.randompicker.action.mixed", "混合抽人", "\uE8A5",
    defaultGroupToMenu: "随机抽选")]
public sealed class MixedPickAction(PickerEventService events) : ActionBase<PickerActionSettings>
{
    protected override async Task OnInvoke()
    {
        await base.OnInvoke();
        var settings = Settings ?? new PickerActionSettings();
        PickerActionBuilder.Run(events,
            new PickerActionSettings
            {
                Kind = settings.Kind,
                Count = settings.Count > 1 ? settings.Count : 0,
                Roster = settings.Roster,
                RosterProfile = settings.RosterProfile,
                ShowCenterReveal = settings.ShowCenterReveal,
                ShowNotification = settings.ShowNotification
            }, PickKind.Mixed);
    }
}

/// <summary>
/// 一次拍照抽多人。人数没填时按设置里的「拍照一次抽几人」，并确保至少 2 人。
/// </summary>
[ActionInfo("gordon.randompicker.action.photoMulti", "拍照抽多人", "\uE722",
    defaultGroupToMenu: "随机抽选")]
public sealed class PhotoMultiPickAction(PickerEventService events, PickerHostService host)
    : ActionBase<PickerActionSettings>
{
    protected override async Task OnInvoke()
    {
        await base.OnInvoke();
        var settings = Settings ?? new PickerActionSettings();
        var count = settings.Count > 1
            ? settings.Count
            : Math.Clamp(Math.Max(2, host.Settings.PhotoPickCount), 2, 12);

        PickerActionBuilder.Run(events,
            new PickerActionSettings
            {
                Kind = settings.Kind,
                Count = count,
                Roster = settings.Roster,
                RosterProfile = settings.RosterProfile,
                ShowCenterReveal = settings.ShowCenterReveal,
                ShowNotification = settings.ShowNotification
            }, PickKind.Photo);
    }
}

/// <summary>抽一个小组。组员人数在插件设置里配。</summary>
[ActionInfo("gordon.randompicker.action.group", "抽一个小组", "\uE902",
    defaultGroupToMenu: "随机抽选")]
public sealed class GroupPickAction(PickerEventService events) : ActionBase<PickerActionSettings>
{
    protected override async Task OnInvoke()
    {
        await base.OnInvoke();
        PickerActionBuilder.Run(events, Settings, PickKind.Group);
    }
}

/// <summary>隐藏悬浮窗。</summary>
[ActionInfo("gordon.randompicker.action.hideWindow", "隐藏悬浮窗", "\uE8A5",
    defaultGroupToMenu: "随机抽选")]
public sealed class HideFloatingWindowAction(PickerHostService host) : ActionBase
{
    protected override async Task OnInvoke()
    {
        await base.OnInvoke();
        host.SetFloatingWindowVisible(false);
    }
}

/// <summary>把悬浮窗还原到设置页里记下的默认位置。</summary>
[ActionInfo("gordon.randompicker.action.restorePosition", "还原悬浮窗位置", "\uE8A5",
    defaultGroupToMenu: "随机抽选")]
public sealed class RestoreWindowPositionAction(PickerHostService host) : ActionBase
{
    protected override async Task OnInvoke()
    {
        await base.OnInvoke();
        host.RestoreWindowPosition("automation");
    }
}

/// <summary>显示悬浮窗。</summary>
[ActionInfo("gordon.randompicker.action.showWindow", "显示悬浮窗", "\uE8A5",
    defaultGroupToMenu: "随机抽选")]
public sealed class ShowFloatingWindowAction(PickerHostService host) : ActionBase
{
    protected override async Task OnInvoke()
    {
        await base.OnInvoke();
        host.SetFloatingWindowVisible(true);
    }
}

/// <summary>切换到指定名单档案，只切换不抽人。</summary>
[ActionInfo("gordon.randompicker.action.switchRoster", "切换到指定档案", "\uE8A5",
    defaultGroupToMenu: "随机抽选")]
public sealed class SwitchRosterAction(PickerHostService host) : ActionBase<PickerActionSettings>
{
    protected override async Task OnInvoke()
    {
        await base.OnInvoke();
        var index = host.FindProfileIndex(Settings?.RosterProfile);
        if (index > 0)
        {
            host.SwitchRoster(index, "automation");
        }
    }
}

/// <summary>
/// 按指定档案抽一次：只改这一抽的名单，不切当前档案。
/// 档案名找不到时宿主自动回落到当前档案，不会什么都不抽。
/// </summary>
[ActionInfo("gordon.randompicker.action.profilePick", "按指定档案抽人", "\uE8A5",
    defaultGroupToMenu: "随机抽选")]
public sealed class ProfilePickAction(PickerEventService events) : ActionBase<PickerActionSettings>
{
    protected override async Task OnInvoke()
    {
        await base.OnInvoke();
        PickerActionBuilder.Run(events, Settings, PickKind.Roster);
    }
}

/// <summary>立刻重读指定名单档案，不必等文件监视器或手动刷新。</summary>
[ActionInfo("gordon.randompicker.action.reloadRoster", "重新载入指定档案", "\uE8A5",
    defaultGroupToMenu: "随机抽选")]
public sealed class ReloadRosterAction(PickerHostService host) : ActionBase<PickerActionSettings>
{
    protected override async Task OnInvoke()
    {
        await base.OnInvoke();
        host.ReloadRoster(Settings?.RosterProfile);
    }
}

/// <summary>之后所有抽选只能用拍照方式，直到「还原抽人模式」行动执行。</summary>
[ActionInfo("gordon.randompicker.action.photoOnly", "仅允许拍照抽人", "\uE722",
    defaultGroupToMenu: "随机抽选")]
public sealed class AllowPhotoOnlyAction(PickerHostService host) : ActionBase
{
    protected override async Task OnInvoke()
    {
        await base.OnInvoke();
        host.SetPickRestriction("photo");
    }
}

/// <summary>之后所有抽选只能用名单方式，直到「还原抽人模式」行动执行。</summary>
[ActionInfo("gordon.randompicker.action.rosterOnly", "仅允许名单抽人", "\uE8A5",
    defaultGroupToMenu: "随机抽选")]
public sealed class AllowRosterOnlyAction(PickerHostService host) : ActionBase
{
    protected override async Task OnInvoke()
    {
        await base.OnInvoke();
        host.SetPickRestriction("roster");
    }
}

/// <summary>还原到「仅允许 …」行动触发之前的抽人模式。</summary>
[ActionInfo("gordon.randompicker.action.restoreMode", "还原抽人模式", "\uE8A5",
    defaultGroupToMenu: "随机抽选")]
public sealed class RestorePickModeAction(PickerHostService host) : ActionBase
{
    protected override async Task OnInvoke()
    {
        await base.OnInvoke();
        host.RestorePickMode();
    }
}

/// <summary>禁用所有抽选入口（悬浮窗、URL、HTTP、自动化都不抽）。</summary>
[ActionInfo("gordon.randompicker.action.disablePick", "禁用随机抽人", "\uE8A5",
    defaultGroupToMenu: "随机抽选")]
public sealed class DisablePickingAction(PickerHostService host) : ActionBase
{
    protected override async Task OnInvoke()
    {
        await base.OnInvoke();
        host.SetPickDisabled(true);
    }
}

/// <summary>重新启用抽选。</summary>
[ActionInfo("gordon.randompicker.action.enablePick", "启用随机抽人", "\uE8A5",
    defaultGroupToMenu: "随机抽选")]
public sealed class EnablePickingAction(PickerHostService host) : ActionBase
{
    protected override async Task OnInvoke()
    {
        await base.OnInvoke();
        host.SetPickDisabled(false);
    }
}
