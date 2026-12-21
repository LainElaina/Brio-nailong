using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Brio.Capabilities.Core;
using Brio.Core;
using Brio.Entities.Core;
using Brio.Game.Actor.Extensions;
using Brio.Game.Camera;
using Brio.Game.Core;
using Brio.Game.VFX;
using Brio.Game.World;
using Brio.Game.WorldObjects;
using Brio.Game.WorldObjects.Objects;
using Brio.UI;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using Lumina.Data.Files;
using Lumina.Data.Parsing;

namespace Brio.Capabilities.World;

public class BulkThumbnailCapability : Capability
{
    private struct RECT
    {
        public int Left;

        public int Top;

        public int Right;

        public int Bottom;
    }

    private enum SgbBoundsProbeKind
    {
        PointerInvalid,
        GraphicsMissing,
        BoundsZero,
        BoundsOk
    }

    private readonly record struct SgbBoundsProbe(SgbBoundsProbeKind Kind, (Vector3 size, Vector3 center)? Bounds, int ChildInstances, int ChildrenValid, int ChildrenWithGraphics, int ChildrenInvalidPointers, int ChildrenDegenerate, int ChildrenSkipped, int ChildrenNotReadyModel, bool Truncated, bool Ready)
    {
        public static SgbBoundsProbe InvalidPointer()
        {
            return new SgbBoundsProbe(SgbBoundsProbeKind.PointerInvalid, null, 0, 0, 0, 0, 0, 0, 0, Truncated: false, Ready: false);
        }

        public string Describe()
        {
            string text = $"子实例={ChildInstances} 有效={ChildrenValid} 无效={ChildrenInvalidPointers} 未加载={ChildrenNotReadyModel} 跳过={ChildrenSkipped} 有graphics={ChildrenWithGraphics} 退化={ChildrenDegenerate} IsReady={Ready}";
            string text2 = (Truncated ? " 已达子实例扫描上限" : string.Empty);
            return Kind switch
            {
                SgbBoundsProbeKind.PointerInvalid => "指针不可用（不是 FurnitureObject / SGL=null / 实例失效）",
                SgbBoundsProbeKind.GraphicsMissing => "未就绪(指针/包围盒资源不可用) " + text + text2,
                SgbBoundsProbeKind.BoundsZero => "尺寸为0(退化) " + text + text2,
                _ => "读到有效包围盒 " + text + text2,
            };
        }
    }

    private readonly record struct SgbCameraFrame(float Distance, float FoV, Vector3 Pivot, Vector3 Right, Vector3 Up, float TargetFill);

    private readonly record struct SgbContentProbe(Rectangle Box, int FrameWidth, int FrameHeight)
    {
        public float Fill
        {
            get
            {
                if (FrameHeight <= 0)
                {
                    return 0f;
                }
                return MathF.Sqrt((float)Box.Width * (float)Box.Width + (float)Box.Height * (float)Box.Height) / (float)FrameHeight;
            }
        }

        public bool TouchesEdge
        {
            get
            {
                if (Box.Left > 1 && Box.Top > 1 && Box.Right < FrameWidth - 2)
                {
                    return Box.Bottom >= FrameHeight - 2;
                }
                return true;
            }
        }

        public Vector2 CenterOffset
        {
            get
            {
                if (FrameWidth <= 0 || FrameHeight <= 0)
                {
                    return Vector2.Zero;
                }
                return new Vector2((((float)Box.Left + (float)Box.Width * 0.5f) / (float)FrameWidth - 0.5f) * 2f, (((float)Box.Top + (float)Box.Height * 0.5f) / (float)FrameHeight - 0.5f) * 2f);
            }
        }
    }

    private readonly WorldObjectService _worldObjectService;

    private readonly VirtualCameraManager _cameraManager;

    private readonly IDataManager _dataManager;

    private readonly IFramework _framework;

    private readonly IObjectTable _objectTable;

    private readonly EnvironmentService _environmentService;

    private readonly TimeService _timeService;

    private EnvironmentGuard? _environmentGuard;

    private CancellationTokenSource? _cts;

    private readonly List<string> _failedPaths;

    private readonly List<string> _allAnglesInvisiblePaths;

    private readonly List<string> _emptyBboxPaths;

    private readonly List<Bitmap?> _referenceImages;

    private readonly Dictionary<string, string> _outputNameMap;

    private int _nameDisambiguatedCount;

    private const uint PW_CLIENTONLY = 1u;

    private const uint PW_RENDERFULLCONTENT = 2u;

    private const int SgbBoundsProbeMaxAttempts = 10;

    private const int SgbBoundsProbeFramesPerAttempt = 3;

    private const int SgbScreenFitMaxSteps = 8;

    private const float SgbScreenFitMinScale = 0.0002f;

    private const float SgbScreenFitMaxScale = 8f;

    private const int SgbScreenDiffTolerance = 16;

    private const float SgbFallbackDefaultScale = 0.05f;

    private bool _sgbUsedScreenFallback;

    private const int BlackFramePixelTolerance = 8;

    private const double BlackFrameMaxContentFraction = 0.0002;

    private const int WakeUpMaxAttempts = 3;

    private const int WakeUpHideFrames = 2;

    private const int WakeUpShowFrames = 3;

    public bool KeepEnvironmentLocked { get; set; } = true;

    public List<string> Paths { get; } = new List<string>();

    public string OutputDirectory { get; set; } = string.Empty;

    public bool IsGenerating { get; private set; }

    public bool IsCapturingReference { get; private set; }

    public int ProcessedCount { get; private set; }

    public int TotalCount { get; private set; }

    public int FailCount { get; private set; }

    public string CurrentPath { get; private set; } = string.Empty;

    public bool HasReferenceImages { get; private set; }

    public bool HideBrioOnGenerate { get; set; } = true;

    public float CurrentCameraDistance => _cameraManager.CurrentCamera?.Zoom ?? 2.5f;

    public float FillRatio { get; set; } = 0.35f;

    public Vector3 CenterOffset { get; set; } = Vector3.Zero;

    public List<Vector2> CameraAngles { get; }

    public float SimilarityMin { get; set; }

    public float SimilarityMax { get; set; }

    public bool SaveAllAnglesOnInvisible { get; set; }

    public bool WakeUpOnBlackFrame { get; set; }

    private EnvironmentGuard? Guard
    {
        get
        {
            if (!KeepEnvironmentLocked)
            {
                return null;
            }
            return _environmentGuard ?? (_environmentGuard = new EnvironmentGuard(_environmentService, _timeService, _framework));
        }
    }

    public OutputNameMode OutputNameMode { get; set; }

    public string OutputNameListFile { get; set; }

    [DllImport("user32.dll")]
    private static extern bool PrintWindow(nint hwnd, nint hdcBlt, uint nFlags);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(nint hWnd, out RECT lpRect);

