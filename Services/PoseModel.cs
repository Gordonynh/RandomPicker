using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace ClassIsland.RandomPicker.Services;

/// <summary>一个人的姿态估计结果：17 个关键点 + 判定出的姿态标签。</summary>
/// <remarks>
/// 关键点编号和 YOLOv8-pose 一致（0 鼻、5/6 肩、11/12 髋 ...）。
/// 坐标已经还原到原画面像素，置信度低于阈值的点用 -1 标记。
/// </remarks>
public sealed class PoseResult
{
    /// <summary>17 个点，每个是 (x, y, conf)；无效点为 (-1, -1, 0)。</summary>
    public required (float X, float Y, float Conf)[] Points { get; init; }

    /// <summary>这个人落在画面里的框（由姿态检测给出，用于和人脸框配对）。</summary>
    public required (float X, float Y, float W, float H) Box { get; init; }

    public float Score { get; init; }

    /// <summary>置信度达标的可见关键点数（共 17 个），供试拍展示和排查误判。</summary>
    public int VisiblePoints { get; init; }

    /// <summary>判定出的姿态（可多选，一个人可能既是低头又是趴桌）。</summary>
    public PoseKind Kinds { get; init; }

    public bool Has(PoseKind kind) => (Kinds & kind) != 0;
}

/// <summary>可优先抽取的姿态分类，按位组合。</summary>
[Flags]
public enum PoseKind
{
    None = 0,
    /// <summary>趴桌 / 睡觉：头部明显低于肩线，且头靠近人的下缘。</summary>
    Sleeping = 1,
    /// <summary>低头：头部低于肩线，但没到趴桌的程度。</summary>
    HeadDown = 2,
    /// <summary>躲藏：可见关键点很少（被桌沿/书本挡住）或身体蜷缩。</summary>
    Hiding = 4
}

/// <summary>
/// 基于 YOLOv8n-pose 的姿态识别。模型默认不随插件打包，第一次开启姿态功能时
/// 由 <see cref="EnsureModelAsync"/> 从镜像下载到插件配置目录，之后离线可用。
/// </summary>
internal sealed class PoseModel : IDisposable
{
    /// <summary>模型文件名（放插件配置目录，和设置/名单放一起）。</summary>
    public const string ModelFileName = "yolov8n-pose.onnx";

    /// <summary>旧版不兼容的 int8 模型文件名，升级后清掉，免得白占空间。</summary>
    private const string LegacyInt8ModelFileName = "yolov8n-pose-int8.onnx";

    /// <summary>模型最小合法字节数（防止半截下载文件被当成已下载）。</summary>
    private const long MinModelBytes = 10_000_000;

    /// <summary>镜像下载地址（hf-mirror 国内可达）。FP32 标准版约 13 MB。
    /// 注意：int8 动态量化版含 ConvInteger 算子，ONNX Runtime CPU 未实现，加载会报 NotImplemented，
    /// 所以只能用 FP32 标准版。输入仍是 float [1,3,640,640]，和 Detect() 完全一致。</summary>
    private static readonly string[] ModelUrls =
    [
        "https://hf-mirror.com/Xenova/yolov8n-pose/resolve/main/onnx/model.onnx",
        "https://huggingface.co/Xenova/yolov8n-pose/resolve/main/onnx/model.onnx"
    ];

    public const int InputSize = 640;
    private const byte PadValue = 114;
    private const int NumKeyPoints = 17;
    /// <summary>输出通道：4 bbox + 1 conf + 17×3 keypoint = 56。</summary>
    private const int Stride = 56;

    private readonly InferenceSession _session;
    private readonly string _inputName;
    private readonly DenseTensor<float> _input = new(new[] { 1, 3, InputSize, InputSize });
    private readonly NamedOnnxValue[] _inputs;

    private PoseModel(InferenceSession session, string inputName)
    {
        _session = session;
        _inputName = inputName;
        _inputs = [NamedOnnxValue.CreateFromTensor(_inputName, _input)];
    }

    /// <summary>模型是否完整地在配置目录里（半截文件不算）。</summary>
    public static bool IsModelPresent(string configFolder)
    {
        var path = Path.Combine(configFolder, ModelFileName);
        return File.Exists(path) && new FileInfo(path).Length >= MinModelBytes;
    }

