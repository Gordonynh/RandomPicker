using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.VisualTree;
using ClassIsland.Core.Abstractions.Controls;
using ClassIsland.RandomPicker.Models;
using ClassIsland.RandomPicker.Services;
using ClassIsland.Shared;
using Microsoft.Extensions.DependencyInjection;

namespace ClassIsland.RandomPicker.Views;

/// <summary>
/// 自动化设置控件。全部用代码搭，不写 axaml。
/// </summary>
/// <remarks>
/// 插件只引用了 FluentAvalonia（没有 Avalonia.Themes.Fluent），而本仓库的设置页是
/// 用 <c>AvaloniaXamlLoader.Load</c> 运行时加载 axaml 的。给这三个小面板再加 axaml
/// 会引入一套独立的资源解析路径，反而容易在插件的 PluginLoadContext 里找不到模板。
/// 用纯代码建控件最稳：TextBox / ComboBox / CheckBox 都走宿主已有的主题。
/// <para/>
/// 设置对象由宿主在控件挂到可视树<b>之前</b>注入，所以绑定放在
/// <see cref="Visual.OnAttachedToVisualTree"/> 里做，构造函数里读 Settings 会是 null。
/// </remarks>
internal static class PickerControlHelper
{
    internal static StackPanel Row(string label, Control input) => new()
    {
        Orientation = Orientation.Horizontal,
        Spacing = 8,
        Margin = new Thickness(0, 2),
        Children =
        {
            new TextBlock
            {
                Text = label,
                MinWidth = 96,
                VerticalAlignment = VerticalAlignment.Center
            },
            input
        }
    };

    internal static StackPanel Panel(params Control[] rows)
    {
        var panel = new StackPanel { Spacing = 6, Margin = new Thickness(4) };
        foreach (var row in rows)
        {
            panel.Children.Add(row);
        }

        return panel;
    }

    internal static TextBox TextBox(string watermark, int minWidth = 200) => new()
    {
        Watermark = watermark,
        MinWidth = minWidth
    };

    internal static ComboBox Combo(string[] items, int minWidth = 160) => new()
    {
        ItemsSource = items,
        MinWidth = minWidth,
        SelectedIndex = 0
    };

    /// <summary>
    /// 填一份动态档案下拉：档案会增减改名，选项不能写死在代码里。
    /// <paramref name="anyLabel"/> 是第一项的文案（「当前档案」/「任意档案」），
    /// 选中它时写回空字符串，表示不指定。
    /// </summary>
    internal static void BindProfile(ComboBox combo, string anyLabel, string? selected,
        Action<string> changed)
    {
        var items = new List<string> { anyLabel };
        var host = IAppHost.Host?.Services.GetService<PickerHostService>();
        if (host is not null)
        {
            foreach (var profile in host.Profiles)
            {
                items.Add(profile.Name);
            }
        }

        // 配置里写了已经不存在的档案名时也要留一项，免得用户一打开就被动改掉。
        if (!string.IsNullOrWhiteSpace(selected) &&
            items.FindIndex(x => string.Equals(x, selected, StringComparison.OrdinalIgnoreCase)) < 0)
        {
            items.Add(selected);
        }

        combo.ItemsSource = items;
        combo.SelectedIndex = string.IsNullOrWhiteSpace(selected)
            ? 0
            : Math.Max(0, items.FindIndex(x =>
                string.Equals(x, selected, StringComparison.OrdinalIgnoreCase)));
        combo.SelectionChanged += (_, _) =>
            changed(combo.SelectedIndex <= 0
                ? string.Empty
                : combo.Items[combo.SelectedIndex]?.ToString() ?? string.Empty);
    }
}

/// <summary>「当抽中指定名字时」触发器的设置。</summary>
public sealed class PickerTriggerSettingsControl : TriggerSettingsControlBase<PickerNameMatchSettings>
{
    private readonly TextBox _name = PickerControlHelper.TextBox("例如：张三,李四（也可用顿号或换行）", 240);
    private readonly ComboBox _mode = PickerControlHelper.Combo(["完全相等", "包含这段文字"]);
    private bool _bound;

