using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using ClassIsland.RandomPicker.Models;
using Windows.Devices.Enumeration;
using Windows.Graphics.Imaging;
using Windows.Media.Capture;
using Windows.Media.Capture.Frames;
using Windows.Media.MediaProperties;
using Windows.Storage.Streams;

namespace ClassIsland.RandomPicker.Services;

/// <summary>一个摄像头。</summary>
public sealed record CameraDevice(string Id, string Name);

/// <summary>一次成功落盘的照片路径：A 版全图 + 若干张 B 版特写。</summary>
internal sealed record SavedPhotos(string? FullImagePath, List<string> CloseupPaths);

/// <summary>一次拍照抽人的结果。</summary>
public sealed class ShotResult
{
    public bool Success { get; init; }

    /// <summary>失败原因，或者成功时的一句话说明。</summary>
    public string Message { get; init; } = string.Empty;

    public int FrameWidth { get; init; }

    public int FrameHeight { get; init; }

    /// <summary>检出并合并之后的人脸数。</summary>
    public int FaceCount { get; init; }

    public long OpenMs { get; init; }

    public long CaptureMs { get; init; }

    public long DetectMs { get; init; }

    public long TotalMs => OpenMs + CaptureMs + DetectMs;

    /// <summary>摄像头是不是本来就热着（省掉了打开的那一两秒）。</summary>
    public bool WasWarm { get; init; }

    /// <summary>是否以共享模式打开（和看班等其他程序同时读取画面）。</summary>
    public bool Shared { get; init; }

    /// <summary>摄像头正让给 Alesco 班级使用，本次没有拍摄。</summary>
    public bool Yielded { get; init; }

    /// <summary>抽中那个人的人像。一次抽多人时这里是第一张，完整列表看 <see cref="Portraits"/>。</summary>
    public Bitmap? Portrait { get; init; }

    /// <summary>抽中的人像列表。一次抽多人时按抽出顺序排列。</summary>
    public List<Bitmap> Portraits { get; init; } = [];

    /// <summary>整帧缩略图，检测框已经画上去了。设置页里用来核对。</summary>
    public Bitmap? Annotated { get; init; }

    /// <summary>
    /// 这次抽选存下来的 B 版特写图片完整路径（按抽中顺序）。
    /// 没开「保存照片」、或一张都没存上时为空；抽选记录会把它们记下来。
    /// </summary>
    public IReadOnlyList<string> CloseupPhotoPaths { get; init; } = Array.Empty<string>();

    /// <summary>这次抽选存下来的 A 版整帧全图完整路径。</summary>
    public string? FullPhotoPath { get; init; }

    /// <summary>
    /// 「试拍一次」可选显示的姿态识别结果（每个人识别到的动作/姿态）。
    /// 普通抽选不走试拍展示，这里为空；只有设置里开了「试拍显示姿态」才填。
    /// </summary>
    public string PoseInfo { get; init; } = string.Empty;

    public string Diagnostics =>
        $"画面 {FrameWidth}×{FrameHeight}，检测到 {FaceCount} 人，用时 {TotalMs / 1000.0:F1} 秒" +
        (WasWarm ? "（摄像头已开启）" : $"（其中开摄像头 {OpenMs / 1000.0:F1} 秒）") +
        (Shared ? "，共享模式" : string.Empty) +
        (string.IsNullOrEmpty(PoseInfo) ? string.Empty : "\n" + PoseInfo);
}

/// <summary>
/// 拍一张班级合影，检测里面的人，随机挑一个裁出人像。
/// </summary>
/// <remarks>
/// <b>取帧走 <see cref="MediaFrameReader"/>，不是 <c>CapturePhotoToStreamAsync</c>。</b>
/// 实测多种摄像头（含虚拟摄像头、采集卡透传）的 <c>MediaStreamType.Photo</c> 档位<b>全是空的</b>
/// （虚拟/转接摄像头只有预览流），拍照接口一律抛异常——老版本「拍不出照」就是这个原因。
/// 预览流这条路三个都能用，而且一次性建好之后<b>每帧只要 3~43 ms</b>。
/// <para/>
/// <b>先共享、后独占。</b>先以 <see cref="MediaCaptureSharingMode.SharedReadOnly"/> 打开，
/// 这样教室大屏上的 Alesco 班级正在用摄像头时也能读到画面；共享打不开或取不到帧，
/// 才退回独占模式。共享模式下不能改分辨率，用的是摄像头当前的格式。
/// <para/>
/// <b>默认用完即关。</b>抽完一次可以让摄像头再开一段时间，连着抽几乎是瞬时的，
/// 但默认不保持（<see cref="PickerSettings.CameraKeepAliveSeconds"/> = 0），以免占着摄像头。
/// <para/>
/// <b>给 Alesco 班级让路。</b>Alesco 要用摄像头时会发信号（见 <see cref="AlescoCameraSignal"/>），
/// 收到后立即关闭，并在 <see cref="YieldDuration"/> 内拒绝再打开。
/// </remarks>
internal static class CameraPicker
{
    /// <summary>首帧最多等多久。摄像头刚开时前几帧可能是空的。</summary>
    private static readonly TimeSpan FirstFrameTimeout = TimeSpan.FromSeconds(6);

    /// <summary>整帧缩略图的最大边长。设置页显示用，不需要原图那么大。</summary>
    private const int AnnotatedMaxSide = 900;

    private static readonly SemaphoreSlim Gate = new(1, 1);

    private static MediaCapture? _capture;
    private static MediaFrameReader? _reader;
    private static string? _openDeviceId;
    private static DateTime _lastUsed = DateTime.MinValue;
    private static Timer? _idleTimer;