    /// <summary>
    /// 确保模型存在：没有就从镜像下载。返回是否可用。
    /// </summary>
    /// <param name="configFolder">插件配置目录（可写）。</param>
    /// <param name="progress">可选的进度回调，0~1。</param>
    public static async Task<bool> EnsureModelAsync(string configFolder,
        IProgress<double>? progress = null, CancellationToken ct = default)
    {
        var path = Path.Combine(configFolder, ModelFileName);
        if (File.Exists(path) && new FileInfo(path).Length >= MinModelBytes)
        {
            DeleteLegacyModel(configFolder);
            progress?.Report(1);
            return true;
        }

        Directory.CreateDirectory(configFolder);
        var temp = path + ".download";
        // 轮换镜像：一个不通就试下一个。都不通返回 false，照常可以用其它功能。
        foreach (var url in ModelUrls)
        {
            try
            {
                // 换源重下时把进度归零，别让上一次的 100% 留在界面上。
                progress?.Report(0);
                using var client = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
                using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
                response.EnsureSuccessStatusCode();

                var total = response.Content.Headers.ContentLength ?? 13_484_153L;
                await using var source = await response.Content.ReadAsStreamAsync(ct);
                await using (var target = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None,
                                 81920, true))
                {
                    var buffer = new byte[81920];
                    long readTotal = 0;
                    int read;
                    while ((read = await source.ReadAsync(buffer, ct)) > 0)
                    {
                        await target.WriteAsync(buffer.AsMemory(0, read), ct);
                        readTotal += read;
                        // 留最后一格给「落盘 + 验证」：只有文件真正就位才报 100%，
                        // 否则界面会先显示 100%，再在后台换源重下，看起来像卡住。
                        progress?.Report(Math.Clamp((double)readTotal / total * 0.99, 0, 0.99));
                    }
                }

                if (new FileInfo(temp).Length < MinModelBytes)
                {
                    File.Delete(temp);
                    continue;
                }

                File.Move(temp, path, true);
                DeleteLegacyModel(configFolder);
                progress?.Report(1);
                return true;
            }
            catch (Exception)
            {
                try { File.Delete(temp); } catch (Exception) { /* 删不掉就算了 */ }
            }
        }

