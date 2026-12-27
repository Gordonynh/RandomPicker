using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
#if !STANDALONE
using ClassIsland.Shared.Enums;
#endif

namespace ClassIsland.RandomPicker.Models;

/// <summary>
/// 一份名单的档案信息：界面显示名 + 插件配置目录里的实际文件名。
/// </summary>
/// <remarks>
/// 改名只改 <see cref="Name"/>，<see cref="FileName"/> 保持不变——
/// 这样已经存好的抽选记录、快捷方式和自动化配置不会因为一次改名而失效。
/// </remarks>
public sealed class RosterProfile
{
    /// <summary>界面上显示的档案名，可随时改。</summary>
    public string Name { get; set; } = "名单 1";

    /// <summary>插件配置目录下的名单文件名（不含路径）。</summary>
    public string FileName { get; set; } = "名单.txt";
}

/// <summary>
/// 抽选模式。
/// </summary>
public enum PickMode
{
    /// <summary>每次都从全部名单里抽；上一个人不会连着被抽到，最近抽过的几个人降权。</summary>
    Random,

    /// <summary>抽到的人本轮不再出现，抽完一轮自动重新开始。</summary>
    NoRepeat,

    /// <summary>
    /// 用摄像头拍一张班级合影，从检测到的人里随机挑一个，裁出他的人像。
    /// </summary>
    /// <remarks>
    /// 和名单无关——抽的是照片里的人，不是名字。检测不到人脸时会退回按名单抽。
    /// </remarks>
    Photo,

    /// <summary>
    /// 把当前名单按每组人数切成若干组，抽中一组后显示组名和组员。
    /// </summary>
    /// <remarks>小组有自己独立的轮次记录，和按人抽的「本轮已抽」互不干扰。</remarks>
    Group,

    /// <summary>
    /// 混合抽人：每一抽按设定概率随机决定走「拍照抽人」还是「名单抽人」。
    /// </summary>
    /// <remarks>
    /// 和拍照模式里的「混入文字抽选」不是一回事——那个是拍照模式内部偶尔改抽名字，
    /// 这里是整条抽选路线二选一。混合模式自身已经是一次随机，不再叠加文字概率。
    /// 枚举值加在末尾，老配置文件里存的字符串不受影响。
    /// </remarks>
    Mixed
}

/// <summary>
/// 悬浮窗尺寸档位。
/// </summary>
public enum PickerSize
{
    Small,
    Medium,
    Large
}

/// <summary>
/// 抽选动画样式。
/// </summary>
/// <remarks>
/// 动画只是「表演」：抽中的结果在点击的那一刻就已经定好了，
/// 所以换任何样式都不会改变抽中概率，也不会影响「本轮已抽」的记账。
/// </remarks>
public enum RevealAnimationStyle
{
    /// <summary>不播动画：抽完直接出结果（一直以来的行为，也是默认值）。</summary>
    None,

    /// <summary>中央大字原地快速换名字，线性减速，最后定格在中选者上。</summary>
    Scroll,

    /// <summary>一排名字方块横向滚过，指针停在中间那一个上面，像 CSGO 开箱。</summary>
    Csgo,

    /// <summary>若干格子逐格抽字，一个字一个字地定下来，像老虎机。</summary>
    Slot,

    /// <summary>转盘转到两个扇区的边界上，再滑进中选的那一格，像拼多多的现金转盘。</summary>
    Wheel
}

/// <summary>
/// 插件设置。存在插件配置目录下的 <c>settings.json</c>。
/// </summary>
public class PickerSettings
{
    public PickMode Mode { get; set; } = PickMode.NoRepeat;

    /// <summary>
    /// 自动化设置的抽选限制："none" / "photo" / "roster"。
    /// 非 none 时所有入口（悬浮窗 / URL / HTTP / 自动化）都只能用那一种方式抽，
    /// 由「还原到行动触发前的抽人模式」行动解除。
    /// </summary>
    public string PickRestriction { get; set; } = "none";

    /// <summary>
    /// 设置限制之前的模式，用于「还原到行动触发前的抽人模式」。
    /// -1 表示没有保存过；用 int 存而不是可空枚举，避免老配置反序列化出问题。
    /// </summary>
    public int ModeBeforeRestriction { get; set; } = -1;