    /// <summary>当前这次是不是以共享模式打开的。</summary>
    private static bool _openShared;

    private static FaceModel? _model;
    private static string? _modelError;

    /// <summary>姿态识别模型（按需下载，只在启用姿态优先时加载）。</summary>
    private static PoseModel? _poseModel;
    private static string? _poseModelError;

    /// <summary>设置页/宿主调用：释放姿态模型（关闭功能或重下模型时用）。</summary>
    public static void ResetPoseModel()
    {
        _poseModel?.Dispose();
        _poseModel = null;
        _poseModelError = null;
    }

    /// <summary>收到 Alesco 班级的信号后，多长时间内不再打开摄像头。</summary>
    public static readonly TimeSpan YieldDuration = TimeSpan.FromSeconds(60);

    /// <summary>让路期间拍照时给出的提示。</summary>
    public const string YieldMessage = "摄像头正被看班使用，请稍后再试";

    /// <summary>让路截止时间（UTC 刻度）。多线程读写，一律走 <see cref="Volatile"/>。</summary>
    private static long _yieldUntilTicks;

    /// <summary>摄像头当前是不是开着的。设置页里显示用。</summary>
    public static bool IsWarm => _capture is not null;

    /// <summary>是否正在给 Alesco 班级让路（这期间不打开摄像头）。</summary>
    public static bool IsYielding => DateTime.UtcNow.Ticks < Volatile.Read(ref _yieldUntilTicks);

    /// <summary>系统里有哪些摄像头。</summary>
    public static async Task<List<CameraDevice>> ListCamerasAsync()
    {
        try
        {
            var devices = await DeviceInformation.FindAllAsync(DeviceClass.VideoCapture);
            return devices.Select(x => new CameraDevice(x.Id, x.Name)).ToList();
        }
        catch (Exception)
        {
            return [];
        }
    }