    public BulkThumbnailCapability(Entity parent, WorldObjectService worldObjectService, VirtualCameraManager cameraManager, IDataManager dataManager, IFramework framework, IObjectTable objectTable, EnvironmentService environmentService, TimeService timeService) : base(parent)
    {
        int num = 20;
        List<Vector2> list = new List<Vector2>(num);
        CollectionsMarshal.SetCount(list, num);
        Span<Vector2> span = CollectionsMarshal.AsSpan(list);
        span[0] = new Vector2((float)Math.PI * -2f / 9f, -(float)Math.PI / 9f);
        span[1] = new Vector2(-(float)Math.PI / 9f, -(float)Math.PI / 9f);
        span[2] = new Vector2(0f, -(float)Math.PI / 9f);
        span[3] = new Vector2((float)Math.PI / 9f, -(float)Math.PI / 9f);
        span[4] = new Vector2((float)Math.PI * 2f / 9f, -(float)Math.PI / 9f);
        span[5] = new Vector2((float)Math.PI * -2f / 9f, 0f);
        span[6] = new Vector2(-(float)Math.PI / 9f, 0f);
        span[7] = new Vector2(0f, 0f);
        span[8] = new Vector2((float)Math.PI / 9f, 0f);
        span[9] = new Vector2((float)Math.PI * 2f / 9f, 0f);
        span[10] = new Vector2((float)Math.PI * -2f / 9f, (float)Math.PI / 9f);
        span[11] = new Vector2(-(float)Math.PI / 9f, (float)Math.PI / 9f);
        span[12] = new Vector2(0f, (float)Math.PI / 9f);
        span[13] = new Vector2((float)Math.PI / 9f, (float)Math.PI / 9f);
        span[14] = new Vector2((float)Math.PI * 2f / 9f, (float)Math.PI / 9f);
        span[15] = new Vector2((float)Math.PI * -2f / 9f, (float)Math.PI * 2f / 9f);
        span[16] = new Vector2(-(float)Math.PI / 9f, (float)Math.PI * 2f / 9f);
        span[17] = new Vector2(0f, (float)Math.PI * 2f / 9f);
        span[18] = new Vector2((float)Math.PI / 9f, (float)Math.PI * 2f / 9f);
        span[19] = new Vector2((float)Math.PI * 2f / 9f, (float)Math.PI * 2f / 9f);
        CameraAngles = list;
        SimilarityMax = 0.9f;
        WakeUpOnBlackFrame = true;
        _failedPaths = new List<string>();
        _allAnglesInvisiblePaths = new List<string>();
        _emptyBboxPaths = new List<string>();
        _referenceImages = new List<Bitmap?>();
        _outputNameMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        OutputNameListFile = string.Empty;
        _worldObjectService = worldObjectService;
        _cameraManager = cameraManager;
        _dataManager = dataManager;
        _framework = framework;
        _objectTable = objectTable;
        _environmentService = environmentService;
        _timeService = timeService;
    }

    public void AddManualPath(string path) => AddPaths([path]);