    /// <summary>是否禁用随机抽人（禁用后所有入口都不抽，仍可显示 / 隐藏悬浮窗）。</summary>
    public bool PickDisabled { get; set; }

    public PickerSize Size { get; set; } = PickerSize.Medium;

    /// <summary>是否在屏幕中央弹出大字。</summary>
    public bool ShowCenterReveal { get; set; } = true;

    /// <summary>是否同时调用 ClassIsland 的提醒弹窗。</summary>
    public bool ShowNotification { get; set; } = true;

    /// <summary>中央大字停留秒数。</summary>
    public double RevealSeconds { get; set; } = 2.5;

    /// <summary>悬浮窗位置（物理像素）。int.MinValue 表示还没摆过，用默认位置。</summary>
    public int WindowX { get; set; } = int.MinValue;

    /// <summary>悬浮窗位置的纵坐标（物理像素）。没摆过时同 <see cref="WindowX"/>。</summary>
    public int WindowY { get; set; } = int.MinValue;

    /// <summary>
    /// 记下 <see cref="WindowX"/>/<see cref="WindowY"/> 时那块屏幕的宽度（物理像素）。
    /// 下次启动时所有屏幕的尺寸都对不上，说明分辨率变过，坐标作废、回默认位置。
    /// int.MinValue 表示旧配置没记过，按「没变过」处理。
    /// </summary>
    public int WindowScreenWidth { get; set; } = int.MinValue;

    /// <summary>记下位置时那块屏幕的高度（物理像素）。判定规则见 <see cref="WindowScreenWidth"/>。</summary>
    public int WindowScreenHeight { get; set; } = int.MinValue;

    /// <summary>「不重复」模式下本轮已经抽到过的人。</summary>
    public List<string> DrawnThisRound
    {
        // 直接把底层列表交出去，调用方（抽选逻辑）需要就地增删。
        get => _drawnThisRound;
        // 喵~防御：配置文件被手改成 "DrawnThisRound": null 时，反序列化会把字段整个盖成 null，
        // 之后每一次 Contains 都会崩在空引用上。这里统一兜底成空列表，
        // 语义上正好是「本轮还没抽过任何人」，是唯一安全的解释。
        set => _drawnThisRound = value ?? new List<string>();
    }

    /// <summary>本轮已抽名单的底层存储，永远不会是 null。</summary>
    private List<string> _drawnThisRound = new();

    /// <summary>
    /// 圆钮下面那行小字是否显示人数（取自 ElofHew 的 #4）。
    /// </summary>
    /// <remarks>
    /// 关掉之后只显示当前抽法（「随机」「不重复」「抽组」），给嫌桌面上数字一直在变碍眼的人用。
    /// 拍照、混合、名单为空这几种提示不受影响。
    /// </remarks>
    public bool ShowPickerCount { get; set; } = true;

    /// <summary>上一次抽到的人。不重复模式开新一轮时用它避开「连着两次抽到同一个人」。</summary>
    public string? LastPicked { get; set; }

    /// <summary>
    /// 最近抽到的几个人，<b>最近的排最前</b>。「随机抽选」（放回）模式按它降权，
    /// 见 <c>RosterService.RecencyFactor</c>。长度封顶 <c>RosterService.RecencyMemory</c>。
    /// </summary>
    /// <remarks>做法取自 ElofHew 的 #4。</remarks>
    public List<string> RecentPicks
    {
        get => _recentPicks;
        // 和 DrawnThisRound 一样：配置被手改成 null 时兜底成空列表。
        set => _recentPicks = value ?? new List<string>();
    }

    private List<string> _recentPicks = new();

    #region 多份名单 / 小组抽选

    /// <summary>
    /// 名单档案列表。新装默认只有一份（原来的 <c>名单.txt</c>），按需添加。
    /// </summary>
    public List<RosterProfile> RosterProfiles { get; set; } = new() { new RosterProfile() };

    /// <summary>
    /// 当前用第几份名单，是 <see cref="RosterProfiles"/> 里的 1 基序号。
    /// 老配置的 1~5 原样保留；启动时会按实际档案数收敛。
    /// </summary>
    public int ActiveRosterIndex { get; set; } = 1;