    /// <summary>
    /// 拍一张、检测、随机挑一个裁出来。
    /// </summary>
    /// <param name="settings">插件设置。</param>
    /// <param name="pluginDirectory">插件目录，模型和 ONNX Runtime 都在这儿。</param>
    /// <param name="configFolder">照片保存目录留空时的默认位置（其下的「照片」子目录）。</param>
    /// <param name="count">一次抽几个人像。超出检出人脸数时按人脸数封顶。</param>
    /// <param name="annotate">是否额外产出一张画了检测框的缩略图（设置页试拍时才要）。</param>
    public static async Task<ShotResult> CaptureAndPickAsync(PickerSettings settings,
        string pluginDirectory, string configFolder, int count = 1, bool annotate = false)
    {
        await Gate.WaitAsync();
        try
        {
            // 在锁里判断：让路信号可能正好在排队等锁的时候到。
            if (IsYielding)
            {
                return new ShotResult { Success = false, Yielded = true, Message = YieldMessage };
            }

            var clock = Stopwatch.StartNew();
            var wasWarm = _capture is not null && _openDeviceId == ResolveWantedId(settings);

            if (!await EnsureCameraAsync(settings, allowShared: true))
            {
                return Fail("未检测到摄像头，或系统未允许访问相机");
            }

            var openMs = clock.ElapsedMilliseconds;

            clock.Restart();
            var frame = await GrabFrameAsync();

            // 共享模式打开了却取不到帧：退回独占模式再试一次。
            if (frame is null && _openShared)
            {
                if (!await EnsureCameraAsync(settings, allowShared: false))
                {
                    return Fail("未检测到摄像头，或系统未允许访问相机");
                }

                frame = await GrabFrameAsync();
            }

            var captureMs = clock.ElapsedMilliseconds;
            if (frame is null)
            {
                return Fail("摄像头无画面");
            }

            var shared = _openShared;

            var (pixels, width, height) = frame.Value;
            Touch(settings);

            // 老配置里遗留的「固定选区」还认：设置页已经不暴露了，但别让升级把它的行为改掉。
            // 新的交互式框选走 PickFromRegionAsync，框是一次性的、不写回设置。
            var region = settings.UsePhotoRegion ? PhotoRegion(settings, width, height) : null;

            return await DetectAndPickAsync(pixels, width, height, region, settings,
                pluginDirectory, configFolder, count, annotate, openMs, captureMs, wasWarm, shared,
                region is not null ? "所选范围内未检测到人脸" : "未检测到人脸");
        }
        catch (Exception ex)
        {
            await ShutdownCameraAsync();
            return Fail(ex.Message);
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>一次实时预览帧：原始像素（抽选要用）+ 给界面显示的位图（缩过，轻量）。</summary>
    public sealed record PreviewFrame(byte[] Pixels, int Width, int Height, Bitmap? Display);

    /// <summary>
    /// 抓一帧给交互式框选窗口预览。摄像头保持热着，收尾由窗口关闭时调 <see cref="ReleasePreview"/>。
    /// </summary>
    /// <remarks>
    /// 只续保活时间、不在这里安排关闭定时器：预览期间窗口会连着抓帧，
    /// 每帧都排一个关闭任务只会让摄像头反复开关、画面闪烁。
    /// </remarks>
    public static async Task<PreviewFrame?> GrabPreviewFrameAsync(PickerSettings settings)
    {
        await Gate.WaitAsync();
        try
        {
            if (!await EnsureCameraAsync(settings, allowShared: true))
            {
                return null;
            }

            var frame = await GrabFrameAsync();

            // 共享模式开着却读不到画面：退回独占再试一帧，别让框选窗口空白。
            if (frame is null && _openShared)
            {
                if (!await EnsureCameraAsync(settings, allowShared: false))
                {
                    return null;
                }

                frame = await GrabFrameAsync();
            }

            if (frame is null)
            {
                return null;
            }

            var (pixels, width, height) = frame.Value;
            _lastUsed = DateTime.UtcNow;
            // 展示图缩到 960 宽就够框选用了；检测仍用原始像素，远处的小脸不丢。
            var display = await ToAvaloniaBitmapAsync(pixels, width, height, 960);
            return new PreviewFrame(pixels, width, height, display);
        }
        catch (Exception)
        {
            return null;
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>预览窗口关掉后调用，让摄像头按「保持开启」设置正常收尾。</summary>
    public static void ReleasePreview(PickerSettings settings) => Touch(settings);

    /// <summary>
    /// 从用户框选的那一帧直接抽人——所见即所得，不重新抓帧，避免「框的是这一帧、抽的是下一帧」。
    /// </summary>
    /// <param name="region">框选区域，整帧像素坐标。</param>
    /// <param name="count">一次抽几个人像。超出框内人脸数时按人脸数封顶。</param>
    public static async Task<ShotResult> PickFromRegionAsync(PreviewFrame frame, FaceBox region,
        PickerSettings settings, string pluginDirectory, string configFolder, int count)
    {
        await Gate.WaitAsync();
        try
        {
            // 抽选这一下也续一次保活，但关闭交给窗口的 ReleasePreview 统一安排。
            Touch(settings, scheduleIdleClose: false);
            return await DetectAndPickAsync(frame.Pixels, frame.Width, frame.Height, region,
                settings, pluginDirectory, configFolder, count, false, 0, 0, true, _openShared,
                "所选范围内未检测到人脸");
        }
        catch (Exception ex)
        {
            return Fail(ex.Message);
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>检测 + 裁切 + 抽人 + 落盘。普通拍照与交互式框选共用这一份核心。</summary>
    private static async Task<ShotResult> DetectAndPickAsync(
        byte[] pixels, int width, int height, FaceBox? region,
        PickerSettings settings, string pluginDirectory, string configFolder,
        int count, bool annotate, long openMs, long captureMs, bool wasWarm, bool shared,
        string noFaceMessage)
    {
        // 局部抽选：只把选中的一块送进人脸检测。框坐标随后换算回整帧，
        // 这样裁人像、画检测框、回避最近抽过的人全都还是按整帧坐标走。
        var detectPixels = pixels;
        var detectWidth = width;
        var detectHeight = height;
        var offsetX = 0;
        var offsetY = 0;
        if (region is not null)
        {
            (detectPixels, detectWidth, detectHeight) = Crop(pixels, width, height, region);
            offsetX = region.X;
            offsetY = region.Y;
        }

        var clock = Stopwatch.StartNew();
        List<FaceBox> faces;
        try
        {
            faces = Detect(detectPixels, detectWidth, detectHeight, settings, pluginDirectory);
            if (offsetX != 0 || offsetY != 0)
            {
                for (var i = 0; i < faces.Count; i++)
                {
                    var face = faces[i];
                    faces[i] = face with { X = face.X + offsetX, Y = face.Y + offsetY };
                }
            }
        }
        catch (Exception ex)
        {
            return new ShotResult
            {
                Success = false,
                Message = $"检测未能启动:{ex.Message}",
                FrameWidth = width,
                FrameHeight = height,
                OpenMs = openMs,
                CaptureMs = captureMs,
                WasWarm = wasWarm,
                Shared = shared
            };
        }

        var detectMs = clock.ElapsedMilliseconds;

        // 姿态识别：试拍展示和优先抽取共用同一次推理，避免重复跑模型。
        // 用整帧坐标：此时 faces 已换算回整帧，姿态检测也必须在整帧上跑才能配对。
        var wantPose = (annotate && settings.TrialShowPoseInfo) ||
                       (settings.EnablePosePriority &&
                        (settings.PosePreferSleeping || settings.PosePreferHeadDown || settings.PosePreferHiding));
        List<PoseResult>? poses = null;
        if (wantPose && _poseModelError is null)
        {
            try
            {
                _poseModel ??= PoseModel.Load(configFolder);
                poses = _poseModel.Detect(pixels, width, height,
                    (float)Math.Clamp(settings.PoseConfidence, 0.1, 0.95),
                    (float)Math.Clamp(settings.PoseKeyPointConfidence, 0.1, 0.95));
            }
            catch (Exception ex)
            {
                _poseModelError = ex is FileNotFoundException
                    ? "姿态模型未下载"
                    : "姿态模型加载失败：" + ex.Message + "；请到「拍照抽人：姿态优先」重新下载姿态模型";
            }
        }

        // 试拍展示：把每个检出人脸配到姿态框，列出识别到的动作。
        var poseInfo = annotate && settings.TrialShowPoseInfo
            ? BuildTrialPoseInfo(faces, poses, width, height)
            : string.Empty;

        // 姿态优先抽取：只对拍照人生效。把开启了优先的那类人（睡觉/低头/躲藏）挑出来，
        // 只从他们里抽；没有命中就照常从全体抽。试拍也走同一套识别结果。
        faces = ApplyPosePriority(faces, poses, settings, width, height);

        var annotated = annotate ? await RenderAnnotatedAsync(pixels, width, height, faces) : null;

        if (faces.Count == 0)
        {
            return new ShotResult
            {
                Success = false,
                Message = noFaceMessage,
                FrameWidth = width,
                FrameHeight = height,
                FaceCount = 0,
                OpenMs = openMs,
                CaptureMs = captureMs,
                DetectMs = detectMs,
                WasWarm = wasWarm,
                Shared = shared,
                Annotated = annotated,
                PoseInfo = poseInfo
            };
        }

        // 一次抽多人：从同一帧里挑互不重复的几张脸，各自裁一张人像。
        // Choose 每次都会记进 Recent，所以同一次连抽也不会撞到同一个人。
        var take = Math.Clamp(count <= 0 ? 1 : count, 1, faces.Count);
        var chosenFaces = ChooseMany(faces, width, height, settings, take);
        var portraits = new List<Bitmap>(take);
        // B 版特写用的原始像素：和展示的人像取自同一个裁切框，保证存下来的就是「抽到的人」。
        var closeups = new List<(byte[] Pixels, int Width, int Height)>(take);
        foreach (var face in chosenFaces)
        {
            var area = Expand(face, width, height, settings);
            var portrait = await CropAsync(pixels, width, height, area);
            if (portrait is null)
            {
                continue;
            }

            portraits.Add(portrait);
            if (settings.SavePhotos)
            {
                try
                {
                    closeups.Add(Crop(pixels, width, height, area));
                }
                catch (Exception)
                {
                    // 单张特写取不到不影响其它照片。
                }
            }
        }

        if (portraits.Count == 0)
        {
            return new ShotResult
            {
                Success = false,
                Message = "人像裁切失败",
                FrameWidth = width,
                FrameHeight = height,
                FaceCount = faces.Count,
                OpenMs = openMs,
                CaptureMs = captureMs,
                DetectMs = detectMs,
                WasWarm = wasWarm,
                Shared = shared,
                Annotated = annotated,
                PoseInfo = poseInfo
            };
        }

        // 路径要带回去：抽选记录里得写清楚 B 版特写存在哪儿，事后才找得到人。
        SavedPhotos? saved = null;
        if (settings.SavePhotos)
        {
            saved = await SavePhotosAsync(pixels, width, height, closeups, settings, configFolder);
        }

        return new ShotResult
        {
            Success = true,
            Message = portraits.Count > 1
                ? $"从 {faces.Count} 人中抽取 {portraits.Count} 人"
                : $"从 {faces.Count} 人中抽取一人",
            FrameWidth = width,
            FrameHeight = height,
            FaceCount = faces.Count,
            OpenMs = openMs,
            CaptureMs = captureMs,
            DetectMs = detectMs,
            WasWarm = wasWarm,
            Shared = shared,
            Portrait = portraits[0],
            Portraits = portraits,
            Annotated = annotated,
            FullPhotoPath = saved?.FullImagePath,
            CloseupPhotoPaths = saved?.CloseupPaths?.ToArray() ?? Array.Empty<string>(),
            PoseInfo = poseInfo
        };
    }

    private static ShotResult Fail(string message) => new() { Success = false, Message = message };

    #region 摄像头

    private static string? ResolveWantedId(PickerSettings settings) =>
        string.IsNullOrEmpty(settings.CameraDeviceId) ? null : settings.CameraDeviceId;

    /// <summary>摄像头没开就开，开着的就直接用。</summary>
    /// <param name="settings">插件设置。</param>
    /// <param name="allowShared">先试共享模式；为 false 时只用独占模式（共享模式取不到帧时的重试）。</param>
    private static async Task<bool> EnsureCameraAsync(PickerSettings settings, bool allowShared)
    {
        var wanted = ResolveWantedId(settings);
        if (_capture is not null && _reader is not null && _openDeviceId == wanted &&
            (allowShared || !_openShared))
        {
            return true;
        }

        await ShutdownCameraAsync();

        var cameras = await ListCamerasAsync();
        if (cameras.Count == 0)
        {
            return false;
        }

        var device = cameras.FirstOrDefault(x => x.Id == settings.CameraDeviceId) ?? cameras[0];

        if (allowShared)
        {
            try
            {
                if (await OpenAsync(device, MediaCaptureSharingMode.SharedReadOnly))
                {
                    _openDeviceId = wanted;
                    return true;
                }
            }
            catch (Exception)
            {
                // 共享模式不受支持（部分虚拟摄像头、老驱动），退回独占。
            }
        }

        if (!await OpenAsync(device, MediaCaptureSharingMode.ExclusiveControl))
        {
            return false;
        }

        _openDeviceId = wanted;
        return true;
    }

    /// <summary>按指定的共享方式打开摄像头并开始读帧。成功时填好 <see cref="_capture"/> 和 <see cref="_reader"/>。</summary>
    private static async Task<bool> OpenAsync(CameraDevice device, MediaCaptureSharingMode mode)
    {
        var shared = mode == MediaCaptureSharingMode.SharedReadOnly;
        var capture = new MediaCapture();
        MediaFrameReader? reader = null;
        try
        {
            await capture.InitializeAsync(new MediaCaptureInitializationSettings
            {
                VideoDeviceId = device.Id,
                SharingMode = mode,
                StreamingCaptureMode = StreamingCaptureMode.Video,
                MemoryPreference = MediaCaptureMemoryPreference.Cpu
            });

            var source = capture.FrameSources.Values
                .FirstOrDefault(x => x.Info.SourceKind == MediaFrameSourceKind.Color);
            if (source is null)
            {
                capture.Dispose();
                return false;
            }

            // 分辨率直接决定远处的小脸还剩几个像素，所以尽量取高的；
            // 但过了 2560 宽之后，多出来的像素在缩到 640×640 时全被扔掉，只是白白拖慢取帧。
            // 共享模式没有改格式的权限，只能用摄像头当前的格式。
            if (!shared)
            {
                var format = source.SupportedFormats
                    .Where(f => f.VideoFormat.Width <= 2560 && f.VideoFormat.Height <= 2560)
                    .OrderByDescending(f => (long)f.VideoFormat.Width * f.VideoFormat.Height)
                    .ThenBy(f => f.Subtype.Equals("NV12", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                    .FirstOrDefault();
                if (format is not null)
                {
                    await source.SetFormatAsync(format);
                }
            }

            reader = await capture.CreateFrameReaderAsync(source, MediaEncodingSubtypes.Bgra8);
            reader.AcquisitionMode = MediaFrameReaderAcquisitionMode.Realtime;
            var status = await reader.StartAsync();
            if (status != MediaFrameReaderStartStatus.Success)
            {
                reader.Dispose();
                capture.Dispose();
                return false;
            }

            _capture = capture;
            _reader = reader;
            _openShared = shared;
            return true;
        }
        catch (Exception)
        {
            reader?.Dispose();
            capture.Dispose();
            throw;
        }
    }

    /// <summary>抓一帧。刚开机时前几帧可能是空的，要等一等。</summary>
    private static async Task<(byte[] Pixels, int Width, int Height)?> GrabFrameAsync()
    {
        if (_reader is null)
        {
            return null;
        }

        var deadline = DateTime.UtcNow + FirstFrameTimeout;
        while (DateTime.UtcNow < deadline)
        {
            using var frame = _reader.TryAcquireLatestFrame();
            var bitmap = frame?.VideoMediaFrame?.SoftwareBitmap;
            if (bitmap is not null)
            {
                var width = bitmap.PixelWidth;
                var height = bitmap.PixelHeight;
                var buffer = new Windows.Storage.Streams.Buffer((uint)(width * height * 4));
                bitmap.CopyToBuffer(buffer);
                bitmap.Dispose();
                return (buffer.ToArray(), width, height);
            }

            await Task.Delay(10);
        }

        return null;
    }

    /// <summary>记一次使用时间，并按设置安排空闲关闭。</summary>
    private static void Touch(PickerSettings settings, bool scheduleIdleClose = true)
    {
        _lastUsed = DateTime.UtcNow;

        // 交互式预览期间每帧都在取图，关摄像头由窗口结束时统一安排，这里只续时间。
        if (!scheduleIdleClose)
        {
            return;
        }

        var keepAlive = Math.Clamp(settings.CameraKeepAliveSeconds, 0, 3600);
        _idleTimer?.Dispose();
        _idleTimer = null;

        if (keepAlive <= 0)
        {
            // 不保温：用完立刻关。
            _ = Task.Run(async () =>
            {
                await Gate.WaitAsync();
                try { await ShutdownCameraAsync(); }
                finally { Gate.Release(); }
            });
            return;
        }

        var due = TimeSpan.FromSeconds(keepAlive);
        _idleTimer = new Timer(async _ =>
        {
            await Gate.WaitAsync();
            try
            {
                // 期间又用过就不关，等下一轮。
                if (DateTime.UtcNow - _lastUsed >= due - TimeSpan.FromSeconds(1))
                {
                    await ShutdownCameraAsync();
                }
            }
            catch (Exception)
            {
                // 关不掉就算了，下次再说。
            }
            finally
            {
                Gate.Release();
            }
        }, null, due, Timeout.InfiniteTimeSpan);
    }

    /// <summary>把摄像头关掉，指示灯灭掉。</summary>
    public static async Task ShutdownCameraAsync()
    {
        _idleTimer?.Dispose();
        _idleTimer = null;

        if (_reader is not null)
        {
            try { await _reader.StopAsync(); }
            catch (Exception) { /* 已经停了 */ }

            _reader.Dispose();
            _reader = null;
        }

        _capture?.Dispose();
        _capture = null;
        _openDeviceId = null;
        _openShared = false;
    }

    /// <summary>
    /// Alesco 班级要用摄像头：立即关闭，并在 <see cref="YieldDuration"/> 内不再打开。
    /// </summary>
    /// <remarks>
    /// 截止时间在进锁之前就设好，排队等锁的拍照请求进锁后会直接放弃；
    /// 正在进行的那一次拍完才能关（读帧时不能抽掉摄像头），通常只要一两秒。
    /// 连续收到信号会顺延截止时间。
    /// </remarks>
    public static async Task YieldToAlescoAsync()
    {
        Volatile.Write(ref _yieldUntilTicks, (DateTime.UtcNow + YieldDuration).Ticks);

        try
        {
            await Gate.WaitAsync();
            try
            {
                await ShutdownCameraAsync();
            }
            finally
            {
                Gate.Release();
            }
        }
        catch (Exception)
        {
            // 关不掉也不能把监听线程带崩；截止时间已经生效，不会再打开。
        }
    }

    /// <summary>插件停止时调用：关摄像头、放掉模型。</summary>
    public static async Task DisposeAllAsync()
    {
        await Gate.WaitAsync();
        try
        {
            await ShutdownCameraAsync();
            _model?.Dispose();
            _model = null;
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>
    /// 保存一次抽选的两版照片：A 版是整帧原图，B 版是聚焦抽中者的特写（与展示的人像同源）。
    /// 一次抽多人时 B 版依次为 -B.png、-B2.png、-B3.png……
    /// </summary>
    /// <returns>
    /// 实际写成功的路径。全部失败返回 null；A 版写成功、B 版中途失败时返回已成功的部分，
    /// 这样记录里不会出现「指向一个不存在的图片」的路径。
    /// </returns>
    private static async Task<SavedPhotos?> SavePhotosAsync(byte[] full, int fullWidth, int fullHeight,
        List<(byte[] Pixels, int Width, int Height)> closeups,
        PickerSettings settings, string configFolder)
    {
        SavedPhotos? saved = null;
        try
        {
            var dir = string.IsNullOrWhiteSpace(settings.PhotoSaveDirectory)
                ? Path.Combine(configFolder, "照片")
                : settings.PhotoSaveDirectory.Trim();
            Directory.CreateDirectory(dir);

            // 同一秒连抽时把时间戳往后顺延，避免把上一组 A/B 覆盖掉。
            var stamp = DateTime.Now;
            for (var i = 0; i < 60 && File.Exists(Path.Combine(dir,
                     stamp.ToString("yyyyMMdd-HHmmss") + "-A.png")); i++)
            {
                stamp = stamp.AddSeconds(1);
            }

            var name = stamp.ToString("yyyyMMdd-HHmmss");
            var fullPath = Path.Combine(dir, name + "-A.png");
            await WritePngAsync(fullPath, full, fullWidth, fullHeight);

            var closeupPaths = new List<string>(closeups.Count);
            saved = new SavedPhotos(fullPath, closeupPaths);

            for (var i = 0; i < closeups.Count; i++)
            {
                var (pixels, width, height) = closeups[i];
                var suffix = i == 0 ? "-B.png" : $"-B{i + 1}.png";
                var path = Path.Combine(dir, name + suffix);
                await WritePngAsync(path, pixels, width, height);
                closeupPaths.Add(path);
            }
        }
        catch (Exception)
        {
            // 存不上不影响抽人，也不把没写成的路径记进历史。
        }

        return saved;
    }

    private static async Task WritePngAsync(string path, byte[] bgra, int width, int height)
    {
        await using var file = File.Create(path);
        using var stream = await EncodePngAsync(bgra, width, height);
        await stream.AsStreamForRead().CopyToAsync(file);
    }

    #endregion

    #region 检测

    /// <summary>
    /// 姿态框与人脸框配对：人脸中心落在姿态框内优先认，否则取中心最近的一个。
    /// 姿态框是像素坐标、人脸中心是归一化坐标，这里统一成归一化再比。
    /// </summary>
    private static PoseResult? MatchPose(FaceBox face, IReadOnlyList<PoseResult> poses, int width, int height)
    {
        var (fcx, fcy) = Center(face, width, height);
        PoseResult? match = null;
        var best = double.MaxValue;
        foreach (var pose in poses)
        {
            var pcx = (pose.Box.X + pose.Box.W / 2) / Math.Max(1, width);
            var pcy = (pose.Box.Y + pose.Box.H / 2) / Math.Max(1, height);
            var left = pose.Box.X / Math.Max(1, width);
            var top = pose.Box.Y / Math.Max(1, height);
            var right = (pose.Box.X + pose.Box.W) / Math.Max(1, width);
            var bottom = (pose.Box.Y + pose.Box.H) / Math.Max(1, height);
            var inside = fcx >= left && fcx <= right && fcy >= top && fcy <= bottom;
            var dist = Math.Sqrt((fcx - pcx) * (fcx - pcx) + (fcy - pcy) * (fcy - pcy));
            var metric = inside ? dist * 0.01 : dist;
            if (metric < best)
            {
                best = metric;
                match = pose;
            }
        }
        return match;
    }

    /// <summary>
    /// 姿态优先抽取：把命中「用户开启了优先」姿态的人脸挑出来，只从他们里抽。
    /// 用 DetectAndPickAsync 里已经算好的 poses，不重复推理；没有命中就照常从全体抽。
    /// </summary>
    private static List<FaceBox> ApplyPosePriority(List<FaceBox> faces, List<PoseResult>? poses,
        PickerSettings settings, int width, int height)
    {
        if (!settings.EnablePosePriority || faces.Count == 0 || poses is null || poses.Count == 0)
        {
            return faces;
        }

        var wanted = PoseKind.None;
        if (settings.PosePreferSleeping) wanted |= PoseKind.Sleeping;
        if (settings.PosePreferHeadDown) wanted |= PoseKind.HeadDown;
        if (settings.PosePreferHiding) wanted |= PoseKind.Hiding;
        if (wanted == PoseKind.None)
        {
            return faces;
        }

        var preferred = new List<FaceBox>();
        foreach (var face in faces)
        {
            var match = MatchPose(face, poses, width, height);
            if (match is not null && (match.Kinds & wanted) != 0)
            {
                preferred.Add(face);
            }
        }

        return preferred.Count > 0 ? preferred : faces;
    }

    /// <summary>
    /// 「试拍一次」的姿态展示文案：逐人列出识别到的动作/姿态，没配到姿态框或姿态正常也如实说明。
    /// 只做展示，不影响抽选；模型不可用/未下载时给出可操作的提示。
    /// </summary>
    private static string BuildTrialPoseInfo(List<FaceBox> faces, List<PoseResult>? poses,
        int width, int height)
    {
        if (poses is null)
        {
            var reason = string.IsNullOrEmpty(_poseModelError) ? "姿态模型未就绪" : _poseModelError;
            return $"动作识别：{reason}。请到下方「拍照抽人：姿态优先」里下载姿态模型（约 13 MB）。";
        }

        if (poses.Count == 0)
        {
            return "动作识别：画面里没有识别到人体姿态（模型已就绪，但没检出人）。";
        }

        var lines = new List<string>();
        for (var i = 0; i < faces.Count; i++)
        {
            var match = MatchPose(faces[i], poses, width, height);
            if (match is null)
            {
                lines.Add($"　人 {i + 1}：未匹配到姿态框");
                continue;
            }

            var kinds = new List<string>();
            if (match.Has(PoseKind.Sleeping)) kinds.Add("趴桌/睡觉");
            if (match.Has(PoseKind.HeadDown)) kinds.Add("低头");
            if (match.Has(PoseKind.Hiding)) kinds.Add("躲藏/遮挡");
            var label = kinds.Count > 0 ? string.Join("、", kinds) : "正常（未识别到异常姿态）";
            lines.Add($"　人 {i + 1}：{label}（人体置信度 {match.Score:F2}，可见点 {match.VisiblePoints}/17）");
        }

        var unmatched = Math.Max(0, poses.Count - faces.Count);
        var suffix = unmatched > 0 ? $"（另有 {unmatched} 个姿态框未对应到人脸）" : string.Empty;
        return "动作识别：\n" + (lines.Count > 0 ? string.Join("\n", lines) : "　未检出人脸") + suffix;
    }

    private static List<FaceBox> Detect(byte[] pixels, int width, int height,
        PickerSettings settings, string pluginDirectory)
    {
        if (_modelError is not null)
        {
            throw new InvalidOperationException(_modelError);
        }

        if (_model is null)
        {
            try
            {
                _model = new FaceModel(pluginDirectory);
            }
            catch (Exception ex)
            {
                // 记下来，之后每次都直接报同一个原因，不用反复试着加载。
                _modelError = ex.Message;
                throw;
            }
        }

        var threshold = (float)Math.Clamp(settings.FaceScoreThreshold, 0.05, 0.95);
        var found = _model.Detect(pixels, width, height, threshold);

        // 分块：把画面切成有重叠的小块各检一遍。人特别多、坐得特别远时能多找出一些，
        // 代价是每块一次推理。默认关——实测单次已经够用了。
        if (settings.UseTiledDetection)
        {
            var grid = Math.Clamp(settings.TileGrid, 2, 4);
            foreach (var tile in Tiles(width, height, grid))
            {
                var (cropped, cw, ch) = Crop(pixels, width, height, tile);
                foreach (var face in _model.Detect(cropped, cw, ch, threshold))
                {
                    found.Add(face with { X = face.X + tile.X, Y = face.Y + tile.Y });
                }
            }
        }

        return FaceModel.Merge(found);
    }

    /// <summary>
    /// 把设置里的归一化选区换算成整帧像素框。太小的选区强制留 32×32，
    /// 免得拖了一个两像素宽的框却完全检测不到人。
    /// </summary>
    private static FaceBox? PhotoRegion(PickerSettings settings, int width, int height)
    {
        var left = Math.Clamp(settings.PhotoRegionLeft, 0, 0.98);
        var top = Math.Clamp(settings.PhotoRegionTop, 0, 0.98);
        var right = Math.Clamp(settings.PhotoRegionRight, left + 0.02, 1);
        var bottom = Math.Clamp(settings.PhotoRegionBottom, top + 0.02, 1);
        var x = (int)Math.Round(left * width);
        var y = (int)Math.Round(top * height);
        var w = Math.Min(Math.Max(32, (int)Math.Round(right * width) - x), width - x);
        var h = Math.Min(Math.Max(32, (int)Math.Round(bottom * height) - y), height - y);
        return w >= 32 && h >= 32 ? new FaceBox(x, y, w, h, 0) : null;
    }

    private static IEnumerable<FaceBox> Tiles(int width, int height, int grid)
    {
        const double overlap = 0.2;
        double stepX = width / (double)grid, stepY = height / (double)grid;
        for (var row = 0; row < grid; row++)
        {
            for (var col = 0; col < grid; col++)
            {
                var x = (int)Math.Max(0, col * stepX - stepX * overlap);
                var y = (int)Math.Max(0, row * stepY - stepY * overlap);
                var right = (int)Math.Min(width, (col + 1) * stepX + stepX * overlap);
                var bottom = (int)Math.Min(height, (row + 1) * stepY + stepY * overlap);
                if (right - x > 32 && bottom - y > 32)
                {
                    yield return new FaceBox(x, y, right - x, bottom - y, 0);
                }
            }
        }
    }

    #endregion

    #region 裁切与成图

    /// <summary>把人脸框放大成「头 + 肩」的人像框，并夹回画面范围内。</summary>
    private static FaceBox Expand(FaceBox face, int width, int height, PickerSettings settings)
    {
        var targetWidth = (int)(face.Width * Math.Clamp(settings.CropWidthFactor, 1.0, 4.0));
        var targetHeight = (int)(face.Height * Math.Clamp(settings.CropHeightFactor, 1.0, 5.0));

        var centerX = face.X + face.Width / 2;
        // 纵向中心往下挪一点：人脸框基本只框住脸，多出来的高度该给肩膀而不是头顶上的空气。
        var centerY = face.Y + (int)(face.Height * 0.62);

        var x = Math.Clamp(centerX - targetWidth / 2, 0, Math.Max(0, width - 1));
        var y = Math.Clamp(centerY - targetHeight / 2, 0, Math.Max(0, height - 1));
        return new FaceBox(x, y,
            Math.Max(1, Math.Min(targetWidth, width - x)),
            Math.Max(1, Math.Min(targetHeight, height - y)), face.Score);
    }

    private static (byte[] Pixels, int Width, int Height) Crop(byte[] pixels, int width, int height, FaceBox area)
    {
        var w = Math.Clamp(area.Width, 1, width - area.X);
        var h = Math.Clamp(area.Height, 1, height - area.Y);
        var result = new byte[w * h * 4];
        for (var y = 0; y < h; y++)
        {
            Array.Copy(pixels, ((area.Y + y) * width + area.X) * 4, result, y * w * 4, w * 4);
        }

        return (result, w, h);
    }

    private static async Task<Bitmap?> CropAsync(byte[] pixels, int width, int height, FaceBox area)
    {
        try
        {
            var (cropped, w, h) = Crop(pixels, width, height, area);
            return await ToAvaloniaBitmapAsync(cropped, w, h);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>整帧缩略图 + 检测框，给设置页核对用。</summary>
    private static async Task<Bitmap?> RenderAnnotatedAsync(byte[] pixels, int width, int height,
        List<FaceBox> boxes)
    {
        try
        {
            var copy = (byte[])pixels.Clone();

            void Plot(int x, int y)
            {
                if (x < 0 || y < 0 || x >= width || y >= height)
                {
                    return;
                }

                var o = (y * width + x) * 4;
                copy[o] = 0x40;
                copy[o + 1] = 0xFF;
                copy[o + 2] = 0x40;
                copy[o + 3] = 0xFF;
            }

            // 线宽跟着分辨率走，不然 1080p 上一像素的框根本看不见。
            var thickness = Math.Max(1, width / 640);
            foreach (var b in boxes)
            {
                for (var t = 0; t < thickness; t++)
                {
                    for (var x = b.X; x <= b.Right; x++)
                    {
                        Plot(x, b.Y + t);
                        Plot(x, b.Bottom - t);
                    }

                    for (var y = b.Y; y <= b.Bottom; y++)
                    {
                        Plot(b.X + t, y);
                        Plot(b.Right - t, y);
                    }
                }
            }

            var scale = Math.Min(1.0, AnnotatedMaxSide / (double)Math.Max(width, height));
            using var stream = await EncodePngAsync(copy, width, height);
            var memory = new MemoryStream();
            await stream.AsStreamForRead().CopyToAsync(memory);
            memory.Position = 0;
            return scale < 1.0
                ? Bitmap.DecodeToWidth(memory, Math.Max(1, (int)(width * scale)))
                : new Bitmap(memory);
        }
        catch (Exception)
        {
            return null;
        }
    }

    #region 别老抽到同一个人

    /// <summary>
    /// 最近抽中的人脸中心，按画面归一化。
    /// </summary>
    /// <remarks>
    /// 只在内存里留着：摄像头一挪、人一换座位，这些坐标就没意义了，
    /// 存进配置反而会把过时的回避带到下一次开机。
    /// </remarks>
    private static readonly List<(double X, double Y)> Recent = [];

    /// <summary>认成同一个人的距离。按画面对角线的比例算。</summary>
    private const double SameFaceDistance = 0.045;

    /// <summary>
    /// 从检出的人脸里挑一个，尽量避开最近抽过的那几个。
    /// </summary>
    /// <remarks>
    /// 避开之后如果一个都不剩（人本来就少、或者回避设得太多），就退回全体重挑——
    /// 宁可重复也不能抽不出人。
    /// </remarks>
    private static FaceBox Choose(List<FaceBox> faces, int width, int height,
        PickerSettings settings)
    {
        var avoid = Math.Max(0, settings.PhotoAvoidRecent);

        lock (Recent)
        {
            while (Recent.Count > avoid)
            {
                Recent.RemoveAt(0);
            }

            var pool = avoid == 0
                ? faces
                : faces.Where(f => !Recent.Any(r => Near(r, Center(f, width, height)))).ToList();

            if (pool.Count == 0)
            {
                pool = faces;
                Recent.Clear();
            }

            var picked = pool[RandomNumberGenerator.GetInt32(pool.Count)];

            if (avoid > 0)
            {
                Recent.Add(Center(picked, width, height));
                while (Recent.Count > avoid)
                {
                    Recent.RemoveAt(0);
                }
            }

            return picked;
        }
    }

    /// <summary>
    /// 一次挑出互不重复的几张脸。逐个把抽中的从池子里移除，避免同一帧里出现两张一样的脸。
    /// </summary>
    private static List<FaceBox> ChooseMany(List<FaceBox> faces, int width, int height,
        PickerSettings settings, int count)
    {
        var pool = faces.ToList();
        var result = new List<FaceBox>(count);
        for (var i = 0; i < count && pool.Count > 0; i++)
        {
            var picked = Choose(pool, width, height, settings);
            result.Add(picked);
            // FaceBox 是 record，值相等就认作同一张脸；这里只移除一个，不影响后面重抽。
            pool.Remove(picked);
        }

        return result;
    }

    private static (double X, double Y) Center(FaceBox face, int width, int height) =>
        (width <= 0 ? 0 : (face.X + face.Width / 2.0) / width,
         height <= 0 ? 0 : (face.Y + face.Height / 2.0) / height);

    private static bool Near((double X, double Y) a, (double X, double Y) b) =>
        Math.Sqrt(Math.Pow(a.X - b.X, 2) + Math.Pow(a.Y - b.Y, 2)) < SameFaceDistance;

    /// <summary>换了摄像头或者手动要求重来时清掉回避记录。</summary>
    public static void ForgetRecent()
    {
        lock (Recent)
        {
            Recent.Clear();
        }
    }

    #endregion

    private static async Task<InMemoryRandomAccessStream> EncodePngAsync(byte[] bgra, int width, int height)
    {
        var stream = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight,
            (uint)width, (uint)height, 96, 96, bgra);
        await encoder.FlushAsync();
        stream.Seek(0);
        return stream;
    }

    private static async Task<Bitmap?> ToAvaloniaBitmapAsync(byte[] bgra, int width, int height,
        int maxWidth = 0)
    {
        try
        {
            using var stream = await EncodePngAsync(bgra, width, height);
            var memory = new MemoryStream();
            await stream.AsStreamForRead().CopyToAsync(memory);
            memory.Position = 0;
            if (maxWidth > 0 && width > maxWidth)
            {
                return Bitmap.DecodeToWidth(memory, maxWidth);
            }

            return new Bitmap(memory);
        }
        catch (Exception)
        {
            return null;
        }
    }

    #endregion
}