        return false;
    }

    /// <summary>清掉旧版 int8 模型（ORT CPU 不支持 ConvInteger，留着也没用）。</summary>
    private static void DeleteLegacyModel(string configFolder)
    {
        try
        {
            var legacy = Path.Combine(configFolder, LegacyInt8ModelFileName);
            if (File.Exists(legacy))
            {
                File.Delete(legacy);
            }
        }
        catch (Exception)
        {
            // 删不掉不影响使用。
        }
    }

    /// <summary>加载模型。原生库解析已由 FaceModel.EnsureNativeResolvable 挂好（同一程序集）。</summary>
    public static PoseModel Load(string configFolder)
    {
        var path = Path.Combine(configFolder, ModelFileName);
        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"姿态模型不存在：{path}");
        }

        var options = new SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 2, 1, 4),
            InterOpNumThreads = 1
        };
        var session = new InferenceSession(path, options);
        var inputName = session.InputMetadata.Keys.First();
        FaceModel.EnsureNativeResolvableSafe(configFolder);
        return new PoseModel(session, inputName);
    }

    /// <summary>
    /// 在一帧 BGRA 画面里估计所有人姿态。
    /// </summary>
    public List<PoseResult> Detect(byte[] bgra, int width, int height, float confThreshold = 0.5f,
        float kpThreshold = 0.45f)
    {
        var zoom = Math.Min(InputSize / (double)width, InputSize / (double)height);
        var fitW = Math.Max(1, (int)Math.Round(width * zoom));
        var fitH = Math.Max(1, (int)Math.Round(height * zoom));
        var padX = (InputSize - fitW) / 2;
        var padY = (InputSize - fitH) / 2;

        FillInput(bgra, width, height, fitW, fitH, padX, padY);

        using var results = _session.Run(_inputs);
        var output = results[0].AsTensor<float>();
        return Decode(output, confThreshold, kpThreshold, padX, padY, zoom);
    }

    /// <summary>letterbox + BGR planar + 归一化到 0~1（YOLO 标准要求）。</summary>
    private void FillInput(byte[] bgra, int srcW, int srcH, int fitW, int fitH, int padX, int padY)
    {
        var span = _input.Buffer.Span;
        const int plane = InputSize * InputSize;
        // 补边填中性灰，归一化后约 114/255。
        span.Fill(PadValue / 255f);

        var xRatio = srcW / (double)fitW;
        var yRatio = srcH / (double)fitH;
        for (var y = 0; y < fitH; y++)
        {
            var fy = (y + 0.5) * yRatio - 0.5;
            var y0 = (int)Math.Floor(fy);
            var wy = fy - y0;
            y0 = Math.Clamp(y0, 0, srcH - 1);
            var y1 = Math.Min(y0 + 1, srcH - 1);
            var dstRow = (y + padY) * InputSize + padX;
            var srcRow0 = y0 * srcW;
            var srcRow1 = y1 * srcW;

            for (var x = 0; x < fitW; x++)
            {
                var fx = (x + 0.5) * xRatio - 0.5;
                var x0 = (int)Math.Floor(fx);
                var wx = fx - x0;
                x0 = Math.Clamp(x0, 0, srcW - 1);
                var x1 = Math.Min(x0 + 1, srcW - 1);

                var a = (srcRow0 + x0) * 4;
                var b = (srcRow0 + x1) * 4;
                var c = (srcRow1 + x0) * 4;
                var d = (srcRow1 + x1) * 4;
                var i = dstRow + x;
                for (var ch = 0; ch < 3; ch++)
                {
                    var top = bgra[a + ch] + (bgra[b + ch] - bgra[a + ch]) * wx;
                    var bottom = bgra[c + ch] + (bgra[d + ch] - bgra[c + ch]) * wx;
                    // 原图是 BGRA，ch=0 蓝、1 绿、2 红；这里保持 BGR 顺序即可。
                    span[(2 - ch) * plane + i] = (float)((top + (bottom - top) * wy) / 255.0);
                }
            }
        }
    }

    private static List<PoseResult> Decode(Tensor<float> output, float confThreshold, float kpThreshold,
        int padX, int padY, double zoom)
    {
        var result = new List<PoseResult>();
        var anchors = output.Dimensions[2]; // 8400
        for (var a = 0; a < anchors; a++)
        {
            var score = output[0, 4, a];
            if (score < confThreshold)
            {
                continue;
            }

            var cx = output[0, 0, a];
            var cy = output[0, 1, a];
            var bw = output[0, 2, a];
            var bh = output[0, 3, a];

            var points = new (float X, float Y, float Conf)[NumKeyPoints];
            for (var k = 0; k < NumKeyPoints; k++)
            {
                var baseCh = 5 + k * 3;
                var conf = output[0, baseCh + 2, a];
                if (conf < kpThreshold)
                {
                    points[k] = (-1, -1, 0);
                    continue;
                }
                var px = (float)((output[0, baseCh, a] - padX) / zoom);
                var py = (float)((output[0, baseCh + 1, a] - padY) / zoom);
                points[k] = (px, py, conf);
            }

            var box = (
                X: (float)((cx - bw / 2 - padX) / zoom),
                Y: (float)((cy - bh / 2 - padY) / zoom),
                W: (float)(bw / zoom),
                H: (float)(bh / zoom));

            var visible = points.Count(x => x.Conf > 0);
            var pose = Classify(points, box);
            result.Add(new PoseResult
            {
                Points = points,
                Box = box,
                Score = score,
                VisiblePoints = visible,
                Kinds = pose
            });
        }

        return result;
    }

    /// <summary>
    /// 按关键点几何关系判定姿态。只用相对比例，和人在画面里的绝对位置无关。
    /// </summary>
    private static PoseKind Classify((float X, float Y, float Conf)[] p,
        (float X, float Y, float W, float H) box)
    {
        var kind = PoseKind.None;
        var nose = p[0];
        var lSh = p[5];
        var rSh = p[6];
        var lHip = p[11];
        var rHip = p[12];

        var shoulderVisible = lSh.Conf > 0 || rSh.Conf > 0;
        var shouldersMissing = !shoulderVisible;
        var shoulderY = shoulderVisible
            ? (lSh.Conf > 0 && rSh.Conf > 0 ? (lSh.Y + rSh.Y) / 2 : (lSh.Conf > 0 ? lSh.Y : rSh.Y))
            : float.NaN;
        var hipVisible = lHip.Conf > 0 || rHip.Conf > 0;

        // 教室上课场景：绝大多数人坐着，课桌挡住髋/腿、书本挡住局部都很常见，
        // 所以绝不能按「可见点数少」或「框偏扁」判遮挡——那样几乎人人都会被误报。
        // 只有头肩整块消失（真的缩到桌下或被完全挡住）才算躲藏/被遮挡。
        if (shouldersMissing && (nose.Conf <= 0 || !hipVisible))
        {
            kind |= PoseKind.Hiding;
        }

        if (nose.Conf > 0 && !float.IsNaN(shoulderY) && box.H > 0)
        {
            var headBelowShoulder = nose.Y - shoulderY;
            var rel = headBelowShoulder / box.H;
            // 头低于肩线到一定程度算低头；再深（接近髋部）算趴桌睡觉。
            if (rel > 0.02f)
            {
                kind |= PoseKind.HeadDown;
            }

            var hipY = lHip.Conf > 0 && rHip.Conf > 0 ? (lHip.Y + rHip.Y) / 2 :
                (lHip.Conf > 0 ? lHip.Y : rHip.Y);
            if (lHip.Conf > 0 || rHip.Conf > 0)
            {
                var headToHip = (hipY - shoulderY) / Math.Max(1f, box.H);
                // 头几乎垂到髋部高度 —— 趴桌。
                if (headToHip > 0 && rel / headToHip > 0.75f)
                {
                    kind |= PoseKind.Sleeping;
                }
            }
        }

        return kind;
    }

    public void Dispose() => _session.Dispose();
}