    /// <summary>小组抽选时每组几个人。</summary>
    public int GroupSize { get; set; } = 4;

    /// <summary>小组抽选本轮已经抽到过的组号。和按人抽的 <see cref="DrawnThisRound"/> 分开记。</summary>
    public List<int> DrawnGroupsThisRound { get; set; } = new();

    /// <summary>上一次抽到的组号，用于新一轮第一抽回避连抽同一组。</summary>
    public int? LastGroupIndex { get; set; }

    #endregion

    #region 悬浮窗 / 权重 / 外部调用

    /// <summary>
    /// 悬浮窗是否被用户藏起来了。
    /// </summary>
    /// <remarks>
    /// 隐藏时除了 <c>Hide()</c>，还必须挂起置顶定时器；恢复走设置页的「显示悬浮窗」开关，
    /// 不再需要重启 ClassIsland。
    /// </remarks>
    public bool HideFloatingWindow { get; set; }

    /// <summary>是否启用名单权重。关掉之后所有名字等概率，名单里写的权重也不生效。</summary>
    public bool EnableNameWeights { get; set; } = true;

    /// <summary>
    /// 每个名字的权重覆盖值。设置页里改的就是这份，优先级高于名单文件里写的 <c>*N</c>。
    /// </summary>
    public Dictionary<string, double> NameWeights { get; set; } = new(StringComparer.Ordinal);

    /// <summary>URL / 自动化动作没指定人数时，一次抽多少人。</summary>
    public int DefaultMultiCount { get; set; } = 3;

    /// <summary>
    /// 外部控制总开关：一键切断 <c>classisland://</c> 链接与本地 HTTP 接口的全部入口
    /// （抽选、悬浮窗显隐、状态与记录查询）。<b>默认开</b>，保持升级前行为。
    /// <para/>
    /// 即使总开关打开，两种入口仍各自受 <see cref="EnableUriPick"/> / <see cref="EnableHttpApi"/> 控制。
    /// </summary>
    public bool EnableExternalControl { get; set; } = true;

    /// <summary>是否允许通过 <c>classisland://plugins/randompicker/...</c> 触发抽选（含显隐路由）。</summary>
    public bool EnableUriPick { get; set; } = true;

    /// <summary>
    /// 是否开启本地 HTTP 接口。<b>默认关</b>，且只监听 127.0.0.1。
    /// </summary>
    public bool EnableHttpApi { get; set; }

    /// <summary>本地 HTTP 接口端口。</summary>
    public int HttpApiPort { get; set; } = 17890;

    /// <summary>本地 HTTP 接口的令牌。留空表示不校验；填了之后请求要带 <c>token</c> 参数或 <c>X-Picker-Token</c> 头。</summary>
    public string HttpApiToken { get; set; } = string.Empty;

    /// <summary>是否启用全局快捷键切换悬浮窗显隐。默认开。</summary>
    public bool HotkeyEnabled { get; set; } = true;

    /// <summary>快捷键修饰键（Win32 MOD_* 位掩码）。默认 Ctrl+Alt = 3。</summary>
    public int HotkeyModifiers { get; set; } = 3;

    /// <summary>快捷键虚拟键码（Win32 VK_*）。默认 'R' = 0x52。</summary>
    public int HotkeyVirtualKey { get; set; } = 0x52;

    /// <summary>
    /// 课间禁用抽选。开启后课间（<c>TimeState.Breaking</c>）里
    /// 悬浮窗、URL、HTTP、自动化行动等所有入口都不响应。
    /// </summary>
    public bool DisableDuringBreak { get; set; } = true;

    /// <summary>
    /// 打断上一次点名。开启时新抽选立刻关掉上一条还没播完的中央大字并开始新的点名；
    /// 关闭时上一次点名播完之前，新的抽选请求会被忽略。
    /// </summary>
    public bool InterruptPreviousPick { get; set; } = true;

    /// <summary>
    /// 悬浮窗缩放系数。1 = 原始大小，可调 0.5 ~ 2.0，乘在尺寸档位的直径上。
    /// </summary>
    public double FloatingWindowScale { get; set; } = 1.0;

