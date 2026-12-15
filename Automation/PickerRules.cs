using System;
using ClassIsland.Core.Extensions.Registry;
using ClassIsland.RandomPicker.Models;
using ClassIsland.RandomPicker.Services;
using ClassIsland.RandomPicker.Views;
using ClassIsland.Shared;
using Microsoft.Extensions.DependencyInjection;

namespace ClassIsland.RandomPicker.Automation;

/// <summary>
/// 抽选类「规则」。规则是规则集里的一个条件：触发器发生时，宿主逐条问这些规则是否为真，
/// 全部满足才执行行动组。插件注册规则之后，用户就能在自动化里搭自己的规则集了。
/// </summary>
/// <remarks>
/// <c>onHandle</c> 是静态委托，注册发生在 DI 容器还没建好的 <c>Initialize</c> 阶段，
/// 所以这里不构造函数注入，而是每次求值时从 <see cref="IAppHost.Host"/> 取单例——
/// 和插件设置页取 <c>PickerHostService</c> 是同一套路子。
/// </remarks>
public static class PickerRules
{
    public const string LastNameId = "gordon.randompicker.rule.lastName";
    public const string LastSourceId = "gordon.randompicker.rule.lastSource";
    public const string RemainingId = "gordon.randompicker.rule.remaining";
    public const string PositionOffsetId = "gordon.randompicker.rule.positionOffset";
    public const string CurrentProfileId = "gordon.randompicker.rule.currentProfile";
    public const string LastProfileId = "gordon.randompicker.rule.lastProfile";
    public const string ProfileNamesId = "gordon.randompicker.rule.profileNameCount";
    public const string ProfileCountId = "gordon.randompicker.rule.profileCount";
    public const string CurrentProfileNamesId = "gordon.randompicker.rule.currentProfileNames";
    public const string SpeechEnabledId = "gordon.randompicker.rule.speechEnabled";
    public const string SpeechBusyId = "gordon.randompicker.rule.speechBusy";
    public const string SpeechTextId = "gordon.randompicker.rule.speechText";

    /// <summary>最近抽中的人是（可填多个名字）。</summary>
    public static bool LastName(object? settings)
    {
        var s = settings as PickerRuleSettings;
        var last = CurrentEvents()?.LastPick;
        if (s is null || last is null)
        {
            return false;
        }

        return PickerMatch.AnyName(last.Names, s.Name, s.MatchMode, 1);
    }

    /// <summary>最近一次抽选方式是（任意 / 名单 / 文字名单 / 拍照 / 多人）。</summary>
    public static bool LastSource(object? settings)
    {
        var s = settings as PickerRuleSettings;
        var last = CurrentEvents()?.LastPick;
        if (s is null || last is null)
        {
            return false;
        }

        return PickerMatch.MatchesSource(last, s.Source);
    }

    /// <summary>本轮剩余人数不超过设定值。设成 0 表示不限制。</summary>
    public static bool Remaining(object? settings)
    {
        var s = settings as PickerRuleSettings;
        if (s is null || s.MaxRemaining <= 0)
        {
            return false;
        }

        var host = CurrentHost();
        if (host is null)
        {
            return false;
        }

        // 「不重复」模式才有轮次概念；其它模式返回名单总人数。
        return host.RemainingInRound <= s.MaxRemaining;
    }

    /// <summary>悬浮窗偏离默认位置超过设定像素。设置成 0 表示只要挪动过就算偏离。</summary>
    public static bool PositionOffset(object? settings)
    {
        var s = settings as PickerRuleSettings;
        var host = CurrentHost();
        if (s is null || host is null)
        {
            return false;
        }

        var offset = host.PositionOffsetFromDefault;
        if (offset <= 0)
        {
            return false;
        }

        return offset >= Math.Max(1, s.MaxOffset);
    }

    /// <summary>当前档案是不是指定那一份。</summary>
    public static bool CurrentProfile(object? settings)
    {
        var s = settings as PickerRuleSettings;
        var host = CurrentHost();
        return s is not null && host is not null && host.IsCurrentProfile(s.RosterProfile);
    }

    /// <summary>最近一次抽选是不是来自指定档案。拍照抽人不带档案，返回 false。</summary>
    public static bool LastProfile(object? settings)
    {
        var s = settings as PickerRuleSettings;
        var host = CurrentHost();
        return s is not null && host is not null &&
               !string.IsNullOrWhiteSpace(s.RosterProfile) &&
               host.LastPickFromProfile(s.RosterProfile);
    }