    public PickerTriggerSettingsControl()
    {
        Content = PickerControlHelper.Panel(
            PickerControlHelper.Row("抽中这些人", _name),
            PickerControlHelper.Row("匹配方式", _mode));
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_bound)
        {
            return;
        }

        var settings = Settings;
        if (settings is null)
        {
            return;
        }

        _bound = true;
        _name.Text = settings.Name ?? string.Empty;
        _mode.SelectedIndex = settings.MatchMode == "contains" ? 1 : 0;
        _name.TextChanged += (_, _) => settings.Name = _name.Text ?? string.Empty;
        _mode.SelectionChanged += (_, _) =>
            settings.MatchMode = _mode.SelectedIndex == 1 ? "contains" : "exact";
    }
}

/// <summary>档案类触发器的设置：挑一份档案，留空表示不限定。</summary>
public sealed class PickerRosterSettingsControl : TriggerSettingsControlBase<PickerRosterMatchSettings>
{
    private readonly ComboBox _profile = PickerControlHelper.Combo([], 200);
    private bool _bound;

    public PickerRosterSettingsControl() =>
        Content = PickerControlHelper.Panel(
            PickerControlHelper.Row("名单档案", _profile));

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_bound)
        {
            return;
        }

        var settings = Settings;
        if (settings is null)
        {
            return;
        }

        _bound = true;
        PickerControlHelper.BindProfile(_profile, "（任意档案）", settings.RosterProfile,
            value => settings.RosterProfile = value);
    }
}

/// <summary>「朗读内容包含指定文字时」触发器的设置。</summary>
public sealed class PickerSpeechTextSettingsControl : TriggerSettingsControlBase<PickerNameMatchSettings>
{
    private readonly TextBox _text = PickerControlHelper.TextBox("例如：张三、请上台", 240);
    private readonly ComboBox _mode = PickerControlHelper.Combo(["包含这段文字", "完全相等"]);
    private bool _bound;

    public PickerSpeechTextSettingsControl()
    {
        Content = PickerControlHelper.Panel(
            PickerControlHelper.Row("朗读内容", _text),
            PickerControlHelper.Row("匹配方式", _mode));
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_bound)
        {
            return;
        }

        var settings = Settings;
        if (settings is null)
        {
            return;
        }

        _bound = true;
        _text.Text = settings.Name ?? string.Empty;
        _mode.SelectedIndex = settings.MatchMode == "contains" ? 0 : 1;
        _text.TextChanged += (_, _) => settings.Name = _text.Text ?? string.Empty;
        _mode.SelectionChanged += (_, _) =>
            settings.MatchMode = _mode.SelectedIndex == 0 ? "contains" : "exact";
    }
}

/// <summary>「朗读一段文字」行动的设置：文字、语音、语速、音量。</summary>
public sealed class PickerSpeechActionSettingsControl : ActionSettingsControlBase<PickerSpeechActionSettings>
{
    private readonly TextBox _text = PickerControlHelper.TextBox("例如：张三，请上台", 260);
    private readonly ComboBox _voice = PickerControlHelper.Combo([], 200);
    private readonly TextBox _rate = PickerControlHelper.TextBox("0 = 跟随设置（-10~10）", 150);
    private readonly TextBox _volume = PickerControlHelper.TextBox("0 = 跟随设置（1~100）", 150);
    private bool _bound;

    public PickerSpeechActionSettingsControl()
    {
        Content = PickerControlHelper.Panel(
            PickerControlHelper.Row("朗读文字", _text),
            PickerControlHelper.Row("语音", _voice),
            PickerControlHelper.Row("语速", _rate),
            PickerControlHelper.Row("音量", _volume));
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_bound)
        {
            return;
        }

        var settings = Settings;
        if (settings is null)
        {
            return;
        }

        _bound = true;
        _text.Text = settings.Text ?? string.Empty;