    #endregion

    #region 悬浮窗外观与位置

    /// <summary>悬浮窗常规不透明度（0.2 ~ 1.0）。</summary>
    public double FloatingWindowOpacity { get; set; } = 1.0;

    /// <summary>闲置一段时间后自动把悬浮窗调暗。</summary>
    public bool IdleDimEnabled { get; set; }

    /// <summary>闲置时的不透明度（0.1 ~ 1.0）。鼠标移入或抽人时立刻恢复常规透明度。</summary>
    public double IdleOpacity { get; set; } = 0.35;

    /// <summary>闲置判定秒数（0 ~ 3600）。填 0 表示关闭闲置判定：不变淡，也不触发「闲置后还原位置」。</summary>
    public int IdleDelaySeconds { get; set; } = 10;

    /// <summary>默认位置的 X 坐标。<see cref="int.MinValue"/> 表示还没设置过。</summary>
    public int DefaultWindowX { get; set; } = int.MinValue;

    /// <summary>默认位置的 Y 坐标。<see cref="int.MinValue"/> 表示还没设置过。</summary>
    public int DefaultWindowY { get; set; } = int.MinValue;

    /// <summary>下课时（进入课间）自动把悬浮窗还原到默认位置。</summary>
    public bool AutoRestoreOnBreak { get; set; }

    /// <summary>闲置判定触发时，顺便把悬浮窗还原到默认位置。</summary>
    public bool AutoRestoreOnIdle { get; set; }

    /// <summary>每天定时还原的时刻，逗号分隔的 HH:mm，例如「12:00,17:30」。留空 = 不启用。</summary>
    public string AutoRestoreTimes { get; set; } = string.Empty;

    /// <summary>默认位置是否已经设置过。</summary>
    [JsonIgnore]
    public bool HasDefaultPosition =>
        DefaultWindowX != int.MinValue && DefaultWindowY != int.MinValue;

    #endregion

    #region 混合抽人 / 一次拍照多人

    /// <summary>
    /// 混合模式下这一抽走「拍照抽人」的概率（0 ~ 100）。其余概率走名单抽人。
    /// </summary>
    /// <remarks>0 = 永远名单，100 = 永远拍照，50 = 各一半。默认 50。</remarks>
    public int MixedPhotoChance { get; set; } = 50;

    /// <summary>
    /// 混合模式抽到「名单」那一侧时，是否按「本轮内不重复」抽。
    /// </summary>
    /// <remarks>
    /// 开着时名单侧沿用不重复轮次（和插件默认的 NoRepeat 手感一致），
    /// 关掉则每次从全部名单里随机抽、只回避上一次。抽完立刻还原，不改用户的日常模式。
    /// </remarks>
    public bool MixedRosterNoRepeat { get; set; } = true;

    /// <summary>
    /// 拍照时一次抽几个人像（1 ~ 12）。
    /// </summary>
    /// <remarks>
    /// 作用于悬浮窗点击、混合模式抽中拍照、以及没在请求里写死人数的自动化行动。
    /// URL 的 <c>?count=</c> / <c>/photomulti</c> 明确写了人数时以 URL 为准。
    /// 超过当场检出的人脸数时按人脸数封顶；拍照保存会为每个抽中者各存一张 B 版特写。
    /// </remarks>
    public int PhotoPickCount { get; set; } = 1;

    #endregion

    #region 抽选记录

    /// <summary>
    /// 是否记录每次抽选（时间、名字、当时的课 / 课间、抽选方式、照片路径）。
    /// </summary>
    /// <remarks>
    /// 只写本机插件配置目录下的 <c>抽选记录.json</c>，纯文本、不上传、不内嵌照片。
    /// 默认开；关掉之后已有的记录保留，随时可以在设置页清空或导出 CSV。
    /// </remarks>
    public bool EnablePickHistory { get; set; } = true;

    /// <summary>最多保留多少条记录（10 ~ 10000）。超出时丢掉最旧的，默认 500。</summary>
    public int MaxPickHistory { get; set; } = 500;

    #endregion

    #region 抽中后朗读名字