    /// <summary>指定档案里的名字数不超过门槛（0 = 不限制）。按文件实时数人头。</summary>
    public static bool ProfileNames(object? settings)
    {
        var s = settings as PickerRuleSettings;
        var host = CurrentHost();
        if (s is null || host is null || s.MaxRemaining <= 0 ||
            string.IsNullOrWhiteSpace(s.RosterProfile))
        {
            return false;
        }

        return host.CountNamesInProfile(s.RosterProfile) <= s.MaxRemaining;
    }

    /// <summary>档案数量不少于门槛。</summary>
    public static bool ProfileCount(object? settings)
    {
        var s = settings as PickerRuleSettings;
        var host = CurrentHost();
        return s is not null && host is not null &&
               s.MinProfileCount > 0 && host.ProfileCount >= s.MinProfileCount;
    }

    /// <summary>当前档案里的名字数不超过门槛（0 = 不限制）。</summary>
    public static bool CurrentProfileNames(object? settings)
    {
        var s = settings as PickerRuleSettings;
        var host = CurrentHost();
        return s is not null && host is not null && s.MaxRemaining > 0 &&
               (host.Roster?.Names.Count ?? 0) <= s.MaxRemaining;
    }

    /// <summary>「名单抽中后朗读名字」总开关是不是开着。</summary>
    public static bool SpeechEnabled(object? settings)
    {
        var host = CurrentHost();
        return settings is PickerRuleSettings && host is not null && host.Settings.EnableSpeechOnPick;
    }

    /// <summary>此刻是否正在朗读（试听、行动朗读也算）。</summary>
    public static bool SpeechBusy(object? settings)
    {
        var host = CurrentHost();
        return settings is PickerRuleSettings && host is not null && host.Speech.IsSpeaking;
    }

    /// <summary>最近一次朗读的文本里是否包含指定关键词。空关键词视为不成立。</summary>
    public static bool SpeechText(object? settings)
    {
        var s = settings as PickerRuleSettings;
        var host = CurrentHost();
        return s is not null && host is not null &&
               !string.IsNullOrWhiteSpace(s.SpeechText) &&
               PickerMatch.AnyName(new[] { host.Speech.LastSpeechText },
                   s.SpeechText, "contains", 1);
    }

    /// <summary>把全部规则注册进宿主的规则表。</summary>
    public static void Register(IServiceCollection services)
    {
        services.AddRule<PickerRuleSettings, PickerRuleSettingsControl>(
            LastNameId, "最近抽中的人是", "\uE8A5", LastName);
        services.AddRule<PickerRuleSettings, PickerRuleSettingsControl>(
            LastSourceId, "最近一次抽选方式是", "\uE8A5", LastSource);
        services.AddRule<PickerRuleSettings, PickerRuleSettingsControl>(
            RemainingId, "本轮剩余人数不超过", "\uE8A5", Remaining);
        services.AddRule<PickerRuleSettings, PickerRuleSettingsControl>(
            PositionOffsetId, "悬浮窗偏离默认位置", "\uE8A5", PositionOffset);
        services.AddRule<PickerRuleSettings, PickerRuleSettingsControl>(
            CurrentProfileId, "当前档案是", "\uE8A5", CurrentProfile);
        services.AddRule<PickerRuleSettings, PickerRuleSettingsControl>(
            LastProfileId, "最近一次抽选来自指定档案", "\uE8A5", LastProfile);
        services.AddRule<PickerRuleSettings, PickerRuleSettingsControl>(
            ProfileNamesId, "指定档案剩余人数不超过", "\uE8A5", ProfileNames);
        services.AddRule<PickerRuleSettings, PickerRuleSettingsControl>(
            ProfileCountId, "档案数量达到", "\uE8A5", ProfileCount);
        services.AddRule<PickerRuleSettings, PickerRuleSettingsControl>(
            CurrentProfileNamesId, "当前档案人数不超过", "\uE8A5", CurrentProfileNames);
        services.AddRule<PickerRuleSettings, PickerRuleSettingsControl>(
            SpeechEnabledId, "抽中后朗读已开启", "\uE8A5", SpeechEnabled);
        services.AddRule<PickerRuleSettings, PickerRuleSettingsControl>(
            SpeechBusyId, "正在朗读", "\uE8A5", SpeechBusy);
        services.AddRule<PickerRuleSettings, PickerRuleSettingsControl>(
            SpeechTextId, "最近朗读内容包含", "\uE8A5", SpeechText);
    }

    private static PickerEventService? CurrentEvents() =>
        IAppHost.Host?.Services.GetService<PickerEventService>();

    private static PickerHostService? CurrentHost() =>
        IAppHost.Host?.Services.GetService<PickerHostService>();
}