    public void AddPaths(IEnumerable<string> paths)
    {
        if (IsGenerating || IsCapturingReference) return;
        var seen = new HashSet<string>(Paths, StringComparer.OrdinalIgnoreCase);
        foreach (var input in paths)
        {
            var path = input.Trim().Replace('\\', '/');
            if (path.StartsWith('#') || path.Contains("..") || path.StartsWith('/') ||
                path.IndexOfAny([':', '"', '\0', '*', '?', '|', '<', '>']) >= 0) continue;
            if ((path.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".sgb", StringComparison.OrdinalIgnoreCase)) && seen.Add(path)) Paths.Add(path);
        }
    }

    public void LoadPathsFromFile(string filePath)
    {
        try { AddPaths(File.ReadLines(filePath)); }
        catch (Exception ex) { Brio.Log.Error(ex, $"无法读取路径清单：{filePath}"); }
    }

    public void RemovePath(string path)
    {
        Paths.Remove(path);
    }

    public void ClearPaths()
    {
        Paths.Clear();
    }

    public void StartGeneration()
    {
        if (_worldObjectService.CanCapture && !IsCapturingReference && !IsGenerating && Paths.Count != 0 && !string.IsNullOrWhiteSpace(OutputDirectory))
        {
            _cts = new CancellationTokenSource();
            IsGenerating = true;
            ProcessedCount = 0;
            FailCount = 0;
            TotalCount = Paths.Count;
            _failedPaths.Clear();
            _allAnglesInvisiblePaths.Clear();
            _emptyBboxPaths.Clear();
            if (HideBrioOnGenerate)
            {
                UIManager.Instance.TemporarilyHideAllOpenWindows();
            }
            _ = RunGenerationAsync(_cts.Token);
        }
    }

    public void Cancel()
    {
        _cts?.Cancel();
    }

    private async Task RunGenerationAsync(CancellationToken token)
    {
        var camera = _cameraManager.CurrentCamera;
        var originalAngle = camera?.Angle;
        try
        {
            await Task.Delay(1000, token);
            Directory.CreateDirectory(OutputDirectory);
            BuildOutputNameMap();
            List<string> paths = new List<string>(Paths);
            List<Vector2> angles = new List<Vector2>(CameraAngles);
            await CaptureEnvironmentBaselineAsync();
            foreach (string path in paths)
            {
                if (token.IsCancellationRequested)
                {
                    break;
                }
                CurrentPath = path;
                await VerifyEnvironmentBeforePathAsync(path);
                try
                {
                    bool flag = IsSgbPath(path);
                    (Vector3, Vector3)? mdlBbox = (flag ? (((Vector3, Vector3)?)null) : GetBoundingBoxFromMdl(path));
                    if (!mdlBbox.HasValue && !flag)
                    {
                        _emptyBboxPaths.Add(path);
                        ProcessedCount++;
                        continue;
                    }
                    await GenerateThumbnailForPath(path, mdlBbox, angles, token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception exception)
                {
                    Brio.Log.Error(exception, "BulkThumbnail: Failed for path: " + path);
                    FailCount++;
                    _failedPaths.Add(path);
                }
                ProcessedCount++;
            }
        }
        finally
        {
            await _framework.RunOnFrameworkThread(() =>
            {
                if (_worldObjectService.CanCapture && originalAngle.HasValue && camera is { IsActiveCamera: true }
                    && ReferenceEquals(camera, _cameraManager.CurrentCamera)) camera.Angle = originalAngle.Value;
            });
            IsGenerating = false;
            CurrentPath = string.Empty;
            _cts?.Dispose();
            _cts = null;
            if (HideBrioOnGenerate)
            {
                UIManager.Instance.ReopenAllTemporarilyHiddenWindows();
            }
            ExportFailedPaths();
            ExportOutputNameMap();
            await FinishEnvironmentGuardAsync();
        }
    }

    private async Task CaptureEnvironmentBaselineAsync()
    {
        _ = 1;
        try
        {
            EnvironmentGuard? guard = Guard;
            if (guard == null)
            {
                Brio.Log.Info("[环境守护] 未启用（「拍摄期间锁定环境」已关闭），不记录基准、不写回环境");
                return;
            }
            await guard.CaptureAsync();
            if (guard.Active)
            {
                IPluginLog log = Brio.Log;
                log.Info("[环境守护] 已记录基准: " + await guard.DescribeAsync());
            }
            else
            {
                Brio.Log.Warning("[环境守护] 记录基准失败（取不到环境管理器），本轮不锁定环境，拍摄继续");
            }
        }
        catch (Exception exception)
        {
            Brio.Log.Error(exception, "[环境守护] 记录基准时出错（拍摄继续）");
        }
    }

    private async Task VerifyEnvironmentBeforePathAsync(string path)
    {
        try
        {
            EnvironmentGuard? guard = Guard;
            if (guard != null && guard.Active && await guard.VerifyAndRestoreAsync())
            {
                Brio.Log.Warning($"[环境守护] 检测到环境被重置，已恢复（第 {ProcessedCount + 1} 条 path={path} 恢复内容={guard.LastChangedSections} 累计={guard.RestoreCount} 次）");
            }
        }
        catch (Exception exception)
        {
            Brio.Log.Error(exception, "[环境守护] 路径前比对环境时出错（拍摄继续）path=" + path);
        }
    }

    private async Task FinishEnvironmentGuardAsync()
    {
        try
        {
            EnvironmentGuard? environmentGuard = _environmentGuard;
            if (environmentGuard != null)
            {
                if (!environmentGuard.Active)
                {
                    Brio.Log.Info("[环境守护] 本轮没有可用基准，环境未被改动");
                    return;
                }
                IPluginLog log = Brio.Log;
                object arg = environmentGuard.RestoreCount;
                log.Info($"[环境守护] 本轮结束：累计恢复 {arg} 次，当前状态: {await environmentGuard.DescribeAsync()}；" + "不主动恢复（基准即用户开跑时的背景，保持即可）");
            }
        }
        catch (Exception exception)
        {
            Brio.Log.Error(exception, "[环境守护] 收尾记录环境状态时出错");
        }
    }

    private async Task GenerateThumbnailForPath(string path, (Vector3 size, Vector3 center)? mdlBbox, List<Vector2> angles, CancellationToken token)
    {
        bool isSgb = IsSgbPath(path);
        WorldObject? obj;
        if (isSgb)
        {
            obj = await _worldObjectService.SpawnFurnitureAsync(path, suppressNativeAppearance: true);
            if (obj is FurnitureObject furnitureObject)
            {
                furnitureObject.SuppressNativeAppearance = true;
            }
        }
        else
        {
            obj = await _worldObjectService.SpawnBgObjectAsync(path);
        }
        if (obj == null)
        {
            FailCount++;
            _failedPaths.Add(path);
            return;
        }
        obj.IsEphemeral = true;
        try
        {
            if (!obj.IsValid)
            {
                FailCount++;
                _failedPaths.Add(path);
                return;
            }
            (Vector3, Vector3)? tuple = mdlBbox;
            if (isSgb)
            {
                tuple = await WaitForSgbBoundsAsync(obj, path, token);
                if (!tuple.HasValue)
                {
                    tuple = await FitSgbByScreenDiffAsync(obj, path, token);
                }
                if (!tuple.HasValue)
                {
                    _emptyBboxPaths.Add(path);
                    Brio.Log.Warning($"[BulkThumbnail] SGB包围盒重试后仍为空，且画面差值取景也测不到内容 → 记入 empty_bbox: {path} 类型={obj.ObjectType}");
                    return;
                }
            }
            if (!tuple.HasValue)
            {
                _emptyBboxPaths.Add(path);
                return;
            }
            (Vector3, Vector3) value = tuple.Value;
            Vector3 objectSize = value.Item1;
            Vector3 center = value.Item2;
            float diagonal = MathF.Sqrt(objectSize.X * objectSize.X + objectSize.Y * objectSize.Y + objectSize.Z * objectSize.Z);
            float num = await _framework.RunOnFrameworkThread(() => _cameraManager.CurrentCamera?.Zoom ?? 2.5f);
            float num2 = FillRatio * num;
            float scaleFactor = ((diagonal > 0f) ? (2f * num2 / diagonal) : 1f);
            Brio.Log.Info($"[BulkThumbnail] {path} 类型={obj.ObjectType} 包围盒=({objectSize.X:F3},{objectSize.Y:F3},{objectSize.Z:F3}) 对角={diagonal:F3} 中心=({center.X:F2},{center.Y:F2},{center.Z:F2}) 来源={((!isSgb) ? "MDL文件" : (_sgbUsedScreenFallback ? "SGB画面差值反推" : "SGB引擎并集"))}");
            Vector3 framingCenter = center;
            if (isSgb)
            {
                Vector3 vector = await _framework.RunOnFrameworkThread(() => obj.GetTransform().Position);
                Vector3 vector2 = center - vector;
                bool flag = vector2.LengthSquared() < center.LengthSquared();
                framingCenter = (flag ? vector2 : center);
                Brio.Log.Debug($"[BulkThumbnail] SGB 中心坐标系探针: spawn=({vector.X:F2},{vector.Y:F2},{vector.Z:F2}) center=({center.X:F2},{center.Y:F2},{center.Z:F2}) 采用相对偏移={flag}");
            }
            await _framework.RunOnFrameworkThread(() =>
            {
                Transform transform = obj.GetTransform();
                IPlayerCharacter? localPlayer = _objectTable.LocalPlayer;
                if (localPlayer != null)
                {
                    Vector3 vector3 = localPlayer.Position;
                    unsafe
                    {
                        var drawObject = localPlayer.GetDrawObject<DrawObject>();
                        if (drawObject != null) vector3.Y = drawObject->Object.Position.Y;
                    }
                    transform.Position = vector3 - framingCenter * scaleFactor + CenterOffset;
                }
                else
                {
                    transform.Position = transform.Position - framingCenter * scaleFactor + CenterOffset;
                }
                transform.Scale = new Vector3(scaleFactor, scaleFactor, scaleFactor);
                obj.SetTransform(transform);
                if (angles.Count > 0)
                {
                    VirtualCamera? currentCamera = _cameraManager.CurrentCamera;
                    if (currentCamera != null && currentCamera.IsActiveCamera && !currentCamera.IsFreeCamera)
                    {
                        currentCamera.Angle = angles[0];
                    }
                }
            });
            await WaitFrames(3, token);
            await WakeUpIfBlackFrameAsync(obj, path, token);
            bool saved = false;
            for (int angleIdx = 0; angleIdx < angles.Count; angleIdx++)
            {
                token.ThrowIfCancellationRequested();
                if (angleIdx > 0)
                {
                    int idx = angleIdx;
                    await _framework.RunOnFrameworkThread(() =>
                    {
                        VirtualCamera? currentCamera = _cameraManager.CurrentCamera;
                        if (currentCamera != null && currentCamera.IsActiveCamera && !currentCamera.IsFreeCamera)
                        {
                            currentCamera.Angle = angles[idx];
                        }
                    });
                    await WaitFrames(3, token);
                }
                Bitmap? bitmap = CaptureToMemory();
                if (bitmap != null)
                {
                    bool flag2 = true;
                    if (HasReferenceImages && angleIdx < _referenceImages.Count && _referenceImages[angleIdx] is { } referenceImage)
                    {
                        float num3 = CalculateSimilarity(bitmap, referenceImage);
                        flag2 = num3 >= SimilarityMin && num3 <= SimilarityMax;
                    }
                    if (flag2)
                    {
                        string text = OutputNameFor(path);
                        SaveBitmap(bitmap, Path.Combine(OutputDirectory, text + ".png"));
                        bitmap.Dispose();
                        saved = true;
                        break;
                    }
                    bitmap.Dispose();
                }
            }
            if (!saved)
            {
                _allAnglesInvisiblePaths.Add(path);
                if (_sgbUsedScreenFallback)
                {
                    if (angles.Count > 0)
                    {
                        await _framework.RunOnFrameworkThread(() =>
                        {
                            VirtualCamera? currentCamera = _cameraManager.CurrentCamera;
                            if (currentCamera != null && currentCamera.IsActiveCamera && !currentCamera.IsFreeCamera)
                            {
                                currentCamera.Angle = angles[0];
                            }
                        });
                        await WaitFrames(3, token);
                    }
                    Bitmap? bitmap2 = CaptureToMemory();
                    if (bitmap2 != null)
                    {
                        string text2 = OutputNameFor(path);
                        SaveBitmap(bitmap2, Path.Combine(OutputDirectory, text2 + ".png"));
                        bitmap2.Dispose();
                        Brio.Log.Info("[BulkThumbnail] 兜底取景直出（可见性判定未通过，仍保存一张）: " + path);
                    }
                }
                if (SaveAllAnglesOnInvisible)
                {
                    string path2 = OutputNameFor(path);
                    string allAnglesDir = Path.Combine(OutputDirectory, path2);
                    Directory.CreateDirectory(allAnglesDir);
                    for (int angleIdx = 0; angleIdx < angles.Count; angleIdx++)
                    {
                        token.ThrowIfCancellationRequested();
                        int idx2 = angleIdx;
                        await _framework.RunOnFrameworkThread(() =>
                        {
                            VirtualCamera? currentCamera = _cameraManager.CurrentCamera;
                            if (currentCamera != null && currentCamera.IsActiveCamera && !currentCamera.IsFreeCamera)
                            {
                                currentCamera.Angle = angles[idx2];
                            }
                        });
                        await WaitFrames(3, token);
                        Bitmap? bitmap3 = CaptureToMemory();
                        if (bitmap3 != null)
                        {
                            SaveBitmap(bitmap3, Path.Combine(allAnglesDir, $"angle_{angleIdx:D2}.png"));
                            bitmap3.Dispose();
                        }
                    }
                }
            }
            await WaitFrames(2, token);
        }
        finally
        {
            _worldObjectService.Destroy(obj);
        }
    }

    public async Task CaptureReferenceImagesAsync()
    {
        if (!_worldObjectService.CanCapture || IsCapturingReference || IsGenerating)
        {
            return;
        }
        var camera = _cameraManager.CurrentCamera;
        var originalAngle = camera?.Angle;
        IsCapturingReference = true;
        UIManager.Instance.TemporarilyHideAllOpenWindows();
        try
        {
            await Task.Delay(1000);
            List<Vector2> angles = new List<Vector2>(CameraAngles);
            foreach (Bitmap? referenceImage in _referenceImages)
            {
                referenceImage?.Dispose();
            }
            _referenceImages.Clear();
            for (int i = 0; i < angles.Count; i++)
            {
                int idx = i;
                await _framework.RunOnFrameworkThread(() =>
                {
                    VirtualCamera? currentCamera = _cameraManager.CurrentCamera;
                    if (currentCamera != null && currentCamera.IsActiveCamera && !currentCamera.IsFreeCamera)
                    {
                        currentCamera.Angle = angles[idx];
                    }
                });
                await WaitFrames(3);
                Bitmap? bitmap = CaptureToMemory();
                _referenceImages.Add(bitmap);
                if (bitmap != null && !string.IsNullOrWhiteSpace(OutputDirectory))
                {
                    try
                    {
                        string text = Path.Combine(OutputDirectory, "reference");
                        Directory.CreateDirectory(text);
                        SaveBitmap(bitmap, Path.Combine(text, $"angle_{i:D2}.png"));
                    }
                    catch (Exception exception)
                    {
                        Brio.Log.Error(exception, $"BulkThumbnail: Failed to save reference image {i}");
                    }
                }
            }
            HasReferenceImages = _referenceImages.Count > 0 && _referenceImages[0] != null;
        }
        catch (Exception exception2)
        {
            Brio.Log.Error(exception2, "BulkThumbnail: Failed to capture reference images");
        }
        finally
        {
            await _framework.RunOnFrameworkThread(() =>
            {
                if (_worldObjectService.CanCapture && originalAngle.HasValue && camera is { IsActiveCamera: true }
                    && ReferenceEquals(camera, _cameraManager.CurrentCamera)) camera.Angle = originalAngle.Value;
            });
            IsCapturingReference = false;
            UIManager.Instance.ReopenAllTemporarilyHiddenWindows();
        }
    }

    public void LoadReferenceImagesFromDisk()
    {
        if (string.IsNullOrWhiteSpace(OutputDirectory))
        {
            return;
        }
        string path = Path.Combine(OutputDirectory, "reference");
        if (!Directory.Exists(path))
        {
            return;
        }
        List<string> list = (from f in Directory.GetFiles(path, "angle_*.png")
            orderby f
            select f).ToList();
        if (list.Count != CameraAngles.Count)
        {
            Brio.Log.Warning($"BulkThumbnail: Reference image count ({list.Count}) does not match angle count ({CameraAngles.Count}), skipping load.");
            return;
        }
        foreach (Bitmap? referenceImage in _referenceImages)
        {
            referenceImage?.Dispose();
        }
        _referenceImages.Clear();
        foreach (string item in list)
        {
            try
            {
                _referenceImages.Add(new Bitmap(item));
            }
            catch (Exception exception)
            {
                Brio.Log.Error(exception, "BulkThumbnail: Failed to load reference image: " + item);
                _referenceImages.Add(null);
            }
        }
        HasReferenceImages = _referenceImages.Count > 0 && _referenceImages[0] != null;
    }

    private Task WaitFrames(int frames, CancellationToken token = default)
    {
        return _framework.RunOnTick(() =>
        {
            token.ThrowIfCancellationRequested();
            if (!_worldObjectService.CanCapture) throw new OperationCanceledException("已退出集体动作");
        }, default, frames, token);
    }

    private Bitmap? CaptureToMemory()
    {
        try
        {
            nint mainWindowHandle = Process.GetCurrentProcess().MainWindowHandle;
            if (mainWindowHandle == IntPtr.Zero)
            {
                return null;
            }
            GetClientRect(mainWindowHandle, out var lpRect);
            int num = lpRect.Right - lpRect.Left;
            int num2 = lpRect.Bottom - lpRect.Top;
            if (num <= 0 || num2 <= 0)
            {
                return null;
            }
            Bitmap bitmap = new Bitmap(num, num2, PixelFormat.Format32bppArgb);
            using Graphics graphics = Graphics.FromImage(bitmap);
            nint hdc = graphics.GetHdc();
            bool flag = PrintWindow(mainWindowHandle, hdc, 3u);
            graphics.ReleaseHdc(hdc);
            if (!flag)
            {
                bitmap.Dispose();
                return null;
            }
            return bitmap;
        }
        catch (Exception exception)
        {
            Brio.Log.Error(exception, "BulkThumbnail: Failed to capture screenshot");
            return null;
        }
    }

    private void SaveBitmap(Bitmap src, string outputPath)
    {
        try
        {
            src.Save(outputPath, ImageFormat.Png);
        }
        catch (Exception exception)
        {
            Brio.Log.Error(exception, "BulkThumbnail: Failed to save bitmap to " + outputPath);
        }
    }

    private static float CalculateSimilarity(Bitmap a, Bitmap b)
    {
        int width = Math.Min(a.Width, b.Width);
        int num = Math.Min(a.Height, b.Height);
        Rectangle rect = new Rectangle(0, 0, width, num);
        BitmapData bitmapData = a.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        BitmapData bitmapData2 = b.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            byte[] array = new byte[Math.Abs(bitmapData.Stride) * num];
            byte[] array2 = new byte[Math.Abs(bitmapData2.Stride) * num];
            Marshal.Copy(bitmapData.Scan0, array, 0, array.Length);
            Marshal.Copy(bitmapData2.Scan0, array2, 0, array2.Length);
            int num2 = array.Length / 16;
            int num3 = 0;
            for (int i = 0; i < array.Length - 3; i += 16)
            {
                if (Math.Abs(array[i] - array2[i]) <= 15 && Math.Abs(array[i + 1] - array2[i + 1]) <= 15 && Math.Abs(array[i + 2] - array2[i + 2]) <= 15)
                {
                    num3++;
                }
            }
            return (num2 > 0) ? ((float)num3 / (float)num2) : 1f;
        }
        finally
        {
            a.UnlockBits(bitmapData);
            b.UnlockBits(bitmapData2);
        }
    }

    private (Vector3 size, Vector3 center)? GetBoundingBoxFromMdl(string path)
    {
        try
        {
            MdlFile? file = _dataManager.GetFile<MdlFile>(path);
            if (file == null)
            {
                return null;
            }
            MdlStructs.BoundingBoxStruct boundingBoxes = file.BoundingBoxes;
            Vector3 vector = new Vector3(boundingBoxes.Min[0], boundingBoxes.Min[1], boundingBoxes.Min[2]);
            Vector3 vector2 = new Vector3(boundingBoxes.Max[0], boundingBoxes.Max[1], boundingBoxes.Max[2]);
            Vector3 item = vector2 - vector;
            if (MathF.Sqrt(item.X * item.X + item.Y * item.Y + item.Z * item.Z) < 0.001f)
            {
                return null;
            }
            return (item, (vector + vector2) * 0.5f);
        }
        catch
        {
            return null;
        }
    }

    private static bool IsSgbPath(string path)
    {
        return path.EndsWith(".sgb", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<(Vector3 size, Vector3 center)?> WaitForSgbBoundsAsync(WorldObject obj, string path, CancellationToken token)
    {
        SgbBoundsProbe firstProbe = default;
        SgbBoundsProbe lastProbe = default;
        _sgbUsedScreenFallback = false;
        for (int attempt = 0; attempt < 10; attempt++)
        {
            token.ThrowIfCancellationRequested();
            SgbBoundsProbe sgbBoundsProbe = await _framework.RunOnFrameworkThread(() => ProbeSgbBounds(obj));
            if (attempt == 0)
            {
                firstProbe = sgbBoundsProbe;
            }
            lastProbe = sgbBoundsProbe;
            if (sgbBoundsProbe.Kind == SgbBoundsProbeKind.BoundsOk)
            {
                (Vector3, Vector3)? bounds = sgbBoundsProbe.Bounds;
                if (bounds.HasValue)
                {
                    (Vector3, Vector3) valueOrDefault = bounds.GetValueOrDefault();
                    Brio.Log.Info($"[BulkThumbnail] SGB包围盒 第{attempt + 1}/{10}次探测命中: {path} size=({valueOrDefault.Item1.X:F3},{valueOrDefault.Item1.Y:F3},{valueOrDefault.Item1.Z:F3}) center=({valueOrDefault.Item2.X:F2},{valueOrDefault.Item2.Y:F2},{valueOrDefault.Item2.Z:F2}) {sgbBoundsProbe.Describe()}");
                    return valueOrDefault;
                }
            }
            if (sgbBoundsProbe.Kind == SgbBoundsProbeKind.BoundsZero)
            {
                Brio.Log.Warning("[BulkThumbnail] SGB包围盒 尺寸为0(退化) → 判定为真的没有包围盒，转画面差值兜底: " + path + " " + sgbBoundsProbe.Describe());
                return null;
            }
            Brio.Log.Debug($"[BulkThumbnail] SGB包围盒 第{attempt + 1}/{10}次探测 未就绪(指针不可用): {path} {sgbBoundsProbe.Describe()}");
            await WaitFrames(3, token);
        }
        Brio.Log.Warning($"[BulkThumbnail] SGB包围盒重试{10}次（每次{3}帧）后仍 未就绪/指针不可用（非尺寸0）→ 转画面差值兜底: {path} 首次原因={firstProbe.Describe()} 末次原因={lastProbe.Describe()}");
        return null;
    }

    private unsafe static SgbBoundsProbe ProbeSgbBounds(WorldObject obj)
    {
        if (!(obj is FurnitureObject { IsValid: not false } furnitureObject) || furnitureObject.SGL == null)
        {
            return SgbBoundsProbe.InvalidPointer();
        }
        bool flag = false;
        try
        {
            flag = furnitureObject.IsReady();
        }
        catch
        {
            flag = false;
        }
        FurnitureObject.BoundsProbe boundsProbe = furnitureObject.ProbeEngineBounds();
        SgbBoundsProbeKind sgbBoundsProbeKind = boundsProbe.Status switch
        {
            FurnitureObject.BoundsStatus.Ok => SgbBoundsProbeKind.BoundsOk,
            FurnitureObject.BoundsStatus.Degenerate => SgbBoundsProbeKind.BoundsZero,
            FurnitureObject.BoundsStatus.NotReady => SgbBoundsProbeKind.GraphicsMissing,
            _ => SgbBoundsProbeKind.PointerInvalid,
        };
        (Vector3, Vector3)? bounds = null;
        if (sgbBoundsProbeKind == SgbBoundsProbeKind.BoundsOk)
        {
            if (boundsProbe.Size.LengthSquared() >= 1E-06f && IsFiniteVector(boundsProbe.Size) && IsFiniteVector(boundsProbe.Center))
            {
                bounds = (boundsProbe.Size, boundsProbe.Center);
            }
            else
            {
                sgbBoundsProbeKind = SgbBoundsProbeKind.BoundsZero;
            }
        }
        return new SgbBoundsProbe(sgbBoundsProbeKind, bounds, boundsProbe.ChildInstances, boundsProbe.ChildrenValid, boundsProbe.ChildrenWithGraphics, boundsProbe.ChildrenInvalidPointers, boundsProbe.ChildrenDegenerate, boundsProbe.ChildrenSkipped, boundsProbe.ChildrenNotReadyModel, boundsProbe.Truncated, flag);
    }

    private static bool IsFiniteVector(Vector3 value)
    {
        if (float.IsFinite(value.X) && float.IsFinite(value.Y))
        {
            return float.IsFinite(value.Z);
        }
        return false;
    }

    private unsafe SgbCameraFrame? TryReadCameraFrame(WorldObject obj)
    {
        try
        {
            VirtualCamera? currentCamera = _cameraManager.CurrentCamera;
            if (currentCamera == null)
            {
                return null;
            }
            float num = currentCamera.Zoom;
            if (!(num > 0.05f))
            {
                num = 2.5f;
            }
            float num2 = currentCamera.BrioCamera->FoV;
            if (!(num2 > 0.05f) || num2 > 3f)
            {
                num2 = 0.78f;
            }
            IPlayerCharacter? localPlayer = _objectTable.LocalPlayer;
            Vector3 vector;
            if (localPlayer != null)
            {
                DrawObject* drawObject = localPlayer.GetDrawObject<DrawObject>();
                vector = ((drawObject != null) ? new Vector3(localPlayer.Position.X, drawObject->Object.Position.Y, localPlayer.Position.Z) : localPlayer.Position);
            }
            else
            {
                vector = obj.GetTransform().Position;
            }
            Vector3 value2;
            Vector3 up;
            try
            {
                Vector3 value = vector - currentCamera.RealPosition;
                value = ((value.LengthSquared() < 1E-06f) ? (-Vector3.UnitZ) : Vector3.Normalize(value));
                value2 = Vector3.Cross(value, Vector3.UnitY);
                value2 = ((value2.LengthSquared() < 1E-06f) ? Vector3.UnitX : Vector3.Normalize(value2));
                up = Vector3.Cross(value2, value);
            }
            catch
            {
                value2 = Vector3.UnitX;
                up = Vector3.UnitY;
            }
            float targetFill = Math.Clamp(FillRatio / MathF.Max(0.15f, MathF.Tan(num2 * 0.5f)), 0.05f, 3f);
            return new SgbCameraFrame(num, num2, vector, value2, up, targetFill);
        }
        catch (Exception exception)
        {
            Brio.Log.Debug(exception, "[BulkThumbnail] 读相机参数失败（兜底取景不可用）");
            return null;
        }
    }

    private async Task SetObjectVisibleAsync(WorldObject obj, bool visible)
    {
        try
        {
            await _framework.RunOnFrameworkThread(() => obj.IsVisible = visible);
        }
        catch (Exception exception)
        {
            Brio.Log.Debug(exception, $"[BulkThumbnail] 设置物体可见性失败（visible={visible}）");
        }
    }

    private bool TryDetectBlackFrame(out double contentFraction)
    {
        contentFraction = 1.0;
        Bitmap? bitmap = CaptureToMemory();
        if (bitmap == null)
        {
            return false;
        }
        try
        {
            (double Fraction, Rectangle Bounds, bool HasContent) tuple = VfxFrameAnalysis.NonBlankStats(bitmap);
            double item = tuple.Fraction;
            bool item2 = tuple.HasContent;
            contentFraction = item;
            return !item2 || item <= 0.0002;
        }
        finally
        {
            bitmap.Dispose();
        }
    }

    private async Task WakeUpIfBlackFrameAsync(WorldObject obj, string path, CancellationToken token)
    {
        if (!WakeUpOnBlackFrame || !TryDetectBlackFrame(out var contentFraction))
        {
            return;
        }
        Brio.Log.Warning($"[BulkThumbnail] 画面全黑（无内容）→ 开始 hide/show 唤醒 path={path} 内容占比={contentFraction:P3} 最多{3}次");
        for (int attempt = 1; attempt <= 3; attempt++)
        {
            token.ThrowIfCancellationRequested();
            await SetObjectVisibleAsync(obj, visible: false);
            await WaitFrames(2, token);
            await SetObjectVisibleAsync(obj, visible: true);
            await WaitFrames(3, token);
            bool flag = !TryDetectBlackFrame(out var contentFraction2);
            Brio.Log.Info($"[BulkThumbnail] 画面全黑 → hide/show 唤醒 第{attempt}次 → 结果={(flag ? "已出现" : "仍全黑")} path={path} 内容占比={contentFraction2:P3}");
            if (flag)
            {
                break;
            }
        }
    }

    private async Task ApplySgbProbeTransformAsync(WorldObject obj, Vector3 pivot, float scale)
    {
        await _framework.RunOnFrameworkThread(() =>
        {
            Transform transform = obj.GetTransform();
            transform.Position = pivot;
            transform.Scale = new Vector3(scale, scale, scale);
            obj.SetTransform(transform);
        });
    }

    private async Task<Bitmap?> TryCaptureObjectHiddenAsync(WorldObject obj, CancellationToken token)
    {
        try
        {
            await _framework.RunOnFrameworkThread(() => obj.IsVisible = false);
        }
        catch (Exception exception)
        {
            Brio.Log.Debug(exception, "[BulkThumbnail] 隐藏物体失败（兜底取景改用参考帧/固定参数）");
            await SetObjectVisibleAsync(obj, visible: true);
            return null;
        }
        Bitmap? result;
        try
        {
            await WaitFrames(3, token);
            result = CaptureToMemory();
        }
        finally
        {
            try
            {
                await _framework.RunOnFrameworkThread(() => obj.IsVisible = true);
            }
            catch (Exception exception2)
            {
                Brio.Log.Debug(exception2, "[BulkThumbnail] 恢复物体可见性失败");
            }
            await WaitFrames(2, token);
        }
        return result;
    }

    private async Task<(SgbContentProbe? Content, bool CaptureOk)> MeasureSgbContentAsync(Bitmap background, CancellationToken token)
    {
        await WaitFrames(1, token);
        Bitmap? bitmap = CaptureToMemory();
        if (bitmap == null)
        {
            return (Content: null, CaptureOk: false);
        }
        try
        {
            Rectangle? rectangle = VfxFrameAnalysis.DiffBounds(bitmap, background, 16);
            if (rectangle.HasValue)
            {
                Rectangle valueOrDefault = rectangle.GetValueOrDefault();
                if (valueOrDefault.Width >= 3 && valueOrDefault.Height >= 3)
                {
                    return (Content: new SgbContentProbe(valueOrDefault, bitmap.Width, bitmap.Height), CaptureOk: true);
                }
            }
            return (Content: null, CaptureOk: true);
        }
        finally
        {
            bitmap.Dispose();
        }
    }

    private async Task<(Vector3 size, Vector3 center)?> FitSgbByScreenDiffAsync(WorldObject obj, string path, CancellationToken token)
    {
        SgbCameraFrame? sgbCameraFrame = await _framework.RunOnFrameworkThread(() => TryReadCameraFrame(obj));
        SgbCameraFrame cam;
        if (sgbCameraFrame.HasValue)
        {
            cam = sgbCameraFrame.GetValueOrDefault();
            Bitmap? background = await TryCaptureObjectHiddenAsync(obj, token);
            bool borrowedReference = false;
            if (background == null && HasReferenceImages)
            {
                foreach (Bitmap? referenceImage in _referenceImages)
                {
                    if (referenceImage != null)
                    {
                        background = referenceImage;
                        borrowedReference = true;
                        break;
                    }
                }
            }
            try
            {
                if (background == null)
                {
                    _sgbUsedScreenFallback = true;
                    Brio.Log.Warning($"[BulkThumbnail] 兜底取景(无背景帧，改用固定默认参数)生效: {path} 目标缩放={0.05f:G4} 距离={cam.Distance:F2}");
                    return MakeBounds(0.05f, Vector3.Zero);
                }
                float scale = 1f;
                float bestScale = 1f;
                bool measured = false;
                float bestScore = float.MaxValue;
                int captureFailures = 0;
                SgbContentProbe best = default;
                for (int step = 0; step < 8; step++)
                {
                    token.ThrowIfCancellationRequested();
                    await ApplySgbProbeTransformAsync(obj, cam.Pivot, scale);
                    await WaitFrames(2, token);
                    (SgbContentProbe?, bool) tuple = await MeasureSgbContentAsync(background, token);
                    var (sgbContentProbe, _) = tuple;
                    if (!tuple.Item2)
                    {
                        int num = captureFailures + 1;
                        captureFailures = num;
                        if (num >= 3)
                        {
                            break;
                        }
                        continue;
                    }
                    captureFailures = 0;
                    if (sgbContentProbe.HasValue)
                    {
                        SgbContentProbe valueOrDefault = sgbContentProbe.GetValueOrDefault();
                        measured = true;
                        float num2 = MathF.Abs(MathF.Log(MathF.Max(valueOrDefault.Fill, 0.0001f) / cam.TargetFill));
                        bool flag = num2 < bestScore;
                        if (flag)
                        {
                            bestScore = num2;
                        }
                        if (flag)
                        {
                            best = valueOrDefault;
                        }
                        if (flag)
                        {
                            bestScale = scale;
                        }
                        if (valueOrDefault.TouchesEdge || valueOrDefault.Fill >= cam.TargetFill * 2.5f)
                        {
                            scale = MathF.Max(scale * 0.25f, 0.0002f);
                            if (scale <= 0.0002f)
                            {
                                break;
                            }
                            continue;
                        }
                        float num3 = Math.Clamp(scale * cam.TargetFill / MathF.Max(valueOrDefault.Fill, 0.0001f), 0.0002f, 8f);
                        if (MathF.Abs(num3 / scale - 1f) <= 0.08f)
                        {
                            break;
                        }
                        scale = num3;
                    }
                    else
                    {
                        if (measured || scale >= 8f)
                        {
                            break;
                        }
                        scale = MathF.Min(scale * 4f, 8f);
                    }
                }
                if (!measured)
                {
                    if (captureFailures > 0)
                    {
                        _sgbUsedScreenFallback = true;
                        Brio.Log.Warning($"[BulkThumbnail] 兜底取景(抓帧失败{captureFailures}次，改用固定默认参数)生效: {path} 目标缩放={0.05f:G4}");
                        return MakeBounds(0.05f, Vector3.Zero);
                    }
                    Brio.Log.Warning($"[BulkThumbnail] 兜底取景：{8} 轮都量不到内容: {path}");
                    return null;
                }
                float num4 = cam.Distance * MathF.Tan(cam.FoV * 0.5f);
                float num5 = num4 * ((float)best.FrameWidth / MathF.Max(1f, best.FrameHeight));
                Vector2 centerOffset = best.CenterOffset;
                Vector3 center = (cam.Right * (centerOffset.X * num5) + cam.Up * ((0f - centerOffset.Y) * num4)) / MathF.Max(bestScale, 1E-06f);
                _sgbUsedScreenFallback = true;
                Brio.Log.Info($"[BulkThumbnail] 兜底取景生效（画面差值反推包围盒）: {path} 缩放={bestScale:G4} 内容占画面高={best.Fill * 100f:F1}%（目标 {cam.TargetFill * 100f:F1}%）外框={best.Box.Width}x{best.Box.Height} 中心偏移=({centerOffset.X:F2},{centerOffset.Y:F2}) 距离={cam.Distance:F2} 背景帧={(borrowedReference ? "参考帧" : "隐藏物体帧")}");
                return MakeBounds(bestScale, center);
            }
            finally
            {
                if (background != null && !borrowedReference)
                {
                    background.Dispose();
                }
            }
        }
        Brio.Log.Warning("[BulkThumbnail] 兜底取景不可用（取不到相机参数）: " + path);
        return null;
        (Vector3 size, Vector3 center) MakeBounds(float targetScale, Vector3 item)
        {
            float num6 = MathF.Max(targetScale, 1E-06f);
            float num7 = 2f * FillRatio * cam.Distance / num6;
            if (!float.IsFinite(num7) || num7 < 1E-06f)
            {
                num7 = 1f;
            }
            return (size: new Vector3(num7 / MathF.Sqrt(3f)), center: item);
        }
    }

    private void ExportFailedPaths()
    {
        try
        {
            if (_failedPaths.Count > 0)
            {
                List<string> list = new List<string>
                {
                    "# Bulk thumbnail generation error report",
                    $"# Generated at: {DateTime.Now:yyyy-MM-dd HH:mm:ss}",
                    $"# Failed count: {_failedPaths.Count}",
                    string.Empty
                };
                list.AddRange(_failedPaths);
                File.WriteAllLines(Path.Combine(OutputDirectory, "thumbnail_errors.txt"), list, Encoding.UTF8);
            }
            if (_allAnglesInvisiblePaths.Count > 0)
            {
                List<string> list2 = new List<string>
                {
                    "# All angles similar to background (model invisible)",
                    $"# Generated at: {DateTime.Now:yyyy-MM-dd HH:mm:ss}",
                    $"# Count: {_allAnglesInvisiblePaths.Count}",
                    string.Empty
                };
                list2.AddRange(_allAnglesInvisiblePaths);
                File.WriteAllLines(Path.Combine(OutputDirectory, "thumbnail_all_invisible.txt"), list2, Encoding.UTF8);
            }
            if (_emptyBboxPaths.Count > 0)
            {
                List<string> list3 = new List<string>
                {
                    "# Bounding box empty or too small (skipped)",
                    $"# Generated at: {DateTime.Now:yyyy-MM-dd HH:mm:ss}",
                    $"# Count: {_emptyBboxPaths.Count}",
                    string.Empty
                };
                list3.AddRange(_emptyBboxPaths);
                File.WriteAllLines(Path.Combine(OutputDirectory, "thumbnail_empty_bbox.txt"), list3, Encoding.UTF8);
            }
        }
        catch (Exception exception)
        {
            Brio.Log.Error(exception, "BulkThumbnail: Failed to export error paths");
        }
    }

    private void BuildOutputNameMap()
    {
        _outputNameMap.Clear();
        _nameDisambiguatedCount = 0;
        if (Paths.Count == 0)
        {
            return;
        }
        List<string> list = LoadNameUniverse();
        Dictionary<string, List<string>> dictionary = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (string item in list)
        {
            string key = OutputNaming.StemOf(item);
            if (!dictionary.TryGetValue(key, out var value))
            {
                value = (dictionary[key] = new List<string>());
            }
            value.Add(item);
        }
        HashSet<string> hashSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "reference" };
        Dictionary<string, string> dictionary2 = new Dictionary<string, string>(list.Count, StringComparer.OrdinalIgnoreCase);
        if (OutputNameMode == OutputNameMode.FullPathAlways)
        {
            AssignFullPathNames(dictionary, hashSet, dictionary2, onlyDuplicates: false);
        }
        else
        {
            foreach (KeyValuePair<string, List<string>> item2 in dictionary)
            {
                if (item2.Value.Count == 1)
                {
                    hashSet.Add(item2.Key);
                    dictionary2[item2.Value[0]] = item2.Key;
                }
            }
            if (OutputNameMode == OutputNameMode.FullPathWhenDuplicate)
            {
                AssignFullPathNames(dictionary, hashSet, dictionary2, onlyDuplicates: true);
            }
            else
            {
                AssignShortestUniqueNames(dictionary, hashSet, dictionary2);
            }
        }
        HashSet<string> hashSet2 = new HashSet<string>(Paths, StringComparer.OrdinalIgnoreCase);
        foreach (KeyValuePair<string, string> item3 in dictionary2)
        {
            if (hashSet2.Contains(item3.Key))
            {
                _outputNameMap[item3.Key] = item3.Value;
                if (!string.Equals(item3.Value, OutputNaming.StemOf(item3.Key), StringComparison.OrdinalIgnoreCase))
                {
                    _nameDisambiguatedCount++;
                }
            }
        }
        int num = _outputNameMap.Values.Distinct(StringComparer.OrdinalIgnoreCase).Count();
        Brio.Log.Info($"[BulkThumbnail] 输出命名表（{OutputNaming.Describe(OutputNameMode)}）: 本轮 {Paths.Count} 条 / 命名基准 {list.Count} 条 / 文件名 {num} 个 / 非基础名 {_nameDisambiguatedCount} 条");
        if (OutputNameMode != OutputNameMode.ShortestUnique)
        {
            VerifyFlattenRoundTrip(dictionary2);
        }
        if (num != _outputNameMap.Count)
        {
            Brio.Log.Error($"[BulkThumbnail] 输出文件名仍有重复：路径 {_outputNameMap.Count} 条，唯一名只有 {num} 个，" + "继续拍会互相覆盖，请把这份日志发给作者");
        }
    }

    private List<string> LoadNameUniverse()
    {
        List<string> list = new List<string>(Paths.Count);
        HashSet<string> hashSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string path in Paths)
        {
            if (hashSet.Add(path))
            {
                list.Add(path);
            }
        }
        string outputNameListFile = OutputNameListFile;
        if (!string.IsNullOrWhiteSpace(outputNameListFile) && File.Exists(outputNameListFile))
        {
            try
            {
                int num = 0;
                string[] array = File.ReadAllLines(outputNameListFile);
                for (int i = 0; i < array.Length; i++)
                {
                    string text = array[i].Trim();
                    if (text.Length != 0 && !text.StartsWith("#", StringComparison.Ordinal) && hashSet.Add(text))
                    {
                        list.Add(text);
                        num++;
                    }
                }
                Brio.Log.Info($"[BulkThumbnail] 命名基准清单: {outputNameListFile}（补充 {num} 条，合计 {list.Count} 条）");
            }
            catch (Exception exception)
            {
                Brio.Log.Error(exception, "[BulkThumbnail] 读取命名基准清单失败，退回本次加载的路径: " + outputNameListFile);
            }
        }
        return list;
    }

    private static void AssignFullPathNames(Dictionary<string, List<string>> groups, HashSet<string> used, Dictionary<string, string> all, bool onlyDuplicates)
    {
        foreach (KeyValuePair<string, List<string>> item in groups.OrderBy((KeyValuePair<string, List<string>> g) => g.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (onlyDuplicates && item.Value.Count <= 1)
            {
                continue;
            }
            foreach (string item2 in item.Value.OrderBy((string p) => p, StringComparer.OrdinalIgnoreCase))
            {
                string text = OutputNaming.Flatten(item2);
                if (used.Add(text))
                {
                    all[item2] = text;
                    continue;
                }
                string text2 = text + "~~" + OutputNaming.PathHash8(item2);
                string text3 = text2;
                int num = 2;
                while (!used.Add(text3))
                {
                    text3 = text2 + "~" + num++;
                }
                all[item2] = text3;
                Brio.Log.Error("[BulkThumbnail] 完整路径展开后撞名（已改用哈希后缀）: " + item2 + " → " + text3);
            }
        }
    }

    private static void AssignShortestUniqueNames(Dictionary<string, List<string>> groups, HashSet<string> used, Dictionary<string, string> all)
    {
        List<KeyValuePair<string, List<string>>> list = groups.OrderBy((KeyValuePair<string, List<string>> g) => g.Key, StringComparer.OrdinalIgnoreCase).ToList();
        Dictionary<string, string[]> dictionary = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        foreach (KeyValuePair<string, List<string>> item in list)
        {
            foreach (string item2 in item.Value)
            {
                dictionary[item2] = BuildNameCandidates(item.Key, item2);
            }
        }
        Dictionary<string, int>[] array = new Dictionary<string, int>[4];
        for (int num = 0; num < 4; num++)
        {
            array[num] = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        }
        foreach (string[] value3 in dictionary.Values)
        {
            for (int num2 = 0; num2 < 4; num2++)
            {
                array[num2][value3[num2]] = ((!array[num2].TryGetValue(value3[num2], out var value)) ? 1 : (value + 1));
            }
        }
        foreach (KeyValuePair<string, List<string>> item3 in list)
        {
            if (item3.Value.Count <= 1)
            {
                continue;
            }
            int num3 = (IsBareNumber(item3.Key) ? 2 : 0);
            foreach (string item4 in item3.Value.OrderBy((string p) => p, StringComparer.OrdinalIgnoreCase))
            {
                string[] array2 = dictionary[item4];
                string text = array2[3];
                string text2 = text;
                for (int num4 = num3; num4 < 3; num4++)
                {
                    if (array[num4].TryGetValue(array2[num4], out var value2) && value2 == 1 && used.Add(array2[num4]))
                    {
                        text2 = array2[num4];
                        break;
                    }
                }
                if ((object)text2 == text && !used.Add(text))
                {
                    string text3 = text;
                    int num5 = 2;
                    while (!used.Add(text3))
                    {
                        text3 = text + "~" + num5++;
                    }
                    text2 = text3;
                }
                all[item4] = text2;
            }
        }
    }

    private static void VerifyFlattenRoundTrip(Dictionary<string, string> all)
    {
        int num = 0;
        int num2 = 0;
        List<string> list = new List<string>();
        foreach (KeyValuePair<string, string> item in all)
        {
            if (string.Equals(item.Value, OutputNaming.StemOf(item.Key), StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (OutputNaming.IsReversible(item.Key, item.Value))
            {
                num++;
                continue;
            }
            num2++;
            if (list.Count < 3)
            {
                list.Add(item.Value + " ⇏ " + item.Key);
            }
        }
        if (num2 == 0)
        {
            Brio.Log.Info($"[BulkThumbnail] 命名可逆性自检: {num} 条文件名全部可以还原成原路径 ✓（分隔符 '{'~'}'）");
        }
        else
        {
            Brio.Log.Warning($"[BulkThumbnail] 命名可逆性自检: {num2}/{all.Count} 条无法还原（哈希兜底条目属正常），样例: {string.Join(" | ", list)}");
        }
    }

    private static bool IsBareNumber(string stem)
    {
        if (stem.Length == 0 || stem.Length > 8)
        {
            return false;
        }
        foreach (char c in stem)
        {
            if (c < '0' || c > '9')
            {
                return false;
            }
        }
        return true;
    }

    private static string[] BuildNameCandidates(string stem, string path)
    {
        string[] array = OutputNaming.SplitSegments(path);
        string text = ((array.Length >= 2) ? array[^2] : string.Empty);
        string text2 = ((array.Length >= 3) ? array[^3] : string.Empty);
        string text3 = (string.IsNullOrEmpty(text) ? stem : (text + "~" + stem));
        string text4 = (string.IsNullOrEmpty(text2) ? text3 : (text2 + "~" + text + "~" + stem));
        return new string[4]
        {
            stem,
            text3,
            text4,
            stem + "~~" + OutputNaming.PathHash8(path)
        };
    }

    private string OutputNameFor(string path)
    {
        if (_outputNameMap.TryGetValue(path, out string? value) && !string.IsNullOrEmpty(value))
        {
            return value;
        }
        value = OutputNaming.StemOf(path) + "~~" + OutputNaming.PathHash8(path);
        _outputNameMap[path] = value;
        return value;
    }

    private void ExportOutputNameMap()
    {
        if (_outputNameMap.Count == 0 || string.IsNullOrWhiteSpace(OutputDirectory))
        {
            return;
        }
        try
        {
            List<string> list = new List<string>(_outputNameMap.Count + 4)
            {
                "# 路径<TAB>文件名（不含扩展名）",
                $"# Generated at: {DateTime.Now:yyyy-MM-dd HH:mm:ss}",
                $"# Count: {_outputNameMap.Count}",
                string.Empty
            };
            foreach (KeyValuePair<string, string> item in _outputNameMap.OrderBy((KeyValuePair<string, string> p) => p.Key, StringComparer.OrdinalIgnoreCase))
            {
                list.Add(item.Key + "\t" + item.Value);
            }
            File.WriteAllLines(Path.Combine(OutputDirectory, "thumbnail_names.txt"), list, Encoding.UTF8);
        }
        catch (Exception exception)
        {
            Brio.Log.Error(exception, "BulkThumbnail: Failed to export name map");
        }
    }

    public override void Dispose()
    {
        foreach (Bitmap? referenceImage in _referenceImages)
        {
            referenceImage?.Dispose();
        }
        _referenceImages.Clear();
        _cts?.Cancel();
        _cts?.Dispose();
        base.Dispose();
    }
}