    /// <summary>名单抽人抽中后是否自动朗读名字。默认关闭，需要自己打开。</summary>
    public bool EnableSpeechOnPick { get; set; }

    /// <summary>朗读语速，-10 ~ 10，0 为系统默认。</summary>
    public int SpeechRate { get; set; }

    /// <summary>朗读音量，0 ~ 100，默认 100。</summary>
    public int SpeechVolume { get; set; } = 100;

    /// <summary>指定语音名；留空用系统默认语音。</summary>
    public string? SpeechVoiceName { get; set; }

    #endregion

    #region 抽选动画

    /// <summary>抽选动画样式。</summary>
    /// <remarks>
    /// <b>默认不播动画</b>，免得升级之后突然被动画到。
    /// 换成任何样式都不影响公平性——结果在点击那一刻就抽好了，动画只负责演。
    /// </remarks>
    public RevealAnimationStyle AnimationStyle { get; set; } = RevealAnimationStyle.None;

    /// <summary>「滚动名字」样式的动画时长，单位：秒。</summary>
    public double ScrollDurationSeconds { get; set; } = 4.0;

    /// <summary>「CSGO 开箱」样式的动画时长，单位：秒。</summary>
    public double CsgoDurationSeconds { get; set; } = 4.0;

    /// <summary>「老虎机」样式每一格的时长，单位：秒。总时长 = 这个值 × 格数。</summary>
    public double SlotStepSeconds { get; set; } = 1.5;

    /// <summary>「转盘」样式转到边界所用的时长，单位：秒。</summary>
    /// <remarks>滑进扇区的那一下是固定 0.35 秒，不计在这个值里面。</remarks>
    public double WheelDurationSeconds { get; set; } = 6.0;

    /// <summary>
    /// CSGO 动画里各档品质的权重，单位：百分数。
    /// </summary>
    /// <remarks>
    /// 顺序和 <c>ItemRarity</c> 的枚举一致：军规级（蓝）、受限级（紫）、保密级（粉）、
    /// 隐秘级（红）、罕见特殊物品（金）。默认就是 CS:GO 开箱那套经典分布。
    /// <para/>
    /// <b>这套权重只决定方块的颜色，不决定抽到谁。</b>「不影响实际抽取」这一点有单测钉着
    /// （见 <c>ItemRarityTests</c>：把权重全压给金，中选者依然不变）。
    /// 另外这里的默认值和 <c>ItemRarityTable</c> 里的那份必须一致，
    /// 有单测比对，防止改了一处忘了另一处。
    /// </remarks>
    public List<double> RarityWeights { get; set; } = [79.92, 15.98, 3.20, 0.64, 0.26];

    #endregion

    #region 拍照抽人

    /// <summary>用哪个摄像头。空 = 用系统默认的第一个。</summary>
    public string? CameraDeviceId { get; set; }

    /// <summary>上次选中的摄像头名字，只为在设置里显示得好认一点。</summary>
    public string? CameraDeviceName { get; set; }

    /// <summary>
    /// 抽完一次之后，摄像头继续开着多少秒。
    /// </summary>
    /// <remarks>
    /// 打开摄像头要 200 ms ~ 1.5 s，首帧还要再等一会儿；开着的时候每帧只要几十毫秒。
    /// 调大可以让连着抽几乎是瞬时的，代价是这期间摄像头指示灯亮着、摄像头被占着。
    /// <para/>
    /// <b>默认 0，用完立刻关</b>：教室大屏上的 Alesco 班级（看班）也要用同一个摄像头。
    /// 只改默认值，已经存进 settings.json 的值照旧生效。
    /// </remarks>
    public int CameraKeepAliveSeconds { get; set; }

    /// <summary>
    /// 人脸分数阈值。越低找得越多，也越容易把花纹认成脸。
    /// </summary>
    /// <remarks>
    /// 拿一张看台照片实测：0.5 检出 97 人，0.7 检出 60 人，
    /// 而 OpenCV 默认的 0.9 只有 1 人——那个默认值在人多的场景下完全不能用。
    /// </remarks>
#if STANDALONE
    // 独立版默认：0.51 + 分块检测，Gordon 在教室实测效果最好（2026-12-15）。
    public double FaceScoreThreshold { get; set; } = 0.51;
#else
    public double FaceScoreThreshold { get; set; } = 0.5;
#endif

