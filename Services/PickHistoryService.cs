using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using ClassIsland.RandomPicker.Models;

namespace ClassIsland.RandomPicker.Services;

/// <summary>
/// 抽选历史：每次抽完写一条，落盘到插件配置目录下的 <c>抽选记录.json</c>。
/// </summary>
/// <remarks>
/// 记录的是纯文本（时间、名字、当时的课/课间、抽选方式、照片路径），
/// <b>不复制、不内嵌照片</b>；路径指向「保存照片」功能写出来的 A/B 版 PNG。
/// 数据只留在本机，不上传、不进自动化事件、不参与规则判断。
/// <para/>
/// 写盘是同步的：一次最多几百条、几十 KB，抽人本来就在 UI 线程上，
/// 与其引入异步队列带来的乱序和竞态，不如在锁里一次写完。
/// </remarks>
public sealed class PickHistoryService
{
    private const int MinKeep = 10;
    private const int MaxKeep = 10000;

    private readonly object _gate = new();
    private readonly string _filePath;
    private readonly string _csvPath;
    private readonly string _csvExcelPath;
    private readonly string _configFolder;

    private List<PickRecord> _records = [];

    /// <summary>记录变化（新增 / 清空）时触发，设置页据此刷新列表。</summary>
    public event EventHandler? Changed;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        // 中文原样写进去，别变成一屏 \uXXXX，直接打开 JSON 才看得懂。
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() }
    };

    public PickHistoryService(string configFolder)
    {
        _configFolder = configFolder;
        _filePath = Path.Combine(configFolder, "抽选记录.json");
        _csvPath = Path.Combine(configFolder, "抽选记录.csv");
        _csvExcelPath = Path.Combine(configFolder, "抽选记录_Excel.csv");
        Load();
    }

    /// <summary>记录文件完整路径。</summary>
    public string FilePath => _filePath;

    /// <summary>CSV 导出文件完整路径（UTF-8 带 BOM，通用）。</summary>
    public string CsvPath => _csvPath;

    /// <summary>CSV 导出文件完整路径（UTF-16 LE 带 BOM，中文 Excel / WPS 双击不乱码）。</summary>
    public string CsvExcelPath => _csvExcelPath;

    /// <summary>当前记录条数。</summary>
    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _records.Count;
            }
        }
    }

    /// <summary>记录快照，最新的在最前面。</summary>
    public IReadOnlyList<PickRecord> Records
    {
        get
        {
            lock (_gate)
            {
                return _records.ToList();
            }
        }
    }

    /// <summary>写一条记录。关掉开关时什么都不做。</summary>
    public void Append(PickEventArgs args, PickerSettings settings)
    {
        if (!settings.EnablePickHistory)
        {
            return;
        }

        var record = Build(args);
        lock (_gate)
        {
            _records.Insert(0, record);
            ApplyAutoCleanupLocked(settings);
            Trim(settings.MaxPickHistory);
            SaveLocked();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    private static PickRecord Build(PickEventArgs args) => new()
    {
        Time = args.Time.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
        Names = string.Join("、", args.Names),
        DisplayText = args.DisplayText,
        LessonState = string.IsNullOrWhiteSpace(args.LessonState) ? "未获取课程状态" : args.LessonState,
        Source = SourceLabel(args.Source),
        Mode = ModeLabel(args.Mode),
        Count = args.Count,
        Origin = OriginLabel(args.Origin),
        Note = args.Note ?? string.Empty,
        PhotoPaths = args.PhotoPaths.ToList(),
        FullPhotoPath = args.FullPhotoPath
    };

    private static string SourceLabel(PickSource source) => source switch
    {
        PickSource.Roster => "名单抽人",
        PickSource.Text => "文字名单",
        PickSource.Photo => "拍照抽人",
        PickSource.Group => "小组抽选",
        _ => source.ToString()
    };

    private static string ModeLabel(PickMode mode) => mode switch
    {
        PickMode.Random => "随机抽选",
        PickMode.NoRepeat => "本轮不重复",
        PickMode.Photo => "拍照抽人",
        PickMode.Group => "小组抽选",
        PickMode.Mixed => "混合抽人",
        _ => mode.ToString()
    };

    private static string OriginLabel(string origin) => origin switch
    {
        "window" => "悬浮窗",
        "uri" => "URL",
        "http" => "本地接口",
        "automation" => "自动化",
        _ => string.IsNullOrWhiteSpace(origin) ? "未知" : origin
    };

    /// <summary>
    /// 按设置清理旧记录。抽选写入、插件启动、设置页改动后都会调用；
    /// 返回清掉的条数，0 表示没动（开关没开或没有过期记录）。
    /// </summary>
    public int ApplyAutoCleanup(PickerSettings settings)
    {
        int removed;
        lock (_gate)
        {
            removed = ApplyAutoCleanupLocked(settings);
            if (removed > 0)
            {
                SaveLocked();
            }
        }

        if (removed > 0)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }

        return removed;
    }

    /// <summary>调用方必须持有 <see cref="_gate"/>。</summary>
    private int ApplyAutoCleanupLocked(PickerSettings settings)
    {
        if (!settings.AutoCleanupHistory)
        {
            return 0;
        }

        var mode = Math.Clamp(settings.HistoryCleanupMode, 0, 2);
        // 天数写 0 表示这条规则不生效，别把 dt=0 当成「只留 1 天」误删。
        var byTime = (mode is 0 or 2) && settings.HistoryKeepDays > 0;
        var bySize = mode is 1 or 2;
        if (!byTime && !bySize)
        {
            return 0;
        }

        var original = _records.Count;
        if (byTime)
        {
            var days = Math.Clamp(settings.HistoryKeepDays, 1, 3650);
            var cutoff = DateTime.Now.AddDays(-days);
            _records = _records.Where(r => !IsExpired(r, cutoff)).ToList();
        }

        if (bySize)
        {
            var sizeMb = double.IsFinite(settings.HistoryKeepSizeMb)
                ? Math.Clamp(settings.HistoryKeepSizeMb, 0.1, 100)
                : 5.0;
            TrimBySize((long)(sizeMb * 1024 * 1024));
        }

        return original - _records.Count;
    }

    /// <summary>时间解析不了的记录保守保留——宁可多留一条，也不误删。</summary>
    private static bool IsExpired(PickRecord record, DateTime cutoff) =>
        DateTime.TryParseExact(record.Time, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var time) && time < cutoff;

    /// <summary>从最新往旧数，累计到上限就丢掉更旧的；记录本身就是最新在前。</summary>
    private void TrimBySize(long maxBytes)
    {
        long total = 0;
        var keep = new List<PickRecord>(_records.Count);
        foreach (var record in _records)
        {
            var bytes = Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(record, JsonOptions));
            // 单条就超限时仍保留最新那一条，免得记录表被清空成 0 条。
            if (keep.Count > 0 && total + bytes > maxBytes)
            {
                break;
            }

            keep.Add(record);
            total += bytes;
        }

        _records = keep;
    }

    /// <summary>裁到上限，超出部分丢掉最旧的。</summary>
    private void Trim(int requested)
    {
        var max = Math.Clamp(requested <= 0 ? 500 : requested, MinKeep, MaxKeep);
        if (_records.Count > max)
        {
            _records.RemoveRange(max, _records.Count - max);
        }
    }

    /// <summary>清空全部记录（文件也一起写成空数组）。</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _records.Clear();
            SaveLocked();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// 导出 CSV，同时生成两份：UTF-8 带 BOM（通用）与 UTF-16 LE 带 BOM（中文 Excel / WPS 双击不乱码）。
    /// 返回是否成功。
    /// </summary>
    public bool ExportCsv()
    {
        List<PickRecord> snapshot;
        lock (_gate)
        {
            snapshot = _records.ToList();
        }

        try
        {
            Directory.CreateDirectory(_configFolder);
            var text = BuildCsv(snapshot);

            // 两份都显式写 BOM：中文 Windows 上 Excel / WPS 双击 .csv 时按系统 ANSI(GBK) 解码，
            // 没有 BOM 或只认 GBK 的话，UTF-8 的中文列头「时间」就会糊成一片 ???。
            // UTF-16 LE + FF FE BOM 是 Excel 最稳的编码，双击必定认得中文。
            WriteWithBom(_csvPath, Encoding.UTF8, text);
            WriteWithBom(_csvExcelPath, Encoding.Unicode, text);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static string BuildCsv(List<PickRecord> snapshot)
    {
        var sb = new StringBuilder();
        sb.AppendLine("时间,姓名/结果,当前时间状态,抽选方式,抽选模式,人数,调用来源,备注,B版特写图片位置,A版全图位置");
        foreach (var r in snapshot)
        {
            sb.Append(Csv(r.Time)).Append(',')
              .Append(Csv(r.DisplayNames)).Append(',')
              .Append(Csv(r.LessonState)).Append(',')
              .Append(Csv(r.Source)).Append(',')
              .Append(Csv(r.Mode)).Append(',')
              .Append(r.Count.ToString(CultureInfo.InvariantCulture)).Append(',')
              .Append(Csv(r.Origin)).Append(',')
              .Append(Csv(r.Note)).Append(',')
              // 多个路径用一个字段装，竖线分隔，避免和 CSV 的逗号打架。
              .Append(Csv(string.Join(" | ", r.PhotoPaths))).Append(',')
              .AppendLine(Csv(r.FullPhotoPath ?? string.Empty));
        }

        return sb.ToString();
    }

    /// <summary>BOM + 正文一次写盘，不用 WriteAllText 的默认无 BOM 编码。</summary>
    private static void WriteWithBom(string path, Encoding encoding, string text) =>
        File.WriteAllBytes(path,
            [.. encoding.GetPreamble(), .. encoding.GetBytes(text)]);

    private static string Csv(string value)
    {
        var text = value ?? string.Empty;
        return text.Contains('"') || text.Contains(',') || text.Contains('\n') || text.Contains('\r')
            ? "\"" + text.Replace("\"", "\"\"") + "\""
            : text;
    }

    /// <summary>给本地 HTTP 接口用的 JSON：<c>{ ok, count, records }</c>。</summary>
    public string ToJson(int limit)
    {
        var take = Math.Clamp(limit <= 0 ? 50 : limit, 1, 1000);
        List<PickRecord> snapshot;
        int total;
        lock (_gate)
        {
            total = _records.Count;
            snapshot = _records.Take(take).ToList();
        }

        return JsonSerializer.Serialize(new { ok = true, count = total, records = snapshot }, JsonOptions);
    }

    /// <summary>用系统关联程序打开记录文件；文件还没生成就先写一个空数组。</summary>
    public void OpenFile()
    {
        try
        {
            EnsureFile();
            Process.Start(new ProcessStartInfo(_filePath) { UseShellExecute = true });
        }
        catch (Exception)
        {
            // 没有关联程序就把路径留在设置页上，用户可以自己找过去。
        }
    }

    /// <summary>用系统关联程序（Excel / WPS）打开 Excel 版 CSV；文件还没生成就先导一份。</summary>
    public void OpenExcelCsv()
    {
        try
        {
            if (!File.Exists(_csvExcelPath))
            {
                ExportCsv();
            }

            if (File.Exists(_csvExcelPath))
            {
                Process.Start(new ProcessStartInfo(_csvExcelPath) { UseShellExecute = true });
            }
        }
        catch (Exception)
        {
            // 没关联表格程序就算了，路径留在设置页上让用户自己打开。
        }
    }

    /// <summary>打开记录所在的文件夹。</summary>
    public void OpenFolder()
    {
        try
        {
            Directory.CreateDirectory(_configFolder);
            EnsureFile();
            Process.Start(new ProcessStartInfo("explorer.exe",
                "/select,\"" + _filePath + "\"") { UseShellExecute = true });
        }
        catch (Exception)
        {
            // 打不开就算了，路径写在设置页上。
        }
    }

    private void EnsureFile()
    {
        if (!File.Exists(_filePath))
        {
            lock (_gate)
            {
                SaveLocked();
            }
        }
    }

    private void Load()
    {
        try
        {
            if (File.Exists(_filePath))
            {
                _records = JsonSerializer.Deserialize<List<PickRecord>>(
                               File.ReadAllText(_filePath), JsonOptions)?
                           .Where(x => x is not null).ToList() ?? [];
            }
        }
        catch (Exception)
        {
            // 文件坏了就当没有历史，别因为它拦住插件启动。
            _records = [];
        }
    }

    /// <summary>调用方必须持有 <see cref="_gate"/>。</summary>
    private void SaveLocked()
    {
        try
        {
            Directory.CreateDirectory(_configFolder);
            File.WriteAllText(_filePath, JsonSerializer.Serialize(_records, JsonOptions));
        }
        catch (Exception)
        {
            // 存不上不影响抽人。
        }
    }
}