        // 语音列表来自系统，不能写死；配置里写过的语音即使已被删除也留一项，
        // 免得用户一打开控件就被悄悄改掉设置。
        var items = new List<string> { "（跟随设置）" };
        var host = IAppHost.Host?.Services.GetService<PickerHostService>();
        if (host is not null)
        {
            items.AddRange(host.Speech.GetVoiceNames());
        }
        if (!string.IsNullOrWhiteSpace(settings.Voice) &&
            items.FindIndex(x => string.Equals(x, settings.Voice, StringComparison.OrdinalIgnoreCase)) < 0)
        {
            items.Add(settings.Voice);
        }
        _voice.ItemsSource = items;
        _voice.SelectedIndex = string.IsNullOrWhiteSpace(settings.Voice)
            ? 0
            : Math.Max(0, items.FindIndex(x =>
                string.Equals(x, settings.Voice, StringComparison.OrdinalIgnoreCase)));

        _rate.Text = settings.Rate == 0 ? string.Empty : settings.Rate.ToString();
        _volume.Text = settings.Volume <= 0 ? string.Empty : settings.Volume.ToString();

        _text.TextChanged += (_, _) => settings.Text = _text.Text ?? string.Empty;
        _voice.SelectionChanged += (_, _) =>
            settings.Voice = _voice.SelectedIndex <= 0
                ? string.Empty
                : _voice.Items[_voice.SelectedIndex]?.ToString() ?? string.Empty;
        _rate.TextChanged += (_, _) =>
            settings.Rate = int.TryParse(_rate.Text, out var r)
                ? Math.Clamp(r, -10, 10)
                : 0;
        _volume.TextChanged += (_, _) =>
            settings.Volume = int.TryParse(_volume.Text, out var v)
                ? Math.Clamp(v, 0, 100)
                : 0;
    }
}

/// <summary>行动共用的设置：人数、名单、档案、显示开关。</summary>
public sealed class PickerActionSettingsControl : ActionSettingsControlBase<PickerActionSettings>
{
    private readonly TextBox _count = PickerControlHelper.TextBox("1", 90);
    private readonly ComboBox _roster = PickerControlHelper.Combo(["跟随设置", "主名单", "文字名单"]);
    private readonly ComboBox _profile = PickerControlHelper.Combo([], 180);
    private readonly ComboBox _reveal = PickerControlHelper.Combo(["显示中央大字", "不显示中央大字"]);
    private readonly ComboBox _notify = PickerControlHelper.Combo(["发送提醒", "不发送提醒"]);
    private bool _bound;

    public PickerActionSettingsControl()
    {
        Content = PickerControlHelper.Panel(
            PickerControlHelper.Row("抽取人数", _count),
            PickerControlHelper.Row("用哪份名单", _roster),
            PickerControlHelper.Row("名单档案", _profile),
            PickerControlHelper.Row("抽中之后", _reveal),
            PickerControlHelper.Row("主界面提醒", _notify));
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_bound)
        {
            return;
        }

        var settings = Settings;
        if (settings is null)
        {
            return;
        }

        _bound = true;
        _count.Text = Math.Max(1, settings.Count).ToString();
        _roster.SelectedIndex = settings.Roster switch
        {
            "main" => 1,
            "text" => 2,
            _ => 0
        };
        PickerControlHelper.BindProfile(_profile, "（当前档案）", settings.RosterProfile,
            value => settings.RosterProfile = value);
        _reveal.SelectedIndex = settings.ShowCenterReveal ? 0 : 1;
        _notify.SelectedIndex = settings.ShowNotification ? 0 : 1;

        _count.TextChanged += (_, _) =>
            settings.Count = int.TryParse(_count.Text, out var n) && n > 0 ? n : 1;
        _roster.SelectionChanged += (_, _) => settings.Roster = _roster.SelectedIndex switch
        {
            1 => "main",
            2 => "text",
            _ => "default"
        };
        _reveal.SelectionChanged += (_, _) => settings.ShowCenterReveal = _reveal.SelectedIndex != 1;
        _notify.SelectionChanged += (_, _) => settings.ShowNotification = _notify.SelectedIndex != 1;
    }
}