    /// <summary>
    /// 分块检测。
    /// </summary>
    /// <remarks>
    /// 把画面切成有重叠的小块各检一遍再合并。人特别多、坐得特别远时能多找出一些
    /// （实测 97 → 132），代价是每块一次推理。<b>默认关</b>——单次推理已经够用，
    /// 而且只要 60 ms 左右。
    /// </remarks>
#if STANDALONE
    public bool UseTiledDetection { get; set; } = true;
#else
    public bool UseTiledDetection { get; set; }
#endif

    /// <summary>分块的边数（3 = 切成 3×3）。</summary>
    public int TileGrid { get; set; } = 3;

    /// <summary>
    /// 拍照抽人时回避最近抽过的几个人。
    /// </summary>
    /// <remarks>
    /// 拍照模式原来每一张都是从当场检出的人脸里独立随机挑一个，<b>没有任何记忆</b>——
    /// 于是「连着两次抽到同一个人」是必然会发生的，而且在人不多的时候相当频繁：
    /// 30 个人里连抽两次撞上的概率就有 1/30，一节课抽十几次几乎一定会遇到。
    /// <para/>
    /// 教室里人不会乱动，所以用<b>人脸在画面里的位置</b>当身份：
    /// 位置落在最近抽过的那几个人附近的，这一轮先不抽。
    /// 设成 0 就是完全独立随机（原来的行为）。
    /// </remarks>
    public int PhotoAvoidRecent { get; set; } = 6;

    /// <summary>
    /// 拍照模式下有多大概率改成按名单抽文字。
    /// </summary>
    /// <remarks>
    /// 一直是照片会腻，偶尔蹦一个名字更有意思，也照顾到没被拍进画面的人。
    /// 0 = 永远拍照，100 = 永远抽名字。
    /// </remarks>
    public int PhotoTextChance { get; set; }

    /// <summary>
    /// 文字抽选用<b>单独一份名单</b>。
    /// </summary>
    /// <remarks>
    /// 开着的时候读 <c>名单-文字.txt</c>，和拍照那套完全隔离：
    /// 想让文字抽选只覆盖某几个人（比如轮到发言的小组）时不必动主名单。
    /// </remarks>
    public bool SeparateTextRoster { get; set; }

    /// <summary>裁切时相对人脸框的横向放大倍数。</summary>
    public double CropWidthFactor { get; set; } = 1.8;

    /// <summary>裁切时相对人脸框的纵向放大倍数。留出头顶和肩膀。</summary>
    public double CropHeightFactor { get; set; } = 2.4;

    /// <summary>
    /// 把抽选照片存到插件配置目录。
    /// </summary>
    /// <remarks>
    /// <b>默认关。</b>教室合影是学生的影像，没有必要就不落盘——
    /// 不开的时候整张照片只在内存里待到裁完就丢。
    /// 开启后每次成功抽选会存两版：A 版全图原图、B 版聚焦抽中者的特写。
    /// </remarks>
    public bool SavePhotos { get; set; }

    /// <summary>照片保存目录。留空（默认）表示插件配置目录下的「照片」子目录。</summary>
    public string PhotoSaveDirectory { get; set; } = string.Empty;

    /// <summary>
    /// 是否只在画面的某个矩形区域内检测人脸。默认关闭（检测整帧）。
    /// </summary>
    public bool UsePhotoRegion { get; set; }

    /// <summary>选区左边界，占画面宽度的 0~1。</summary>
    public double PhotoRegionLeft { get; set; }

    /// <summary>选区上边界，占画面高度的 0~1。</summary>
    public double PhotoRegionTop { get; set; }

    /// <summary>选区右边界，占画面宽度的 0~1。</summary>
    public double PhotoRegionRight { get; set; } = 1.0;

    /// <summary>选区下边界，占画面高度的 0~1。</summary>
    public double PhotoRegionBottom { get; set; } = 1.0;

    #endregion

    #region 右键菜单自定义

