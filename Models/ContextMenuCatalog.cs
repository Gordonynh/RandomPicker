using System.Collections.Generic;
using System.Linq;

namespace ClassIsland.RandomPicker.Models;

/// <summary>
/// 右键菜单某一项的用户配置。<see cref="Key"/> 是稳定标识，
/// 和显示文字、在菜单里的位置都无关，改名/改顺序不会让已保存的配置失效。
/// </summary>
public sealed class ContextMenuItemConfig
{
    public string Key { get; set; } = string.Empty;

    /// <summary>false 表示这一项不在右键菜单里显示。</summary>
    public bool Visible { get; set; } = true;
}

/// <summary>菜单项的静态信息：稳定 key、设置页里显示的文字、所属分组。</summary>
/// <remarks>分组只用来决定分隔线插在哪：相邻两项分组不同就插一条。</remarks>
public sealed record ContextMenuItemMeta(string Key, string Label, string Group);

/// <summary>
/// 右键菜单项的目录：默认顺序、显示名、分组，以及旧配置的补齐逻辑。
/// </summary>
/// <remarks>
/// 配置文件里只存 key + 可见性；显示文字和构建逻辑分别留给设置页和悬浮窗，
/// 这样改文案不用迁移用户配置。新版本加了菜单项时，<see cref="Normalize"/>
/// 会把它按默认顺序补到末尾并默认显示，老配置一个字都不用改。
/// </remarks>
public static class ContextMenuCatalog
{
    public const string GroupPick = "pick";
    public const string GroupRoster = "roster";
    public const string GroupAppearance = "appearance";
    public const string GroupPosition = "position";
    public const string GroupHide = "hide";

    /// <summary>全部可配置项，数组顺序就是默认顺序。</summary>
    public static readonly IReadOnlyList<ContextMenuItemMeta> Items = new[]
    {
        new ContextMenuItemMeta("mode-random", "随机抽选", GroupPick),
        new ContextMenuItemMeta("mode-norepeat", "本轮内不重复", GroupPick),
        new ContextMenuItemMeta("mode-group", "小组抽选", GroupPick),
        new ContextMenuItemMeta("mode-photo", "拍照抽人", GroupPick),
        new ContextMenuItemMeta("mode-mixed", "混合抽人", GroupPick),
        new ContextMenuItemMeta("photo-region", "局部拍照抽人（框选）", GroupPick),
        new ContextMenuItemMeta("photo-count", "拍照一次抽几人", GroupPick),
        new ContextMenuItemMeta("new-round", "开始新一轮", GroupPick),
        new ContextMenuItemMeta("open-roster", "打开当前名单", GroupRoster),
        new ContextMenuItemMeta("open-history", "打开抽选记录", GroupRoster),
        new ContextMenuItemMeta("reload-roster", "重新载入名单", GroupRoster),
        new ContextMenuItemMeta("switch-roster", "切换名单", GroupRoster),
        new ContextMenuItemMeta("window-size", "悬浮窗大小", GroupAppearance),
        new ContextMenuItemMeta("animation", "抽选动画", GroupAppearance),
        new ContextMenuItemMeta("after-pick", "抽中之后", GroupAppearance),
        new ContextMenuItemMeta("set-default-pos", "把当前位置设为默认", GroupPosition),
        new ContextMenuItemMeta("restore-pos", "还原到默认位置", GroupPosition),
        new ContextMenuItemMeta("hide", "隐藏悬浮窗", GroupHide)
    };

    private static readonly HashSet<string> Known = Items.Select(x => x.Key).ToHashSet();

    /// <summary>一份完整的默认配置：全部显示、默认顺序。</summary>
    public static List<ContextMenuItemConfig> DefaultConfigs() => Items
        .Select(x => new ContextMenuItemConfig { Key = x.Key, Visible = true })
        .ToList();

    /// <summary>
    /// 把存下来的配置整理成可安全使用的列表：丢掉未知 key 和重复项，
    /// 缺失的 key 按默认顺序、默认显示补到末尾。
    /// </summary>
    public static List<ContextMenuItemConfig> Normalize(IEnumerable<ContextMenuItemConfig>? source)
    {
        var result = new List<ContextMenuItemConfig>();
        var seen = new HashSet<string>(System.StringComparer.Ordinal);

        if (source is not null)
        {
            foreach (var item in source)
            {
                if (item is null || string.IsNullOrEmpty(item.Key) ||
                    !Known.Contains(item.Key) || !seen.Add(item.Key))
                {
                    continue;
                }

                result.Add(new ContextMenuItemConfig { Key = item.Key, Visible = item.Visible });
            }
        }

        foreach (var meta in Items)
        {
            if (seen.Add(meta.Key))
            {
                result.Add(new ContextMenuItemConfig { Key = meta.Key, Visible = true });
            }
        }

        return result;
    }

    /// <summary>取某个 key 的显示名，找不到就返回 key 本身。</summary>
    public static string Label(string key) =>
        Items.FirstOrDefault(x => x.Key == key)?.Label ?? key;

    /// <summary>取某个 key 的静态信息；未知 key 返回 null。</summary>
    public static ContextMenuItemMeta? Meta(string key) =>
        Items.FirstOrDefault(x => x.Key == key);
}