/// <summary>规则设置：名字、抽选方式、本轮剩余人数上限。</summary>
public sealed class PickerRuleSettingsControl : RuleSettingsControlBase<PickerRuleSettings>
{
    private readonly TextBox _name = PickerControlHelper.TextBox("例如：张三（多个用逗号分隔）", 220);
    private readonly ComboBox _mode = PickerControlHelper.Combo(["完全相等", "包含这段文字"]);
    private readonly ComboBox _source = PickerControlHelper.Combo(
        ["任意", "名单抽人", "文字名单", "拍照抽人", "一次抽多人", "只抽一人"]);
    private readonly TextBox _remaining = PickerControlHelper.TextBox("0 = 不限制", 120);
    private readonly ComboBox _profile = PickerControlHelper.Combo([], 180);
    private readonly TextBox _profileCount = PickerControlHelper.TextBox("0 = 不判断", 120);
    private readonly TextBox _offset = PickerControlHelper.TextBox("0 = 只要挪过就算偏离", 140);
    private readonly TextBox _speechText = PickerControlHelper.TextBox("例如：张三（包含匹配）", 180);
    private bool _bound;

    public PickerRuleSettingsControl()
    {
        Content = PickerControlHelper.Panel(
            PickerControlHelper.Row("名字", _name),
            PickerControlHelper.Row("名字匹配", _mode),
            PickerControlHelper.Row("抽选方式", _source),
            PickerControlHelper.Row("剩余人数上限", _remaining),
            PickerControlHelper.Row("名单档案", _profile),
            PickerControlHelper.Row("档案数量达到", _profileCount),
            PickerControlHelper.Row("位置偏离像素", _offset),
            PickerControlHelper.Row("朗读内容包含", _speechText));
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_bound)
        {
            return;
        }

        var settings = Settings;
        if (settings is null)
        {
            return;
        }

        _bound = true;
        _name.Text = settings.Name ?? string.Empty;
        _mode.SelectedIndex = settings.MatchMode == "contains" ? 1 : 0;
        _source.SelectedIndex = settings.Source switch
        {
            "roster" => 1,
            "text" => 2,
            "photo" => 3,
            "multi" => 4,
            "single" => 5,
            _ => 0
        };
        _remaining.Text = Math.Max(0, settings.MaxRemaining).ToString();
        PickerControlHelper.BindProfile(_profile, "（不指定档案）", settings.RosterProfile,
            value => settings.RosterProfile = value);
        _profileCount.Text = Math.Max(0, settings.MinProfileCount).ToString();
        _offset.Text = Math.Max(0, settings.MaxOffset).ToString();
        _speechText.Text = settings.SpeechText ?? string.Empty;

        _name.TextChanged += (_, _) => settings.Name = _name.Text ?? string.Empty;
        _mode.SelectionChanged += (_, _) =>
            settings.MatchMode = _mode.SelectedIndex == 1 ? "contains" : "exact";
        _source.SelectionChanged += (_, _) => settings.Source = _source.SelectedIndex switch
        {
            1 => "roster",
            2 => "text",
            3 => "photo",
            4 => "multi",
            5 => "single",
            _ => "any"
        };
        _remaining.TextChanged += (_, _) =>
            settings.MaxRemaining = int.TryParse(_remaining.Text, out var n) && n > 0 ? n : 0;
        _profileCount.TextChanged += (_, _) =>
            settings.MinProfileCount = int.TryParse(_profileCount.Text, out var n) && n > 0 ? n : 0;
        _offset.TextChanged += (_, _) =>
            settings.MaxOffset = int.TryParse(_offset.Text, out var o) && o > 0 ? o : 0;
        _speechText.TextChanged += (_, _) => settings.SpeechText = _speechText.Text ?? string.Empty;
    }
}