    /// <summary>
    /// 悬浮窗右键菜单里显示哪些项、按什么顺序显示。
    /// 列表顺序即菜单顺序；<see cref="ContextMenuItemConfig.Visible"/> 为 false 的项不显示。
    /// 新版本加了菜单项时由 <see cref="ContextMenuCatalog.Normalize"/> 自动补齐。
    /// </summary>
    public List<ContextMenuItemConfig> ContextMenuItems { get; set; } = ContextMenuCatalog.DefaultConfigs();

    #endregion

    #region 权重

    /// <summary>
    /// 取某个名字最终生效的权重。设置页的覆盖值优先，其次是名单文件里写的 <c>*N</c>，
    /// 都没有就是 1。关掉总开关时一律返回 1。
    /// </summary>
    public double GetWeight(string name, double inlineWeight = 1.0)
    {
        if (!EnableNameWeights)
        {
            return 1.0;
        }

        // 权重 0 表示「不参与抽选」（取自 kevin-steve772 的 #3），所以 0 也是有效值。
        if (NameWeights.TryGetValue(name, out var overrideWeight) &&
            double.IsFinite(overrideWeight) && overrideWeight >= 0)
        {
            return overrideWeight;
        }

        return double.IsFinite(inlineWeight) && inlineWeight >= 0 ? inlineWeight : 1.0;
    }

    /// <summary>
    /// 设置某个名字的权重覆盖值。传 0 表示这个人不参与抽选；传 null 或负数表示删掉覆盖，
    /// 回落到名单里写的权重。
    /// </summary>
    public void SetWeight(string name, double? weight)
    {
        if (string.IsNullOrEmpty(name))
        {
            return;
        }

        if (weight is null || !double.IsFinite(weight.Value) || weight.Value < 0)
        {
            NameWeights.Remove(name);
            return;
        }

        NameWeights[name] = weight.Value == 0 ? 0 : Math.Round(Math.Clamp(weight.Value, 0.01, 999), 2);
    }

    /// <summary>清掉所有权重覆盖。</summary>
    public void ClearWeights() => NameWeights.Clear();

    /// <summary>删掉名单里已经不存在的名字，免得配置越攒越大。</summary>
    public int PruneWeights(IEnumerable<string> validNames)
    {
        var valid = new HashSet<string>(validNames, StringComparer.Ordinal);
        var stale = NameWeights.Keys.Where(x => !valid.Contains(x)).ToList();
        foreach (var name in stale)
        {
            NameWeights.Remove(name);
        }

        return stale.Count;
    }

    #endregion

    #region 4.0.2.5 新增功能（记录清理 / 姿态 / 全屏可见 / 手势恢复）

    /// <summary>
    /// 是否开启抽选记录自动清理。默认关——老用户的历史不会被无声无息删掉，
    /// 想用时在设置页打开，之后的抽选、插件启动和设置改动都会按规则清理。
    /// </summary>
    public bool AutoCleanupHistory { get; set; }

    /// <summary>
    /// 自动清理方式：0=按时间（保留最近 N 天），1=按占用空间（保留最近 M MB），
    /// 2=两者都要（任一条件命中就删掉那条）。
    /// </summary>
    public int HistoryCleanupMode { get; set; }

    /// <summary>按时间清理时保留最近多少天（1 ~ 3650，默认 30）。</summary>
    public int HistoryKeepDays { get; set; } = 30;

    /// <summary>
    /// 按占用空间清理时保留记录内容多大（MB，0.1 ~ 100，默认 5）。
    /// 只统计「抽选记录.json」里的记录条目，不碰照片文件。
    /// </summary>
    public double HistoryKeepSizeMb { get; set; } = 5.0;

    #region 姿态优先抽取（拍照模式）

    /// <summary>是否启用姿态识别。开启后第一次拍照会按需下载模型（约 13 MB）。</summary>
    public bool EnablePosePriority { get; set; }

    /// <summary>优先抽「趴桌/睡觉」的人。</summary>
    public bool PosePreferSleeping { get; set; } = true;

    /// <summary>优先抽「低头」的人。</summary>
    public bool PosePreferHeadDown { get; set; } = true;

    /// <summary>优先抽「躲藏/被遮挡」的人。教室坐姿有桌椅遮挡属常态，默认关闭以免干扰。</summary>
    public bool PosePreferHiding { get; set; }

    /// <summary>姿态检测置信度阈值，低于此值的人不参与姿态判定。</summary>
    public double PoseConfidence { get; set; } = 0.5;

    /// <summary>关键点置信度阈值，低于此值的点视为不可见。
    /// 调低能让更多关键点算「看得见」，减少正常坐姿被误判成遮挡；调高则更严格。</summary>
    public double PoseKeyPointConfidence { get; set; } = 0.30;

    /// <summary>姿态模型是否已下载（供设置页显示状态，不用它判断存在）。</summary>
    public bool PoseModelDownloaded { get; set; }

    /// <summary>「试拍一次」时是否显示识别到的姿态（动作）信息。只影响试拍结果展示，不改变抽人逻辑。</summary>
    public bool TrialShowPoseInfo { get; set; }

    #endregion

    #region 全屏窗口置顶

    /// <summary>
    /// 全屏视频播放时保持悬浮窗可见。开启后前台出现全屏独占窗口时加快置顶重申。
    /// 默认开——这是修复项，但留个开关给特殊场景回退。
    /// </summary>
    public bool FullscreenKeepVisible { get; set; } = true;

    #endregion

    #region 悬浮窗隐藏后自定义恢复

    /// <summary>是否启用「自定义位置手势恢复悬浮窗」。</summary>
    public bool EnableGestureRestore { get; set; }

    /// <summary>恢复区域左边界，屏幕像素坐标（物理像素）。</summary>
    public int GestureRegionLeft { get; set; }

    /// <summary>恢复区域上边界。</summary>
    public int GestureRegionTop { get; set; }

    /// <summary>恢复区域右边界。</summary>
    public int GestureRegionRight { get; set; } = 200;

    /// <summary>恢复区域下边界。</summary>
    public int GestureRegionBottom { get; set; } = 200;

    /// <summary>恢复方式：0=连击 N 次，1=长按 N 秒。</summary>
    public int GestureRestoreMode { get; set; }

    /// <summary>连击次数（连击模式）。</summary>
    public int GestureClickCount { get; set; } = 3;

    /// <summary>连击判定窗口（秒）。</summary>
    public double GestureClickWindow { get; set; } = 2.0;

    /// <summary>长按时长（秒）。</summary>
    public double GestureHoldSeconds { get; set; } = 1.0;

    #endregion


    #endregion

    #region 读写

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static PickerSettings Load(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                return JsonSerializer.Deserialize<PickerSettings>(File.ReadAllText(path), JsonOptions)
                       ?? new PickerSettings();
            }
        }
        catch (Exception)
        {
            // 配置坏了就用默认值重来，不要因为一个 json 拦住整个插件。
        }

        return new PickerSettings();
    }

    public void Save(string path)
    {
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            File.WriteAllText(path, JsonSerializer.Serialize(this, JsonOptions));
        }
        catch (Exception)
        {
            // 存不上就算了，下次再存。
        }
    }

    #endregion

    /// <summary>悬浮窗直径（逻辑像素）。尺寸档位推导出基准值，再乘缩放系数，不进配置文件。</summary>
    [JsonIgnore]
    public double Diameter => Math.Clamp(
        Math.Round(BaseDiameter * (double.IsFinite(FloatingWindowScale) ? FloatingWindowScale : 1.0)),
        28, 320);

    /// <summary>尺寸档位对应的基准直径，不乘缩放系数。</summary>
    [JsonIgnore]
    public double BaseDiameter => Size switch
    {
        PickerSize.Small => 56,
        PickerSize.Large => 104,
        _ => 76
    };

    /// <summary>中央大字的字号（逻辑像素）。由 <see cref="Size"/> 推导，不进配置文件。</summary>
    [JsonIgnore]
    public double RevealFontSize => Size switch
    {
        PickerSize.Small => 96,
        PickerSize.Large => 200,
        _ => 148
    };

    /// <summary>人像弹窗的高度（逻辑像素）。由 <see cref="Size"/> 推导。</summary>
    [JsonIgnore]
    public double PortraitHeight => Size switch
    {
        PickerSize.Small => 320,
        PickerSize.Large => 680,
        _ => 480
    };
}
