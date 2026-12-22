using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Brio.Capabilities.Actor;
using Brio.Capabilities.Core;
using Brio.Core;
using Brio.Entities.Actor;
using Brio.Entities.Core;
using Brio.Entities.WorldObjects;
using Brio.Game.Actor;
using Brio.Game.Actor.Extensions;
using Brio.Game.Camera;
using Brio.Game.Core;
using Brio.Game.VFX;
using Brio.Game.VFX.Intertop;
using Brio.Game.World;
using Brio.Game.WorldObjects;
using Brio.Game.WorldObjects.Objects;
using Brio.UI;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.FFXIV.Client.System.Resource.Handle;
using FFXIVClientStructs.FFXIV.Common.Math;

namespace Brio.Capabilities.World;

public class BulkVfxCaptureCapability : Capability
{
    private struct RECT
    {
        public int Left;

        public int Top;

        public int Right;

        public int Bottom;
    }

    private enum VfxReadyState
    {
        NotReady,
        Ready,
        Ended
    }

    private readonly record struct ContentMeasurement(bool Found, System.Drawing.Rectangle Bbox, float HeightRatio, double Coverage, int FrameWidth, int FrameHeight)
    {
        public bool Clipped
        {
            get
            {
                if (Found)
                {
                    if (Bbox.Left > 2 && Bbox.Top > 2 && Bbox.Right < FrameWidth - 2)
                    {
                        return Bbox.Bottom >= FrameHeight - 2;
                    }
                    return true;
                }
                return false;
            }
        }

        public static readonly ContentMeasurement None = new ContentMeasurement(Found: false, System.Drawing.Rectangle.Empty, 0f, 0.0, 0, 0);
    }

    private readonly record struct VfxBounds(System.Numerics.Vector3 Size, System.Numerics.Vector3 Center)
    {
        public float Diagonal => MathF.Sqrt(Size.X * Size.X + Size.Y * Size.Y + Size.Z * Size.Z);
    }

    private readonly record struct ActorEngineBoundsResult(VfxBounds Bounds, int HitInstanceCount, float MaxSingleDiagonal, string InstanceDiagonals, bool HasSiblingInstance)
    {
        public string Describe()
        {
            string value = InstanceDiagonals ?? "(无)";
            if (HitInstanceCount > 1)
            {
                return $"命中实例数={HitInstanceCount} 各实例对角=({value}) 并集尺寸=({Bounds.Size.X:F2},{Bounds.Size.Y:F2},{Bounds.Size.Z:F2}) 并集对角={Bounds.Diagonal:F2} 单个最大对角={MaxSingleDiagonal:F2}{(HasSiblingInstance ? " 含兄弟实例=是" : " 含兄弟实例=否(同一实例的多个绘制对象)")}";
            }
            return $"命中实例数=1 仅 1 个实例（无并集） 各实例对角=({value}) 并集尺寸=({Bounds.Size.X:F2},{Bounds.Size.Y:F2},{Bounds.Size.Z:F2}) 并集对角={Bounds.Diagonal:F2} 单个最大对角={MaxSingleDiagonal:F2}";
        }
    }

    private readonly record struct VfxTimelineSnapshot(bool Valid, int ElapsedFrames, int PlayMode, int SpeedFlag, int ActiveFlag, float ValueAt0x70AsFloat, int ValueAt0x70AsInt, nint Instance)
    {
        public static readonly VfxTimelineSnapshot Invalid = new VfxTimelineSnapshot(Valid: false, -1, 0, 0, 0, 0f, 0, IntPtr.Zero);

        public string Describe()
        {
            if (!Valid)
            {
                return "读失败（实例指针为空/越界）";
            }
            return $"帧(0x74)={ElapsedFrames} 0x70按float={ValueAt0x70AsFloat:F3} 0x70按int=0x{ValueAt0x70AsInt:X8} PlayMode(0xB4)=0x{PlayMode:X} SpeedFlag(0xB5)=0x{SpeedFlag:X} ActiveFlag(0xC4)=0x{ActiveFlag:X} 实例=0x{Instance:X}";
        }
    }

    private sealed class TimelineProbe
    {
        public bool HasAny;

        public int Samples;

        public int Misses;

        public int First;

        public int Last;

        public int Max;

        public int Min;

        public int Wraps;

        public int Increases;

        public long FirstMs;

        public long LastMs;

        public float LastSpeedFloat;

        public VfxTimelineSnapshot LastSnapshot;

        private long _advanceSum;

        public double FramesPerSecond
        {
            get
            {
                if (LastMs - FirstMs <= 0)
                {
                    return 0.0;
                }
                return (double)_advanceSum * 1000.0 / (double)(LastMs - FirstMs);
            }
        }

        public long AdvancedFrames => _advanceSum;

        public void Sample(in VfxTimelineSnapshot snapshot, long elapsedMs)
        {
            if (!snapshot.Valid)
            {
                Misses++;
                return;
            }
            Samples++;
            if (!HasAny)
            {
                HasAny = true;
                First = snapshot.ElapsedFrames;
                Min = First;
                Max = First;
                FirstMs = elapsedMs;
                Last = First;
                LastMs = elapsedMs;
                LastSpeedFloat = snapshot.ValueAt0x70AsFloat;
                LastSnapshot = snapshot;
                return;
            }
            if (snapshot.ElapsedFrames > Last)
            {
                _advanceSum += snapshot.ElapsedFrames - Last;
                Increases++;
            }
            else if (snapshot.ElapsedFrames < Last)
            {
                Wraps++;
            }
            if (snapshot.ElapsedFrames > Max)
            {
                Max = snapshot.ElapsedFrames;
            }
            if (snapshot.ElapsedFrames < Min)
            {
                Min = snapshot.ElapsedFrames;
            }
            Last = snapshot.ElapsedFrames;
            LastMs = elapsedMs;
            LastSpeedFloat = snapshot.ValueAt0x70AsFloat;
            LastSnapshot = snapshot;
        }
    }

    private struct MemoryBasicInformation
    {
        public nint BaseAddress;

        public nint AllocationBase;

        public uint AllocationProtect;

        public nint RegionSize;

        public uint State;

        public uint Protect;

        public uint Type;
    }

    private readonly record struct FreezeAttemptResult(bool Wrote, int AcceptedStep, VfxTimelineSnapshot Written);

    private sealed class Recording
    {
        public List<Bitmap> Frames { get; } = new List<Bitmap>();

        public List<int> DurationsMs { get; } = new List<int>();

        public double MaxCoverage { get; set; }

        public double MeanEnergy { get; set; }

        public double MaxRoiCoverage { get; set; }

        public int RoiAreaPx { get; set; }

        public double NonBlankPct { get; set; }

        public int BestFrameIndex { get; set; }

        public int BestContentFrameIndex { get; set; }

        public double SolidShare { get; set; }

        public double SolidFillRatio { get; set; }

        public int SolidThreshold { get; set; }

        public long[]? ColumnHits { get; set; }

        public long[]? RowHits { get; set; }

        public System.Drawing.Rectangle? ContentBounds { get; set; }

        public bool LoopDetected { get; set; }

        public int LoopDurationMs { get; set; }

        public int LifeMs { get; set; }

        public bool HasReference { get; set; }

        public bool EndedByEmptiness { get; set; }

        public bool TruncatedByCap { get; set; }

        public int SlowMotionFactor { get; set; } = 1;

        public float SpeedUpFactor { get; set; } = 1f;

        public bool IsComparisonClip => SpeedUpFactor > 1.05f;

        public string LoopRegion { get; set; } = string.Empty;

        public double PeakDistance { get; set; }

        public long RecordMs { get; set; }

        public long EncodeMs { get; set; }
    }

    private sealed class ReferenceSet
    {
        public readonly List<Bitmap?> Images = new List<Bitmap?>();

        public readonly List<string> Report = new List<string>();

        public string Label = string.Empty;

        public string Tag = string.Empty;

        public string Folder = string.Empty;

        public string FilePrefix = string.Empty;

        public string StampFile = string.Empty;

        public bool Has;

        public bool IsBlank;

        public double NonBlankPct;

        public int NoiseLevel;

        public int BackgroundLevel;

        public readonly List<float> Distances = new List<float>();

        public void DisposeAll()
        {
            foreach (Bitmap? image in Images)
            {
                image?.Dispose();
            }
            Images.Clear();
        }
    }

    public enum VfxOutputNameMode
    {
        ShortestUnique,
        FullPathWhenDuplicate,
        FullPathAlways
    }

    private readonly WorldObjectService _worldObjectService;

    private readonly VirtualCameraManager _cameraManager;

    private readonly IFramework _framework;

    private readonly IObjectTable _objectTable;

    private readonly EnvironmentService _environmentService;

    private readonly TimeService _timeService;

    private readonly ActorRedrawService _actorRedrawService;

    private EnvironmentGuard? _environmentGuard;

    private readonly List<string> _failedPaths = new List<string>();

    private readonly List<string> _noBoundsPaths = new List<string>();

    private readonly List<string> _invisiblePaths = new List<string>();

    private readonly List<string> _earlyEndedPaths = new List<string>();

    private readonly List<string> _encoderFailPaths = new List<string>();

    private readonly List<string> _metrics = new List<string>();

    private readonly ReferenceSet _refNoChar = new ReferenceSet
    {
        Label = "无人物",
        Tag = "static",
        Folder = "reference",
        FilePrefix = "angle",
        StampFile = "camera_angles.txt"
    };

    private readonly ReferenceSet _refWithChar = new ReferenceSet
    {
        Label = "有人物",
        Tag = "char",
        Folder = "reference_char",
        FilePrefix = "reference_char",
        StampFile = "reference_char_camera.txt"
    };

    private ReferenceSet _refSet;

    private readonly List<string> _debugLog = new List<string>();

    private CancellationTokenSource? _cts;

    private int _debugDumpCount;

    private int _debugSuccessDumpCount;

    private int _nullCaptureCount;

    private int _backbufferCaptureFailures;

    private bool _backbufferCaptureDisabled;

    private readonly List<Task> _pendingEncodes = new List<Task>();

    private string _lastFramingSummary = string.Empty;

    private System.Numerics.Vector3 _cameraPanOffset;

    private System.Numerics.Vector3 _savedTargetOffset;

    private bool _cameraPannedForPath;

    private bool _cameraPanSkippedWarned;

    private bool _actorCameraPolicyLogged;

    private bool _actorMissingBandReferenceWarned;

    private float _actorVariantDistance;

    private readonly List<string> _rendersNothingPaths = new List<string>();

    private readonly Lock _sharedListLock = new Lock();

    private const uint PW_CLIENTONLY = 1u;

    private const uint PW_RENDERFULLCONTENT = 2u;

    private readonly Stopwatch _runWatch = new Stopwatch();

    private long _lastSpawnTickMs = -1L;

    private int _autofitProbeLogged;

    private static readonly int[] ActorVfxObjectCandidateOffsets = new int[5] { 448, 432, 456, 424, 472 };

    private int _actorBoundsProbeLogged;

    private int _actorBoundsProbeErrors;

    private string _actorBoundsUnionLoggedPath = string.Empty;

    private string _actorBoundsStagehandLoggedPath = string.Empty;

    private bool _actorBoundsStagehandLoggedFailure;

    private bool _actorBoundsStagehandLoggedSuccess;

    private static nint _sceneVfxObjectVTableCache;

    private static readonly string[] ReferenceVfxObjectProbePaths = new string[3] { "bgcommon/world/vfx_world/vfx/eff/w0fire0003ey.avfx", "bgcommon/world/vfx_world/vfx/eff/w0smok001a_y.avfx", "bgcommon/world/vfx_world/vfx/eff/w0fire0005bu.avfx" };

    private int _referenceVfxObjectVTableSourceLogged;

    private const int SceneVfxObjectVTableProbeBytes = 224;

    private int _boundsProbeLogged;

    private const int BoundsProbeMaxAttempts = 30;

    private const int BoundsMissStreakToDisable = 20;

    private int _staticBoundsMissStreak;

    private int _actorBoundsMissStreak;

    private bool _engineBoundsDisabledForStatic;

    private int _actorBoundsPathAttempts;

    private bool _actorBoundsGaveUpThisPath;

    private float _baselineZoom;

    private bool _hasBaselineZoom;

    private System.Numerics.Vector2 _baselineAngle;

    private System.Numerics.Vector3 _baselineTargetOffset;

    private System.Numerics.Vector3 _baselinePositionOffset;

    private bool _hasCameraBaseline;

    private bool _zoomChangedForPath;

    private bool _referenceStaleWarned;

    private int _pathReferenceIndex;

    private bool _pathReferenceDistanceMatched;

    private string _pathReferenceName = "无人物";

    private readonly Dictionary<string, (float Diagonal, float Distance, string Source)> _actorDistances = new Dictionary<string, (float, float, string)>(StringComparer.OrdinalIgnoreCase);

    private int _timelinePrevSegmentFirstFrame = -1;

    private int _timelinePrevSegmentLastFrame = -1;

    private string _timelineSegmentPath = string.Empty;

    private readonly HashSet<string> _freezeFallbackWarned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    private bool _freezeVerboseLog;

    private static readonly float[] FreezeUpdateDeltas = new float[2]
    {
        0f,
        1f / 60f
    };

    private int _pathLifeMs;

    private const string EmbeddedDurationTableResourceName = "Brio.Resources.Embedded.Data.avfx_durations.csv";

    private const string EmbeddedDurationTableFileName = "avfx_durations.csv";

    private int _pathCapMs;

    private string _pathCapSource = string.Empty;

    private readonly Dictionary<string, int> _knownLifeMs = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<string, int> _knownLifeByFile = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

    private int _capOverrideMs;

    private const double Mp4EncodePerFrameMs = 12.0;

    private IWorldObject? _liveVfx;

    private int _restartsThisPath;

    private string _restartsPathKey = string.Empty;

    private readonly Stopwatch _vfxLifeWatch = new Stopwatch();

    private readonly List<IWorldObject> _spawnedForCapture = new List<IWorldObject>();

    private float _actorBestCompareScore = float.MinValue;

    private ActorAppearanceCapability? _appearanceShownByUs;

    private int _allBlackAngleStreak;

    private readonly HashSet<string> _allBlackSkippedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    public const string DistanceScanFileName = "actor_distances_scan.csv";

    private CancellationTokenSource? _scanCts;

    private readonly Stopwatch _scanWatch = new Stopwatch();

    private const int VfxObjectResourceInstanceOffset = 672;

    private int _actorBoundsCandidateRejects;

    private readonly Dictionary<string, string> _outputNameMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    private int _nameDisambiguatedCount;

    private const int MaxNameDepth = 8;

    private const char FlattenSeparator = '~';

    private readonly ConcurrentDictionary<string, ulong> _contentSignatures = new ConcurrentDictionary<string, ulong>(StringComparer.OrdinalIgnoreCase);

    private List<Bitmap?> _referenceImages => _refSet.Images;

    private List<string> _referenceReport => _refSet.Report;

    public bool KeepEnvironmentLocked { get; set; } = true;

    public List<string> Paths { get; } = new List<string>();

    public string OutputDirectory { get; set; } = string.Empty;

    public bool IsGenerating { get; private set; }

    public bool IsCapturingReference { get; private set; }

    public int ProcessedCount { get; private set; }

    public int TotalCount { get; private set; }

    public int FailCount { get; private set; }

    public string CurrentPath { get; private set; } = string.Empty;

    public bool HideBrioOnGenerate { get; set; } = true;

    public float FillRatio { get; set; } = 0.35f;

    public float ContentTarget => Math.Clamp(CompositionTargetShare, 0.05f, 1f);

    public bool AllowCameraDistanceChange { get; set; } = true;

    public float ActorMinCameraDistance { get; set; } = 2.5f;

    public float ActorMaxCameraDistance { get; set; } = 30f;

    public bool ActorCameraDistanceAndAngleOnly { get; set; } = true;

    public System.Numerics.Vector3 CenterOffset { get; set; } = System.Numerics.Vector3.Zero;

    public List<System.Numerics.Vector2> CameraAngles { get; } = BuildDefaultCameraAngles();

    public bool AutoProbeAngles { get; set; } = true;

    public int MaxAngleProbes { get; set; } = 6;

    public double ProbeEarlyStopSolidShare { get; set; } = 0.25;

    public double ProbeOrientationDecisiveRatio { get; set; } = 1.5;

    public double SolidThresholdBias { get; set; }

    public bool HasReferenceImages
    {
        get
        {
            return _refSet.Has;
        }
        private set
        {
            _refSet.Has = value;
        }
    }

    public bool HasReferenceImagesWithActor => _refWithChar.Has;

    public int ActorReferenceFrameCount => _refWithChar.Images.Count;

    public IReadOnlyList<float> ActorReferenceDistances => _refWithChar.Distances;

    public float[] ActorReferenceCaptureDistances { get; set; } = new float[6] { 2.5f, 5f, 7.5f, 10f, 12.5f, 15f };

    public float[] ActorVfxFramingDistances { get; set; } = new float[6] { 2.5f, 5f, 7.5f, 10f, 12.5f, 15f };

    public float StaticVfxCameraDistance { get; set; } = 52.28f;

    public float ActorVfxTargetContentShare { get; set; } = 0.3f;

    public bool ActorDistanceVariants { get; set; } = true;

    public bool ActorEngineBoundsProbeEnabled { get; set; }

    public float ActorReferenceDistanceTolerance { get; set; } = 0.25f;

    public int ActorReferenceSettleFrames { get; set; } = 4;

    public int TargetFps { get; set; } = 24;

    public int MaxLoopSeconds { get; set; } = 6;

    public int MaxAngleAttempts { get; set; } = 6;

    public int BlackFrameSkipAfterAngles { get; set; } = 2;

    public int MinLoopFrames { get; set; } = 3;

    public int MinDesiredFrames { get; set; } = 12;

    public int MaxSlowMotionFactor { get; set; } = 8;

    public bool SlowMotionWhenFewFrames { get; set; } = true;

    public int MaxRecordFrames { get; set; } = 160;

    public int LoopSignatureSize { get; set; } = 64;

    public float LoopMinChangeDistance { get; set; } = 0.5f;

    public float LoopReturnDistance { get; set; } = 0.35f;

    public float LoopReturnRatio { get; set; } = 0.35f;

    public int WebpMethod { get; set; } = 6;

    public float LoopSimilarity { get; set; } = 0.94f;

    public int DiffTolerance { get; set; } = 12;

    public float MinCoverage { get; set; } = 0.0015f;

    public float MinRoiCoverage { get; set; } = 0.02f;

    public int MinRoiAreaPx { get; set; } = 576;

    public float MinPresencePct { get; set; } = 0.0001f;

    public int SampleStride { get; set; } = 3;

    public int DiffSampleSize { get; set; } = 320;

    public int OutputSize { get; set; } = 512;

    public float WebpQuality { get; set; } = 100f;

    public bool WebpLossless { get; set; }

    public string EncoderPath { get; set; } = string.Empty;

    public bool AllowActorFallback { get; set; } = true;

    public BulkVfxSpawnMode SpawnMode { get; set; }

    public string ActorVfxTargetName
    {
        get
        {
            try
            {
                string actorVfxTargetName = _worldObjectService.ActorVfxTargetName;
                return string.IsNullOrWhiteSpace(actorVfxTargetName) ? "(无本地角色)" : actorVfxTargetName;
            }
            catch
            {
                return "(不可用)";
            }
        }
    }

    public bool UseDiffBoundsFallback { get; set; } = true;

    public float ActorVfxYawRadians { get; set; } = -1.981f;

    public float ActorVfxPitchRadians { get; set; } = 0.176f;

    public System.Numerics.Vector2? ActorVfxCapturedAngle { get; set; }

    public double ActorReferenceMinNonBlankPct { get; set; } = 5.0;

    public float ActorReferenceShrinkFactor { get; set; } = 0.65f;

    public int ActorReferenceFramingRetries { get; set; } = 3;

    public System.Numerics.Vector2 ActorVfxFixedAngleDegrees => new System.Numerics.Vector2(ActorVfxYawRadians * (180f / (float)Math.PI), ActorVfxPitchRadians * (180f / (float)Math.PI));

    public int ActorVfxAppearTimeoutMs { get; set; } = 1500;

    public int ActorVfxAppearSampleFrames { get; set; } = 3;

    public bool EncoderAvailable => VfxPreviewEncoder.ResolveEncoder(EncoderPath) != null;

    public string ResolvedEncoderPath => VfxPreviewEncoder.ResolveEncoder(EncoderPath) ?? "(未找到 img2webp)";

    public int StaticSuccessCount { get; private set; }

    public int ActorSuccessCount { get; private set; }

    public int ActorRetryCount { get; private set; }

    public int MaxDebugLogEntries { get; set; } = 200000;

    public int MaxDebugDumps { get; set; } = 60;

    public int MaxDebugDumpsForSuccess { get; set; } = 3;

    public bool UseGameBackbufferCapture { get; set; }

    public bool NormalizeOutputComposition { get; set; } = true;

    public float CompositionTargetShare { get; set; } = 0.7f;

    public int MinCompositionCropSize { get; set; } = 96;

    public double ElapsedSeconds => _runWatch.Elapsed.TotalSeconds;

    public double EstimatedRemainingSeconds { get; private set; }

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

    public int MinSpawnIntervalMs { get; set; } = 150;

    public int MaxFramingCorrections { get; set; } = 3;

    public float MaxScaleStepUp { get; set; } = 4f;

    public float MaxScaleStepDown { get; set; } = 0.5f;

    public float MaxTotalScaleFactor { get; set; } = 16f;

    public double MinVisibleCoverage { get; set; } = 0.01;

    public int NothingDetectedRetries { get; set; } = 2;

    public int MeasureWaitFrames { get; set; } = 20;

    private int ActiveTolerance
    {
        get
        {
            if (!ReferenceIsBlank)
            {
                return DiffTolerance;
            }
            return Math.Clamp(Math.Max(BlankReferenceTolerance, ReferenceNoiseLevel + 2), 1, Math.Max(1, DiffTolerance));
        }
    }

    public int BlankReferenceTolerance { get; set; } = 3;

    public int PresenceTolerance { get; set; } = 3;

    public int ReferenceNoiseLevel
    {
        get
        {
            return _refSet.NoiseLevel;
        }
        private set
        {
            _refSet.NoiseLevel = value;
        }
    }

    public int ReferenceBackgroundLevel
    {
        get
        {
            return _refSet.BackgroundLevel;
        }
        private set
        {
            _refSet.BackgroundLevel = value;
        }
    }

    public bool FreezeTimelineSampling { get; set; }

    public int FreezeTestFrame { get; set; } = 30;

    public bool FreezeTestRunning { get; private set; }

    public string FreezeTestResult { get; private set; } = string.Empty;

    public string LastFreezeDiagnostics { get; private set; } = string.Empty;

    public string VfxDurationTablePath { get; set; } = string.Empty;

    public bool DurationTableIsExternalFile { get; private set; }

    public float LifeCapMarginRatio { get; set; } = 1.4f;

    public int LifeCapPadMs { get; set; } = 300;

    public int MaxLifeCapSeconds { get; set; } = 2;

    public int MaxLifeRecordFrames { get; set; } = 300;

    public int MinRecordFps { get; set; } = 8;

    public int KnownDurationCount => _knownLifeMs.Count;
    public int TimelineEstimateCount => DurationTableIsExternalFile ? 0 : global::Brio.Resources.Extra.AvfxTimeline.Count;

    public int LifeCapMaxMarginMs { get; set; } = 2000;

    public int ShortLifeRestartMs { get; set; } = 3000;

    public float ContentBoundsTrimRatio { get; set; } = 0.05f;

    public bool UseMp4Output { get; set; }

    public string FfmpegPath { get; set; } = string.Empty;

    public int Mp4Quality { get; set; } = 19;

    public int MaxConcurrentEncodes { get; set; } = 2;

    public int RecordingsPerPath
    {
        get
        {
            if (!RecordEveryVariant)
            {
                return 1 + Math.Max(0, MaxCompositionReframes);
            }
            return Math.Max(1, MaxAngleAttempts) + Math.Max(0, MaxScaleVariants) + Math.Max(0, MaxPanVariants) + ((!RecordEveryVariant) ? Math.Max(0, MaxCompositionReframes) : 0);
        }
    }

    private bool ActorVfxFallbackPossible => _worldObjectService.ActorVfxLifecycleAvailable;

    public int MaxReloadAttempts { get; set; } = 3;

    public int ReloadRetryFrames { get; set; } = 3;

    public float CompositionReframeLargeFactor { get; set; } = 1.35f;

    public float CompositionReframeSmallFactor { get; set; } = 0.65f;

    public int MaxCompositionRetryAngles { get; set; } = 3;

    public float CompositionGoodEnoughScore { get; set; } = 0.5f;

    public int MaxCompositionReframes { get; set; } = 1;

    public double CompositionReframeMinDensityPct { get; set; } = 1.0;

    public bool RecordEveryVariant { get; set; } = true;

    public bool StopWhenScoreGoodEnough { get; set; } = true;

    public int MaxScaleVariants { get; set; } = 2;

    public int MaxPanVariants { get; set; } = 2;

    public float VariantScaleStep { get; set; } = 1.4f;

    public float VariantScaleTotalLimit { get; set; } = 4f;

    public int FastCompareFrames { get; set; } = 40;

    public bool FastCompareRecordings { get; set; } = true;

    public double EstimatedCaptureFps { get; set; } = 18.5;

    public float MaxFastCompareSpeed { get; set; } = 20f;

    public int MinCompareFrames { get; set; } = 8;

    public int MinScoreFrames { get; set; } = 8;

    public int FastSearchMinLifeMs { get; set; } = 2000;

    public bool RestartBeforeEachRecording { get; set; } = true;

    public float RestartLifeFraction { get; set; }

    public int MaxRestartsPerPath { get; set; }

    public int FinalRecordSeconds { get; set; } = 3;

    public bool CenterByCameraPan { get; set; } = true;

    public int MaxCameraPanSteps { get; set; } = 3;

    public float CameraPanTolerancePixels { get; set; } = 12f;

    public bool ReferenceIsBlank
    {
        get
        {
            return _refSet.IsBlank;
        }
        private set
        {
            _refSet.IsBlank = value;
        }
    }

    public double ReferenceNonBlankPct
    {
        get
        {
            return _refSet.NonBlankPct;
        }
        private set
        {
            _refSet.NonBlankPct = value;
        }
    }

    public string ScanPathListFile { get; set; } = string.Empty;

    public bool IsDistanceScanning { get; private set; }

    public int ScanProcessedCount { get; private set; }

    public int ScanTotalCount { get; private set; }

    public int ScanHitCount { get; private set; }

    public int ScanFailCount { get; private set; }

    public int ScanSkippedCount { get; private set; }

    public double ScanRemainingSeconds { get; private set; }

    public string ScanCurrentPath { get; private set; } = string.Empty;

    public string LastDistanceScanSummary { get; private set; } = string.Empty;

    public string DistanceScanOutputPath
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(OutputDirectory))
            {
                return Path.Combine(OutputDirectory, "actor_distances_scan.csv");
            }
            return string.Empty;
        }
    }

    public string OutputNameListFile { get; set; } = string.Empty;

    public VfxOutputNameMode OutputNameMode { get; set; }

    private bool PathReferenceAllowed
    {
        get
        {
            if (_zoomChangedForPath)
            {
                return _pathReferenceDistanceMatched;
            }
            return true;
        }
    }

    private List<float> ResolveActorFramingDistances()
    {
        List<float> list = new List<float>();
        float num = ResolveActorMinCameraDistance();
        float max = ResolveActorMaxCameraDistance();
        float[] array = ActorVfxFramingDistances;
        if (array == null || array.Length == 0)
        {
            array = ActorReferenceCaptureDistances;
        }
        if (array != null)
        {
            float[] array2 = array;
            foreach (float num2 in array2)
            {
                if (!float.IsFinite(num2) || num2 <= 0.0001f)
                {
                    continue;
                }
                float num3 = MathF.Round(Math.Clamp(num2, num, max), 2);
                bool flag = false;
                foreach (float item in list)
                {
                    if (MathF.Abs(item - num3) < 0.05f)
                    {
                        flag = true;
                        break;
                    }
                }
                if (!flag)
                {
                    list.Add(num3);
                }
            }
        }
        if (list.Count == 0)
        {
            list.Add(MathF.Round(num, 2));
        }
        list.Sort();
        return list;
    }

    private static string DescribeDistanceLadder(IReadOnlyList<float> ladder)
    {
        if (ladder == null || ladder.Count == 0)
        {
            return "(无)";
        }
        return string.Join("/", ladder.Select((float d) => d.ToString("F2", CultureInfo.InvariantCulture)));
    }

    private System.Numerics.Vector2 ResolveActorCameraAngle(out string source)
    {
        System.Numerics.Vector2? actorVfxCapturedAngle = ActorVfxCapturedAngle;
        if (actorVfxCapturedAngle.HasValue)
        {
            System.Numerics.Vector2 valueOrDefault = actorVfxCapturedAngle.GetValueOrDefault();
            if (float.IsFinite(valueOrDefault.X) && float.IsFinite(valueOrDefault.Y))
            {
                source = "参考帧采集";
                return valueOrDefault;
            }
        }
        source = "属性(ActorVfxYawRadians/PitchRadians)";
        return new System.Numerics.Vector2(ActorVfxYawRadians, ActorVfxPitchRadians);
    }

    private static string DescribeCameraAngle(System.Numerics.Vector2 cameraAngle)
    {
        double num = (double)cameraAngle.X * (180.0 / Math.PI);
        double num2 = (double)cameraAngle.Y * (180.0 / Math.PI);
        return $"({num.ToString("F2", CultureInfo.InvariantCulture)}°, {num2.ToString("F2", CultureInfo.InvariantCulture)}°)";
    }

    private static List<System.Numerics.Vector2> BuildDefaultCameraAngles()
    {
        float[] array = new float[4] { 0f, 90f, 180f, 270f };
        float[] array2 = new float[5] { 0f, -40f, -30f, 60f, 75f };
        List<System.Numerics.Vector2> list = new List<System.Numerics.Vector2>(array.Length * array2.Length);
        float[] array3 = array;
        foreach (float num in array3)
        {
            float[] array4 = array2;
            foreach (float num2 in array4)
            {
                list.Add(new System.Numerics.Vector2(num * (float)Math.PI / 180f, num2 * (float)Math.PI / 180f));
            }
        }
        return list;
    }

    private string BuildCameraAnglesStamp()
    {
        StringBuilder stringBuilder = new StringBuilder();
        foreach (System.Numerics.Vector2 cameraAngle in CameraAngles)
        {
            stringBuilder.Append(cameraAngle.X.ToString("F5", CultureInfo.InvariantCulture)).Append(':').Append(cameraAngle.Y.ToString("F5", CultureInfo.InvariantCulture))
                .Append(';');
        }
        return stringBuilder.ToString();
    }

    public int FindAngleIndex(float yawRadians, float pitchRadians)
    {
        for (int i = 0; i < CameraAngles.Count; i++)
        {
            if (MathF.Abs(CameraAngles[i].X - yawRadians) < 0.001f && MathF.Abs(CameraAngles[i].Y - pitchRadians) < 0.001f)
            {
                return i;
            }
        }
        return -1;
    }

    private void Log(string message)
    {
        Brio.Log.Info(message);
        if (_debugLog.Count < MaxDebugLogEntries)
        {
            using (_sharedListLock.EnterScope())
            {
                _debugLog.Add($"{DateTime.Now:HH:mm:ss.fff} {message}");
            }
        }
    }

    private void LogWarning(string message)
    {
        Brio.Log.Warning(message);
        if (_debugLog.Count < MaxDebugLogEntries)
        {
            using (_sharedListLock.EnterScope())
            {
                _debugLog.Add($"{DateTime.Now:HH:mm:ss.fff} [警告] {message}");
            }
        }
    }

    private void LogDebugLine(string message)
    {
        Brio.Log.Debug(message);
        if (_debugLog.Count < MaxDebugLogEntries)
        {
            using (_sharedListLock.EnterScope())
            {
                _debugLog.Add($"{DateTime.Now:HH:mm:ss.fff} [调试] {message}");
            }
        }
    }

    private static string DescribeExceptionChain(Exception? ex)
    {
        if (ex == null)
        {
            return "(无异常对象)";
        }
        StringBuilder stringBuilder = new StringBuilder();
        int num = 0;
        Exception ex2 = ex;
        while (ex2 != null && num < 8)
        {
            if (num > 0)
            {
                stringBuilder.AppendLine();
                stringBuilder.Append("  --- InnerException[").Append(num).Append("] ---");
            }
            stringBuilder.AppendLine();
            stringBuilder.Append(ex2.ToString());
            ex2 = ex2.InnerException!;
            num++;
        }
        return stringBuilder.ToString();
    }

    private void AddMetricRow(string row)
    {
        using (_sharedListLock.EnterScope())
        {
            _metrics.Add(row);
        }
    }

    private void AddEncoderFailPath(string path)
    {
        using (_sharedListLock.EnterScope())
        {
            if (!_encoderFailPaths.Contains(path))
            {
                _encoderFailPaths.Add(path);
            }
        }
    }

    [DllImport("user32.dll")]
    private static extern bool PrintWindow(nint hwnd, nint hdcBlt, uint nFlags);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(nint hWnd, out RECT lpRect);

    public BulkVfxCaptureCapability(Entity parent, WorldObjectService worldObjectService, VirtualCameraManager cameraManager, IFramework framework, IObjectTable objectTable, EnvironmentService environmentService, TimeService timeService, ActorRedrawService actorRedrawService)
        : base(parent)
    {
        _worldObjectService = worldObjectService;
        _cameraManager = cameraManager;
        _framework = framework;
        _objectTable = objectTable;
        _environmentService = environmentService;
        _timeService = timeService;
        _actorRedrawService = actorRedrawService;
        _refSet = _refNoChar;
        LoadVfxDurationTable();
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
            if ((path.EndsWith(".avfx", StringComparison.OrdinalIgnoreCase)) && seen.Add(path)) Paths.Add(path);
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
        if (_worldObjectService.CanCapture && !IsGenerating && !IsCapturingReference && !FreezeTestRunning && !IsDistanceScanning && Paths.Count != 0 && !string.IsNullOrWhiteSpace(OutputDirectory))
        {
            _cts = new CancellationTokenSource();
            IsGenerating = true;
            ProcessedCount = 0;
            _runWatch.Restart();
            EstimatedRemainingSeconds = 0.0;
            FailCount = 0;
            TotalCount = Paths.Count;
            StaticSuccessCount = 0;
            ActorSuccessCount = 0;
            ActorRetryCount = 0;
            _failedPaths.Clear();
            _noBoundsPaths.Clear();
            _invisiblePaths.Clear();
            _earlyEndedPaths.Clear();
            _encoderFailPaths.Clear();
            _rendersNothingPaths.Clear();
            _metrics.Clear();
            _debugLog.Clear();
            _referenceReport.Clear();
            _debugDumpCount = 0;
            _contentSignatures.Clear();
            _debugSuccessDumpCount = 0;
            _nullCaptureCount = 0;
            _backbufferCaptureFailures = 0;
            _backbufferCaptureDisabled = false;
            _staticBoundsMissStreak = 0;
            _actorBoundsMissStreak = 0;
            _engineBoundsDisabledForStatic = false;
            _actorBoundsPathAttempts = 0;
            _actorBoundsGaveUpThisPath = false;
            _actorBoundsCandidateRejects = 0;
            _actorBoundsUnionLoggedPath = string.Empty;
            _zoomChangedForPath = false;
            _referenceStaleWarned = false;
            _freezeFallbackWarned.Clear();
            BuildOutputNameMap();
            if (HideBrioOnGenerate)
            {
                UIManager.Instance.TemporarilyHideAllOpenWindows();
            }
            _ = RunGenerationAsync(_cts.Token);
        }
    }

    public void Cancel()
    {
        Log($"[BrioVfx] 收到取消请求（当前路径 {CurrentPath}，已处理 {ProcessedCount}/{TotalCount}），开始收尾");
        _cts?.Cancel();
    }

    public void StartDistanceScan()
    {
        if (_worldObjectService.CanCapture && !FreezeTestRunning && !IsDistanceScanning && !IsGenerating && !IsCapturingReference && !string.IsNullOrWhiteSpace(OutputDirectory))
        {
            _scanCts = new CancellationTokenSource();
            IsDistanceScanning = true;
            ScanProcessedCount = 0;
            ScanTotalCount = 0;
            ScanHitCount = 0;
            ScanFailCount = 0;
            ScanSkippedCount = 0;
            ScanRemainingSeconds = 0.0;
            ScanCurrentPath = string.Empty;
            LastDistanceScanSummary = string.Empty;
            _scanWatch.Restart();
            _debugLog.Clear();
            _actorBoundsCandidateRejects = 0;
            _actorBoundsProbeErrors = 0;
            _ = RunDistanceScanAsync(_scanCts.Token);
        }
    }

    public void CancelDistanceScan()
    {
        if (IsDistanceScanning)
        {
            Log($"[BrioVfx] 距离扫描: 收到停止请求（已扫 {ScanProcessedCount}/{ScanTotalCount}，命中 {ScanHitCount}，失败 {ScanFailCount}）→ 已写出的 CSV 行全部保留，下次启动会自动续扫");
            _scanCts?.Cancel();
        }
    }

    private static string FormatScanDuration(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds <= 0.0)
        {
            return "(估算中)";
        }
        return TimeSpan.FromSeconds(seconds).ToString("hh\\:mm\\:ss", CultureInfo.InvariantCulture);
    }

    private List<string> LoadDistanceScanTargets()
    {
        List<string> list = new List<string>();
        HashSet<string> hashSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string scanPathListFile = ScanPathListFile;
        bool flag = false;
        if (!string.IsNullOrWhiteSpace(scanPathListFile) && File.Exists(scanPathListFile))
        {
            try
            {
                string[] array = File.ReadAllLines(scanPathListFile);
                for (int i = 0; i < array.Length; i++)
                {
                    string text = array[i].Trim();
                    if (text.Length != 0 && !text.StartsWith('#') && text.StartsWith("vfx/", StringComparison.OrdinalIgnoreCase) && hashSet.Add(text))
                    {
                        list.Add(text);
                    }
                }
                flag = true;
            }
            catch (Exception exception)
            {
                Brio.Log.Error(exception, "[BrioVfx] 距离扫描: 读取路径清单失败，改用批量窗口里的清单: " + scanPathListFile);
            }
        }
        if (!flag || list.Count == 0)
        {
            foreach (string path in Paths)
            {
                string text2 = path.Trim();
                if (text2.Length != 0 && text2.StartsWith("vfx/", StringComparison.OrdinalIgnoreCase) && hashSet.Add(text2))
                {
                    list.Add(text2);
                }
            }
            Log($"[BrioVfx] 距离扫描: 路径来源=批量窗口清单（{scanPathListFile} 不存在 / 读不到 / 没有 vfx/ 行），vfx/ 开头 {list.Count} 条");
        }
        else
        {
            Log($"[BrioVfx] 距离扫描: 路径来源={scanPathListFile}，vfx/ 开头 {list.Count} 条");
        }
        return list;
    }

    private static HashSet<string> LoadScannedPaths(string csvPath)
    {
        HashSet<string> hashSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!File.Exists(csvPath))
            {
                return hashSet;
            }
            string[] array = File.ReadAllLines(csvPath);
            for (int i = 0; i < array.Length; i++)
            {
                string text = array[i].Trim();
                if (text.Length != 0 && !text.StartsWith('#'))
                {
                    int num = text.IndexOf(',');
                    string text2 = ((num > 0) ? text.Substring(0, num) : text).Trim();
                    if (text2.Length != 0 && !string.Equals(text2, "path", StringComparison.OrdinalIgnoreCase))
                    {
                        hashSet.Add(text2);
                    }
                }
            }
        }
        catch (Exception exception)
        {
            Brio.Log.Error(exception, "[BrioVfx] 距离扫描: 读取已有 CSV 失败（本次当作没有历史记录）: " + csvPath);
        }
        return hashSet;
    }

    private static void AppendDistanceScanRow(string csvPath, string path, float diagonal, float distance)
    {
        string text = ((distance < 0f) ? string.Empty : diagonal.ToString("F4", CultureInfo.InvariantCulture));
        string text2 = distance.ToString("F4", CultureInfo.InvariantCulture);
        File.AppendAllText(csvPath, path + "," + text + "," + text2 + ",scan" + Environment.NewLine, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    private void NoteScanFail(string path, string reason)
    {
        LogWarning($"[BrioVfx] 距离扫描失败: path={path} 原因={reason} → 已写一行 distance=-1（下次续扫会跳过；需要重扫请删掉该行）");
    }

    private async Task RunDistanceScanAsync(CancellationToken token)
    {
        string csvPath = DistanceScanOutputPath;
        string summary = string.Empty;
        try
        {
            Directory.CreateDirectory(OutputDirectory);
            HashSet<string> alreadyScanned = LoadScannedPaths(csvPath);
            List<string> targets = LoadDistanceScanTargets();
            ScanTotalCount = targets.Count;
            if (!File.Exists(csvPath))
            {
                File.WriteAllText(csvPath, "path,diagonal,distance,source" + Environment.NewLine, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            }
            int pending = 0;
            foreach (string item in targets)
            {
                if (!alreadyScanned.Contains(item))
                {
                    pending++;
                }
            }
            Log($"[BrioVfx] ==== 距离扫描开始：清单 {targets.Count} 条，已有记录 {alreadyScanned.Count} 条（断点续扫会跳过），本次待扫 {pending} 条，输出 {csvPath} ====");
            Log($"[BrioVfx] 距离扫描: 扫描期间不录制 / 不评分 / 不编码（只读包围盒）；每条之间 ≥ {Math.Max(0, MinSpawnIntervalMs)}ms；distance = clamp(diagonal / (2 × FillRatio {FillRatio.ToString("F4", CultureInfo.InvariantCulture)}), {ResolveActorMinCameraDistance().ToString("F2", CultureInfo.InvariantCulture)}, {ResolveActorMaxCameraDistance().ToString("F2", CultureInfo.InvariantCulture)})");
            await EnsureReferenceVfxObjectVTableAsync(token);
            if (pending == 0)
            {
                Log($"[BrioVfx] 距离扫描: 清单里的 {targets.Count} 条**全部**已有记录 → 无需扫描（要重扫请删掉 {"actor_distances_scan.csv"} 对应行）");
            }
            foreach (string path in targets)
            {
                token.ThrowIfCancellationRequested();
                if (alreadyScanned.Contains(path))
                {
                    ScanSkippedCount++;
                    continue;
                }
                ScanCurrentPath = path;
                CurrentPath = path;
                await ThrottleSpawnAsync("距离扫描", token);
                bool flag = await ScanOneDistanceAsync(path, csvPath, token);
                ScanProcessedCount++;
                if (flag)
                {
                    ScanHitCount++;
                }
                else
                {
                    ScanFailCount++;
                }
                double num = _scanWatch.Elapsed.TotalSeconds / (double)Math.Max(1, ScanProcessedCount);
                int num2 = Math.Max(0, pending - ScanProcessedCount);
                ScanRemainingSeconds = num * (double)num2;
                if (ScanProcessedCount % 50 == 0)
                {
                    Log($"[BrioVfx] 距离扫描进度: 已扫 {ScanProcessedCount} / 总数 {ScanTotalCount}，命中 {ScanHitCount}，失败 {ScanFailCount}，跳过(已记录) {ScanSkippedCount}，预计剩余 {FormatScanDuration(ScanRemainingSeconds)}，当前 {Path.GetFileName(path)}");
                    FlushDebugLog();
                }
            }
            summary = $"成功 {ScanHitCount} 条 / 失败 {ScanFailCount} 条 / 跳过(已记录) {ScanSkippedCount} 条 / 总耗时 {FormatScanDuration(_scanWatch.Elapsed.TotalSeconds)} / 输出文件 {csvPath}";
        }
        catch (OperationCanceledException)
        {
            summary = $"已停止（用户取消）：成功 {ScanHitCount} 条 / 失败 {ScanFailCount} 条 / 跳过(已记录) {ScanSkippedCount} 条 / 总耗时 {FormatScanDuration(_scanWatch.Elapsed.TotalSeconds)} / 已扫的 CSV 行全部保留 → {csvPath}";
        }
        catch (Exception ex2)
        {
            Brio.Log.Error(ex2, "[BrioVfx] 距离扫描整体失败");
            summary = $"异常中断：成功 {ScanHitCount} 条 / 失败 {ScanFailCount} 条 / 已扫的 CSV 行全部保留 → {csvPath}（异常={ex2.GetType().Name}: {ex2.Message}）";
        }
        finally
        {
            IsDistanceScanning = false;
            CurrentPath = string.Empty;
            ScanCurrentPath = string.Empty;
            ScanRemainingSeconds = 0.0;
            _scanCts?.Dispose();
            _scanCts = null;
            _scanWatch.Stop();
            DestroyLiveVfx("距离扫描收尾");
            ReleaseCaptureObjects();
            LastDistanceScanSummary = summary;
            Log("[BrioVfx] 距离扫描结束: " + summary);
            FlushDebugLog();
        }
    }

    private async Task<bool> ScanOneDistanceAsync(string path, string csvPath, CancellationToken token)
    {
        try
        {
            ActorVfxObject? spawned = await _worldObjectService.SpawnActorVfxLikeUiAsync(path, ActorVfxObject.ActorVfxKind.Actor);
            if (spawned == null)
            {
                AppendDistanceScanRow(csvPath, path, -1f, -1f);
                NoteScanFail(path, "生成失败（无目标角色 / 指针闸门拦截 / 引擎返回 null）");
                return false;
            }
            _liveVfx = spawned;
            _vfxLifeWatch.Restart();
            TrackSpawnedForCapture(spawned);
            await WaitForVfxReadyAsync(spawned, token);
            await WaitForActorVfxAppearAsync(spawned, token);
            ActorEngineBoundsResult? found = null;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                token.ThrowIfCancellationRequested();
                ActorVfxObject probe = spawned;
                found = await _framework.RunOnFrameworkThread(() => TryGetActorEngineBounds(probe));
                if (found.HasValue)
                {
                    break;
                }
                await WaitFrames(6, token);
            }
            if (!found.HasValue)
            {
                AppendDistanceScanRow(csvPath, path, -1f, -1f);
                NoteScanFail(path, "3 次都读不到引擎包围盒");
                return false;
            }
            ActorEngineBoundsResult valueOrDefault = found.GetValueOrDefault();
            float diagonal = valueOrDefault.Bounds.Diagonal;
            float distance = Math.Clamp(diagonal / (2f * MathF.Max(0.05f, FillRatio)), ResolveActorMinCameraDistance(), ResolveActorMaxCameraDistance());
            AppendDistanceScanRow(csvPath, path, diagonal, distance);
            Log($"[BrioVfx] 距离扫描: path={path} 对角={diagonal.ToString("F4", CultureInfo.InvariantCulture)} 距离={distance.ToString("F4", CultureInfo.InvariantCulture)} 命中实例数={valueOrDefault.HitInstanceCount} 各实例对角=({valueOrDefault.InstanceDiagonals ?? "(无)"}) 来源=scan");
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex2)
        {
            Brio.Log.Error(ex2, "[BrioVfx] 距离扫描单条失败: " + path);
            try
            {
                AppendDistanceScanRow(csvPath, path, -1f, -1f);
            }
            catch (Exception exception)
            {
                Brio.Log.Error(exception, "[BrioVfx] 距离扫描: 写失败行失败: " + path);
            }
            NoteScanFail(path, ex2.GetType().Name + ": " + ex2.Message);
            return false;
        }
        finally
        {
            DestroyLiveVfx("距离扫描 " + path);
        }
    }

    private async Task RunGenerationAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(1000, token);
            Directory.CreateDirectory(OutputDirectory);
            await CaptureCameraBaselineAsync();
            await CaptureEnvironmentBaselineAsync();
            List<string> paths = new List<string>(Paths);
            Log($"[BrioVfx] ==== 本轮开始：{paths.Count} 条路径，输出目录 {OutputDirectory} ====");
            await EnsureReferenceVfxObjectVTableAsync(token);
            Log($"[BrioVfx] 环境：角色特效生命周期挂钩={(ActorVfxFallbackPossible ? "可用" : "不可用（角色特效兜底会失败）")}，编码器={VfxPreviewEncoder.ResolveEncoder(EncoderPath) ?? "(未找到)"}，编码档位={WebpMethod}，输出边长={OutputSize}");
            Log("[BrioVfx] 截图来源：" + (UseGameBackbufferCapture ? "游戏交换链后备缓冲（只含游戏自己渲染的画面）" : "抓窗口（会把压在窗口上的其它内容一起抓进来）"));
            LoadVfxDurationTable();
            double num = EstimateEncodeSeconds();
            string value = (UseMp4Output ? $"MP4/NVENC GPU 编码估算 {12.0:F0}ms/帧" : $"{WebpMethod} 档、{WebpQuality:F0} 质量");
            Log($"[BrioVfx] 估算编码耗时: 约 {num:F1} 秒/条（{value}、{OutputSize}px、并发 {MaxConcurrentEncodes} 条）→ 本批 {Paths.Count} 条约 {num * (double)Paths.Count / 60.0:F0} 分钟");
            (double, double, double) tuple = EstimatePerPathCost();
            double num2 = tuple.Item1 + tuple.Item2 + tuple.Item3;
            Log($"[BrioVfx] 耗时估算: 每条 ≈ 录制 {tuple.Item1:F1}s + 取景/试拍 {tuple.Item2:F1}s + 编码 {tuple.Item3:F1}s = {num2:F1}s → 本批 {Paths.Count} 条约 {num2 * (double)Paths.Count / 60.0:F0} 分钟（时长表和时间轴均未覆盖的路径按 {MaxLoopSeconds} 秒上限计）");
            Log(RecordEveryVariant ? $"[BrioVfx] 变体搜索：每条最多录 {RecordingsPerPath} 段 = {MaxAngleAttempts} 个角度 + {MaxScaleVariants} 个缩放 + {MaxPanVariants} 个相机位置 + {MaxCompositionReframes} 次构图重缩放；只有最高分那一段会被编码，提前结束={(StopWhenScoreGoodEnough ? "开" : "关")}" : $"[BrioVfx] 变体搜索已关闭：每条只录 1 段，构图够好（≥{CompositionGoodEnoughScore:F2}）就采用");
            Log(ActorDistanceVariants ? $"[BrioVfx] actor 距离变体：角色/状态/目标路径 = 固定 {ActorVfxFramingDistances.Length} 档距离 [{DescribeDistanceLadder(ResolveActorFramingDistances())}] 各录 1 段比较片段 + 1 段正常速度定稿（评分用现成的 FinalScoreOf，取最高分那一档）→ 单条 actor 路径比较阶段录制段数 {RecordingsPerPath} → {ActorVfxFramingDistances.Length}；角度固定为采集参考帧时的角度、只改相机距离" : "[BrioVfx] actor 距离变体已关闭（ActorDistanceVariants=false）：actor 路径退回单段录制（距离取档位表第一档）");
            if (FastCompareRecordings)
            {
                Log($"[BrioVfx] 加速比较：寿命 ≥ {FastSearchMinLifeMs}ms 的特效在比较阶段会被加速，把整条特效压进 {FastCompareFrames} 帧（约 {(double)FastCompareFrames / Math.Max(1.0, EstimatedCaptureFps):F1} 秒墙钟、上限 {MaxFastCompareSpeed:F0}×）；" + "抓到几帧就删几帧，只有最终成片按正常速度重录");
            }
            if (UseGameBackbufferCapture)
            {
                Bitmap? bitmap = GameFrameCapture.TryCapture();
                if (bitmap != null)
                {
                    Log($"[BrioVfx] 后备缓冲抓帧成功：{bitmap.Width}x{bitmap.Height} DXGI_FORMAT={GameFrameCapture.LastFormat}");
                    bitmap.Dispose();
                }
                else
                {
                    LogWarning("[BrioVfx] 后备缓冲抓帧失败（" + GameFrameCapture.LastError + "），本轮会回退为抓窗口");
                }
            }
            foreach (string path in paths)
            {
                if (!token.IsCancellationRequested)
                {
                    CurrentPath = path;
                    await VerifyEnvironmentBeforePathAsync(path);
                    try
                    {
                        await CaptureVfxAsync(path, token);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch (Exception ex2)
                    {
                        Brio.Log.Error(ex2, "批量 VFX 拍摄失败: " + path);
                        _debugLog.Add($"{DateTime.Now:HH:mm:ss.fff} [异常] {path}: {ex2.Message}");
                        _debugLog.Add($"{DateTime.Now:HH:mm:ss.fff} [异常堆栈] {path}:{Environment.NewLine}{DescribeExceptionChain(ex2)}");
                        FailCount++;
                        _failedPaths.Add(path);
                    }
                    ProcessedCount++;
                    int val = paths.Count - ProcessedCount;
                    (double, double, double) tuple2 = EstimatePerPathCost();
                    EstimatedRemainingSeconds = (double)Math.Max(0, val) * (tuple2.Item1 + tuple2.Item2 + tuple2.Item3);
                    if (ProcessedCount % 10 == 0)
                    {
                        FlushDebugLog();
                    }
                    continue;
                }
                break;
            }
        }
        finally
        {
            CurrentPath = string.Empty;
            _runWatch.Stop();
            _cts?.Dispose();
            _cts = null;
            DestroyLiveVfx("整轮收尾");
            ReleaseCaptureObjects();
            if (HideBrioOnGenerate)
            {
                UIManager.Instance.ReopenAllTemporarilyHiddenWindows();
            }
            try
            {
                await RestoreCameraBaselineAsync("本轮结束");
                await FinishEnvironmentGuardAsync();
                // Wait asynchronously so a new job cannot reuse the previous job's output and metrics.
                await Task.WhenAll(_pendingEncodes.ToArray());
                ExportReports();
            }
            catch (Exception ex)
            {
                Brio.Log.Error(ex, "批量拍摄收尾失败");
            }
            finally
            {
                _pendingEncodes.Clear();
                IsGenerating = false;
            }
        }
    }

    private async Task CaptureEnvironmentBaselineAsync()
    {
        try
        {
            EnvironmentGuard? guard = Guard;
            if (guard == null)
            {
                Log("[环境守护] 未启用（「拍摄期间锁定环境」已关闭），不记录基准、不写回环境");
                return;
            }
            await guard.CaptureAsync();
            if (guard.Active)
            {
                Log("[环境守护] 已记录基准: " + await guard.DescribeAsync());
            }
            else
            {
                LogWarning("[环境守护] 记录基准失败（取不到环境管理器），本轮不锁定环境，拍摄继续");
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
            if (guard is { Active: true } && await guard.VerifyAndRestoreAsync())
            {
                LogWarning($"[环境守护] 检测到环境被重置，已恢复（第 {ProcessedCount + 1} 条 path={path} 恢复内容={guard.LastChangedSections} 累计={guard.RestoreCount} 次）");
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
                    Log("[环境守护] 本轮没有可用基准，环境未被改动");
                    return;
                }
                object obj = environmentGuard.RestoreCount;
                object arg = obj;
                Log($"[环境守护] 本轮结束：累计恢复 {arg} 次，当前状态: {await environmentGuard.DescribeAsync()}；" + "不主动恢复（基准即用户开跑时的背景，保持即可）");
            }
        }
        catch (Exception exception)
        {
            Brio.Log.Error(exception, "[环境守护] 收尾记录环境状态时出错");
        }
    }

    private async Task ThrottleSpawnAsync(string reason, CancellationToken token)
    {
        int num = Math.Max(0, MinSpawnIntervalMs);
        long tickCount = Environment.TickCount64;
        if (num > 0 && _lastSpawnTickMs >= 0)
        {
            long num2 = tickCount - _lastSpawnTickMs;
            long num3 = num - num2;
            if (num3 > 0)
            {
                Brio.Log.Debug($"[BrioVfx] 生成/重播限速：实际等待 {num3}ms（下限 {num}ms，距上次 {num2}ms，原因：{reason}） ({CurrentPath})");
                await Task.Delay((int)num3, token);
            }
            else
            {
                Brio.Log.Debug($"[BrioVfx] 生成/重播限速：无需等待（距上次 {num2}ms ≥ 下限 {num}ms，原因：{reason}） ({CurrentPath})");
            }
        }
        _lastSpawnTickMs = Environment.TickCount64;
    }

    private async Task CaptureVfxAsync(string path, CancellationToken token)
    {
        if (SpawnMode != BulkVfxSpawnMode.StaticThenActorFallback)
        {
            var actorVfxKind = SpawnMode switch
            {
                BulkVfxSpawnMode.Status => ActorVfxObject.ActorVfxKind.Status,
                BulkVfxSpawnMode.Target => ActorVfxObject.ActorVfxKind.Target,
                _ => ActorVfxObject.ActorVfxKind.Actor
            };
            string value = ActorVfxObject.KindName(actorVfxKind);
            Log($"[BrioVfx] 生成模式={value}（绑定「{ActorVfxTargetName}」）: {path}");
            if (await TryCaptureVfxAsync(path, useActor: true, token, actorVfxKind))
            {
                ActorSuccessCount++;
                return;
            }
            _invisiblePaths.Add(path);
            FailCount++;
            return;
        }
        _allBlackAngleStreak = 0;
        bool flag = await _framework.RunOnFrameworkThread(() => VfxBindingInspector.IsActorBound(path));
        if (flag && (path.StartsWith("bg/", StringComparison.OrdinalIgnoreCase) || path.StartsWith("bgcommon/", StringComparison.OrdinalIgnoreCase)))
        {
            Log("[BrioVfx] 路径分类: path=" + path + " actor-bound=否（强制静态：bg/ 或 bgcommon/ 是场景静态特效，不走角色通路） 依据=" + VfxBindingInspector.Describe(path));
            flag = false;
        }
        if (flag)
        {
            Log($"[BrioVfx] 路径分类: path={path} actor-bound=是 依据=VfxBindingInspector（{VfxBindingInspector.Describe(path)}） → 直接走 actor 路径（跳过静态尝试）");
            if (await TryCaptureVfxAsync(path, useActor: true, token))
            {
                ActorSuccessCount++;
                return;
            }
            _invisiblePaths.Add(path);
            FailCount++;
            return;
        }
        Log($"[BrioVfx] 路径分类: path={path} actor-bound=否 依据=VfxBindingInspector（{VfxBindingInspector.Describe(path)}） → 静态通路（与改动前一致）");
        if (await TryCaptureVfxAsync(path, useActor: false, token))
        {
            StaticSuccessCount++;
            return;
        }
        if (!AllowActorFallback)
        {
            _invisiblePaths.Add(path);
            FailCount++;
            return;
        }
        ActorRetryCount++;
        if (await TryCaptureVfxAsync(path, useActor: true, token, ActorVfxObject.ActorVfxKind.Actor))
        {
            _noBoundsPaths.RemoveAll((string p) => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
            _earlyEndedPaths.RemoveAll((string p) => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
            _metrics.RemoveAll((string line) => line.StartsWith(path + ",static,", StringComparison.OrdinalIgnoreCase));
            ActorSuccessCount++;
        }
        else
        {
            _invisiblePaths.Add(path);
            FailCount++;
        }
    }

    private async Task<bool> TryCaptureVfxAsync(string path, bool useActor, CancellationToken token, ActorVfxObject.ActorVfxKind kind = ActorVfxObject.ActorVfxKind.Actor)
    {
        string kindName = ((kind == ActorVfxObject.ActorVfxKind.Status) ? "状态特效" : "角色特效");
        _zoomChangedForPath = false;
        _actorCameraPolicyLogged = false;
        _actorMissingBandReferenceWarned = false;
        _actorVariantDistance = 0f;
        bool actorCameraDistanceAndAngleOnly = useActor && ActorCameraDistanceAndAngleOnly;
        _pathReferenceIndex = 0;
        _pathReferenceDistanceMatched = false;
        _actorBoundsPathAttempts = 0;
        _actorBoundsGaveUpThisPath = false;
        PrimePathRecordCap(path, useActor);
        await RestoreCameraBaselineAsync("本路径开始前");
        _cameraPanOffset = System.Numerics.Vector3.Zero;
        _cameraPannedForPath = false;
        _savedTargetOffset = _baselineTargetOffset;
        _lastFramingSummary = string.Empty;
        Bitmap? debugBestFrame = null;
        double debugBestCoverage = -1.0;
        string debugNote = string.Empty;
        ActorVfxTargetVisibilityLease actorTargetVisibilityLease = ActorVfxTargetVisibilityLease.None;
        bool result = false;
        try
        {
            _refSet = SelectReferenceSetForPath(useActor, path);
            await ThrottleSpawnAsync(useActor ? ("首次生成(" + kindName + ")") : "首次生成(静态)", token);
            IGameObject? preResolvedTarget = null;
            string preResolvedTargetName = string.Empty;
            string preResolvedTargetDesc = string.Empty;
            if (useActor)
            {
                var tuple = await _worldObjectService.ResolveActorVfxTargetAsync();
                preResolvedTarget = tuple.Item1;
                preResolvedTargetName = tuple.Item3;
                preResolvedTargetDesc = tuple.Item2;
                if (preResolvedTarget != null)
                {
                    nint address = preResolvedTarget.Address;
                    List<(string, bool)> list = new List<(string, bool)>();
                    ActorVfxTargetVisibilityLease none = ActorVfxTargetVisibilityLease.None;
                    actorTargetVisibilityLease = none;
                    foreach (var item7 in list)
                    {
                        if (item7.Item2)
                        {
                            LogWarning(item7.Item1);
                        }
                        else
                        {
                            Log(item7.Item1);
                        }
                    }
                    Log($"[BrioVfx] 目标角色: 目标=0x{address:X} 名称=「{preResolvedTargetName}」 解析={preResolvedTargetDesc} 角色可见性=由用户自己控制（代码不再改动 ✓） 顺序=先解析目标、再生成特效 path={path}");
                }
                else
                {
                    LogWarning("[BrioVfx] 目标角色显示(生成之前): 解析不到目标角色（未选演员且本地角色不可用）→ 不显示、不失败，按原样生成 path=" + path);
                }
            }
            IWorldObject? spawned;
            if (!useActor)
            {
                spawned = await _worldObjectService.SpawnStaticVfxAsync(path, allowActorRedirect: false);
            }
            else
            {
                spawned = await _worldObjectService.SpawnActorVfxLikeUiAsync(path, kind);
            }
            if (spawned is { IsValid: false }) _worldObjectService.Destroy(spawned);
            if (spawned == null || !spawned.IsValid)
            {
                LogWarning("[BrioVfx] 生成失败或对象无效: " + path + " (模式=" + (useActor ? kindName : "static") + (useActor ? (", 目标角色=「" + ActorVfxTargetName + "」, 角色特效生命周期挂钩=" + (ActorVfxFallbackPossible ? "可用" : "不可用")) : string.Empty) + ")");
                result = false;
            }
            else
            {
                if (spawned is StaticVfxObject staticVfxObject)
                {
                    staticVfxObject.IsLooping = true;
                }
                _liveVfx = spawned;
                _vfxLifeWatch.Restart();
                TrackSpawnedForCapture(spawned);
                if (useActor && spawned is ActorVfxObject actorVfxObject2)
                {
                    IGameObject? targetObject = actorVfxObject2.TargetObject;
                    if (preResolvedTarget == null)
                    {
                        LogWarning($"[BrioVfx] 目标角色核对(生成之后): 生成前没解析到目标，但生成出的对象带着目标 0x{targetObject?.Address ?? IntPtr.Zero:X}（「{actorVfxObject2.TargetName}」）→ 前后不一致（只记录，不失败）path={path}");
                    }
                    else if (targetObject == null || targetObject.Address != preResolvedTarget.Address)
                    {
                        LogWarning($"[BrioVfx] 目标角色核对(生成之后): 前后**不是**同一个目标 → 生成前=0x{preResolvedTarget.Address:X}（「{preResolvedTargetName}」/ {preResolvedTargetDesc}） 生成后=0x{targetObject?.Address ?? IntPtr.Zero:X}（「{actorVfxObject2.TargetName}」）；已显示的是**生成前**那个角色，此处只记 Warn、不改动任何角色的可见性、不失败 path={path}");
                    }
                    else
                    {
                        Log($"[BrioVfx] 目标角色核对(生成之后): 一致（同一个实例）目标=0x{targetObject.Address:X} 名称=「{actorVfxObject2.TargetName}」 path={path}");
                    }
                }
                if (!(await WaitForVfxReadyAsync(spawned, token)))
                {
                    _earlyEndedPaths.Add(path);
                    Log("[BrioVfx] 特效在准备阶段就结束: " + path);
                    result = false;
                }
                else
                {
                    bool fitted = await FitVfxAsync(spawned, useActor, token);
                    if (!fitted && !useActor)
                    {
                        _noBoundsPaths.Add(path);
                    }
                    Log($"[BrioVfx] 开始拍摄 {path} 模式={(useActor ? kindName : "static")} 取景={(fitted ? "成功" : "失败")} 对照组={((!HasReferenceImages) ? "无" : (ReferenceIsBlank ? "已采(纯黑)" : "已采"))} {_lastFramingSummary}");
                    List<System.Numerics.Vector2> angles = new List<System.Numerics.Vector2>(CameraAngles);
                    List<int> angleReferenceIndex = new List<int>(angles.Count);
                    for (int i = 0; i < angles.Count; i++)
                    {
                        angleReferenceIndex.Add(i);
                    }
                    System.Numerics.Vector2 actorFixedAngle = default;
                    List<float>? actorDistanceVariants = null;
                    if (useActor)
                    {
                        System.Numerics.Vector2 fixedAngle = ResolveActorCameraAngle(out string angleSource);
                        angles.Clear();
                        angles.Add(fixedAngle);
                        (int, bool, float, float) tuple2 = await ResolveActorReferenceIndexAsync(path);
                        int item = tuple2.Item1;
                        bool item2 = tuple2.Item2;
                        float item3 = tuple2.Item3;
                        float item4 = tuple2.Item4;
                        _pathReferenceIndex = item;
                        _pathReferenceDistanceMatched = item2;
                        angleReferenceIndex.Clear();
                        angleReferenceIndex.Add(item);
                        string value = ((item >= 0 && item < _referenceImages.Count) ? DescribeReferenceFrame(_refSet, item) : "(无)");
                        Log($"[BrioVfx] 参考帧选择: 类型=actor 使用={_pathReferenceName} 角度={DescribeCameraAngle(fixedAngle)} 参考帧={value} 相机距离={item3:F2} 档距={item4:F2} 距离吻合={(item2 ? "是" : "否(本路径不拿参考帧做判定)")} path={path}");
                        Log($"[BrioVfx] actor 角度应用: 使用{((angleSource == "参考帧采集") ? "采集时角度" : "属性角度")}={DescribeCameraAngle(fixedAngle)}（来源={angleSource}）{(AutoProbeAngles ? "已跳过角度探测" : "角度探测本就关闭")}（角度表只保留这一个角度）path={path}");
                        LogActorCameraPolicyOnce(path);
                        actorFixedAngle = fixedAngle;
                        if (actorCameraDistanceAndAngleOnly && ActorDistanceVariants)
                        {
                            actorDistanceVariants = ResolveActorFramingDistances();
                            if (actorDistanceVariants.Count <= 1)
                            {
                                actorDistanceVariants = null;
                            }
                        }
                        if (actorDistanceVariants != null)
                        {
                            Log($"[BrioVfx] actor 距离变体: 本轮遍历固定 {actorDistanceVariants.Count} 档距离 [{DescribeDistanceLadder(actorDistanceVariants)}]（角度固定={DescribeCameraAngle(fixedAngle)} 不动）→ 每档各录一段、用现成的 FinalScoreOf 打分、取最高分那段定稿 path={path}");
                        }
                    }
                    else
                    {
                        Log($"[BrioVfx] 参考帧选择: 类型=static 使用={_pathReferenceName} 角度=角度表({angles.Count} 档) 参考帧={(HasReferenceImages ? $"angle_XX.png 共 {_referenceImages.Count} 张" : "(无)")} path={path}");
                    }
                    await EnsureFreshVfxAsync(token);
                    bool preRestartFailed = _liveVfx == null;
                    if (preRestartFailed)
                    {
                        LogWarning("[BrioVfx] 重新生成失败且旧对象已销毁，跳过本路径 " + path);
                    }
                    if (useActor && !preRestartFailed)
                    {
                        await WaitForActorVfxAppearAsync(_liveVfx ?? spawned, token);
                    }
                    if (AutoProbeAngles && !useActor)
                    {
                        (int, double, bool) tuple3 = await ProbeBestAngleAsync(token);
                        if (tuple3.Item3 && tuple3.Item1 >= 0 && tuple3.Item1 < angles.Count)
                        {
                            int item5 = tuple3.Item1;
                            System.Numerics.Vector2 item6 = angles[item5];
                            int num = angleReferenceIndex[item5];
                            angles.RemoveAt(item5);
                            angleReferenceIndex.RemoveAt(item5);
                            angles.Insert(0, item6);
                            angleReferenceIndex.Insert(0, num);
                            Log($"[BrioVfx] 采用探测出的最佳角度作为起始角度: yaw={item6.X * 180f / (float)Math.PI:F0}° pitch={item6.Y * 180f / (float)Math.PI:F0}°（参考帧#{num}）");
                        }
                    }
                    double bestCoverage = 0.0;
                    double bestRoiCoverage = 0.0;
                    double bestEnergy = 0.0;
                    bool bestHadReference = false;
                    Recording? bestRecording = null;
                    int maxAngleAttempts = ((!preRestartFailed) ? (actorDistanceVariants?.Count ?? Math.Clamp(MaxAngleAttempts, 1, angles.Count)) : 0);
                    int compositionRetries = 0;
                    int compositionReframes = 0;
                    Recording? bestCandidate = null;
                    float bestCandidateScore = float.MinValue;
                    _actorBestCompareScore = float.MinValue;
                    int bestCandidateAngle = -1;
                    float bestCandidateDistance = 0f;
                    int angleIndex = 0;
                    while (true)
                    {
                        float score;
                        if (angleIndex < maxAngleAttempts)
                        {
                            token.ThrowIfCancellationRequested();
                            int index = angleIndex;
                            if (actorDistanceVariants == null)
                            {
                                await _framework.RunOnFrameworkThread(() =>
                                {
                                    VirtualCamera? currentCamera = _cameraManager.CurrentCamera;
                                    if (currentCamera != null && currentCamera.IsActiveCamera && !currentCamera.IsFreeCamera)
                                    {
                                        currentCamera.Angle = angles[index];
                                    }
                                });
                                await WaitFrames(3, token);
                            }
                            else
                            {
                                float bandDistance = actorDistanceVariants[Math.Clamp(angleIndex, 0, actorDistanceVariants.Count - 1)];
                                System.Numerics.Vector2 bandAngle = actorFixedAngle;
                                await _framework.RunOnFrameworkThread(() =>
                                {
                                    VirtualCamera? currentCamera = _cameraManager.CurrentCamera;
                                    if (currentCamera != null && currentCamera.IsActiveCamera && !currentCamera.IsFreeCamera)
                                    {
                                        currentCamera.Angle = bandAngle;
                                        currentCamera.Zoom = bandDistance;
                                    }
                                });
                                _zoomChangedForPath = true;
                                _actorVariantDistance = bandDistance;
                                bool flag = TryMatchReferenceBand(_refSet, bandDistance, out var index2, out var band, out var delta);
                                _pathReferenceIndex = index2;
                                _pathReferenceDistanceMatched = flag;
                                if (angleReferenceIndex.Count > 0)
                                {
                                    angleReferenceIndex[0] = index2;
                                }
                                Log($"[BrioVfx] actor 距离变体[{bandDistance.ToString("F2", CultureInfo.InvariantCulture)}]: 相机只改距离（角度固定={DescribeCameraAngle(bandAngle)}）参考帧档=#{index2}({band.ToString("F2", CultureInfo.InvariantCulture)}) 相差={delta.ToString("F2", CultureInfo.InvariantCulture)} 距离吻合={(flag ? "是" : "否")} path={path}");
                                if (!flag && !_actorMissingBandReferenceWarned)
                                {
                                    _actorMissingBandReferenceWarned = true;
                                    LogWarning($"[BrioVfx] actor 距离变体[{bandDistance.ToString("F2", CultureInfo.InvariantCulture)}]: 缺少该档参考帧（最近档 #{index2}({band.ToString("F2", CultureInfo.InvariantCulture)}) 不吻合）→ 该档退化为「抓帧非全黑」弱判据（不退回包围盒判定）path={path}");
                                }
                                await WaitFrames(3, token);
                                await EnsureFreshVfxAsync(token);
                                if (_liveVfx != null)
                                {
                                    await WaitForActorVfxAppearAsync(_liveVfx, token);
                                }
                            }
                            Bitmap? reference = null;
                            if (!PathReferenceAllowed)
                            {
                                if (!_referenceStaleWarned)
                                {
                                    _referenceStaleWarned = true;
                                    LogWarning("[BrioVfx] 为角色特效调整过相机距离，这类路径跳过对照组可见性判定（指标 referenceUsed=0）");
                                }
                            }
                            else
                            {
                                int num2;
                                if (actorDistanceVariants != null)
                                {
                                    num2 = _pathReferenceIndex;
                                }
                                else
                                {
                                    num2 = ((angleIndex < angleReferenceIndex.Count) ? angleReferenceIndex[angleIndex] : angleIndex);
                                }
                                if (HasReferenceImages && num2 >= 0 && num2 < _referenceImages.Count)
                                {
                                    reference = _referenceImages[num2];
                                }
                            }
                            if (actorCameraDistanceAndAngleOnly)
                            {
                                Log("[BrioVfx] actor 相机策略: 已跳过 相机平移居中（改 TargetOffset 属移动相机位置，本轮只允许改距离+固定角度） path=" + path);
                            }
                            else
                            {
                                bool flag2 = reference != null && CenterByCameraPan && !_cameraPannedForPath;
                                if (flag2)
                                {
                                    flag2 = await CenterContentByCameraPanAsync(reference, token);
                                }
                                if (flag2)
                                {
                                    if (!_referenceStaleWarned)
                                    {
                                        _referenceStaleWarned = true;
                                        LogWarning("[BrioVfx] 为取景平移过相机，这类路径跳过对照组可见性判定（否则平移后的画面会被误判为“整幅都变了”）");
                                    }
                                    reference = null;
                                }
                            }
                            Recording? recording = await RecordComparisonClipAsync(spawned, reference, token);
                            if (recording == null || recording.Frames.Count == 0)
                            {
                                Log($"[BrioVfx] 角度{angleIndex}: 录制没有产出任何帧（截图失败或特效已消失）: {path}");
                                goto IL_475e;
                            }
                            if (recording.NonBlankPct <= 0.0)
                            {
                                _allBlackAngleStreak++;
                                Log($"[BrioVfx] 角度{angleIndex}: 整段全黑（NonBlankPct=0）→ 连续全黑第 {_allBlackAngleStreak}/{BlackFrameSkipAfterAngles} 次（{((_allBlackAngleStreak >= BlackFrameSkipAfterAngles) ? "达到上限，跳过该路径 ✓" : "再试 1 个角度 ✓")}） ({path})");
                                if (_allBlackAngleStreak >= BlackFrameSkipAfterAngles)
                                {
                                    DisposeRecordingFrames(recording);
                                    _allBlackSkippedPaths.Add(path);
                                    break;
                                }
                            }
                            else
                            {
                                _allBlackAngleStreak = 0;
                            }
                            if (SlowMotionWhenFewFrames && recording.Frames.Count < MinDesiredFrames && (recording.LoopDetected || recording.EndedByEmptiness))
                            {
                                await TryReshootWithSlowMotionAsync(_liveVfx ?? spawned, reference, recording, token);
                            }
                            Log($"[BrioVfx] 角度{angleIndex}: 帧数={recording.Frames.Count} 整帧覆盖率={recording.MaxCoverage:F5} 区域覆盖率={recording.MaxRoiCoverage:F4} 区域={recording.LoopRegion} 非黑占比={recording.NonBlankPct:F3}% 循环={recording.LoopDetected} 空帧收尾={recording.EndedByEmptiness} 截断={recording.TruncatedByCap} 用时={recording.RecordMs}ms 上限={CurrentCapMs()}ms{((_pathCapSource.Length > 0) ? ("(" + _pathCapSource + ")") : "(默认)")} 寿命={recording.LifeMs}ms 加速={recording.SpeedUpFactor:F1}× ({path})");
                            bestCoverage = Math.Max(bestCoverage, recording.MaxCoverage);
                            bestRoiCoverage = Math.Max(bestRoiCoverage, recording.MaxRoiCoverage);
                            bestEnergy = Math.Max(bestEnergy, recording.MeanEnergy);
                            bestHadReference |= recording.HasReference;
                            if (recording.HasReference && !IsRecordingVisible(recording))
                            {
                                int num3 = ((_pathLifeMs > 0) ? _pathLifeMs : KnownLifeMsOf(path));
                                if (angleIndex != 0 || num3 <= 0 || actorDistanceVariants != null)
                                {
                                    if (recording.MaxCoverage > debugBestCoverage && recording.Frames.Count > 0)
                                    {
                                        debugBestCoverage = recording.MaxCoverage;
                                        debugBestFrame?.Dispose();
                                        debugBestFrame = CloneFrame(recording.Frames[PickDumpFrameIndex(recording)]);
                                        debugNote = $"角度={angleIndex} 帧数={recording.Frames.Count} 整帧覆盖率={recording.MaxCoverage:F5} 区域覆盖率={recording.MaxRoiCoverage:F4} 区域={recording.LoopRegion} 区域像素={recording.RoiAreaPx} 非黑占比={recording.NonBlankPct:F3}% 峰值偏差={recording.PeakDistance:F3} 取景={(fitted ? "成功" : "失败")} 对照组={(ReferenceIsBlank ? "纯黑" : "正常")} 判定阈值(整帧)={MinCoverage:F5} 判定阈值(区域)={MinRoiCoverage:F4} 判定阈值(存在)={MinPresencePct:F5}";
                                    }
                                    bestRecording = recording;
                                    foreach (Bitmap frame in recording.Frames)
                                    {
                                        frame.Dispose();
                                    }
                                    goto IL_475e;
                                }
                                Log($"[BrioVfx] 第一条角度就没有内容（寿命 {num3}ms）→ 不再试其它角度，直接走重新生成兜底 ({path})");
                                DisposeRecordingFrames(recording);
                            }
                            else
                            {
                                float contentShare = ContentShareOf(recording);
                                bool flag3 = contentShare > ContentTarget * CompositionReframeLargeFactor;
                                bool flag4 = contentShare > 0f && contentShare < ContentTarget * CompositionReframeSmallFactor;
                                if (actorCameraDistanceAndAngleOnly && (flag3 | flag4) && compositionReframes < MaxCompositionReframes)
                                {
                                    compositionReframes++;
                                    Log($"[BrioVfx] actor 相机策略: 已跳过 构图重缩放（内容占画面 {contentShare * 100f:F1}%、实体占画面 {recording.SolidShare * 100.0:F2}%，目标 {ContentTarget * 100f:F0}%）→ 保留当前取景 ({path})");
                                }
                                else if (!RecordEveryVariant && (flag3 | flag4) && compositionReframes < MaxCompositionReframes)
                                {
                                    compositionReframes++;
                                    Log($"[BrioVfx] 构图自检 角度{angleIndex}: 内容占画面 {contentShare * 100f:F1}%、实体占画面 {recording.SolidShare * 100.0:F2}%（目标内容占画面 {ContentTarget * 100f:F0}%）→ {(flag3 ? "在引擎里缩小特效" : "在引擎里放大特效")}后重录 ({path})");
                                    Recording? recording2 = await TryReframeCompositionAsync(_liveVfx ?? spawned, useActor, contentShare, token);
                                    if (recording2 != null)
                                    {
                                        float num4 = ContentShareOf(recording2);
                                        bool flag5 = MathF.Abs(num4 - FillRatio) < MathF.Abs(contentShare - FillRatio);
                                        Log($"[BrioVfx] 构图自检 重录结果: 内容占画面 {num4 * 100f:F1}%（原 {contentShare * 100f:F1}%）→ {(flag5 ? "采用重录" : "保留原录")} ({path})");
                                        if (flag5)
                                        {
                                            foreach (Bitmap frame2 in recording.Frames)
                                            {
                                                frame2.Dispose();
                                            }
                                            recording = recording2;
                                        }
                                        else
                                        {
                                            foreach (Bitmap frame3 in recording2.Frames)
                                            {
                                                frame3.Dispose();
                                            }
                                        }
                                    }
                                }
                                float num5 = CompositionScoreOf(recording);
                                score = FinalScoreOf(recording);
                                Log($"[BrioVfx] 变体评分 角度{angleIndex}: {score:F4}（实体占画面 {recording.SolidShare * 100.0:F2}% 集中度 {recording.SolidFillRatio * 100.0:F1}% 内容占画面 {ContentShareOf(recording) * 100f:F1}% 构图分 {num5:F2} 目标 {ContentTarget * 100f:F0}%） ({path})");
                                if (actorDistanceVariants != null)
                                {
                                    string value2 = ((bestCandidate == null || bestCandidateScore == float.MinValue) ? "无" : bestCandidateScore.ToString("F4", CultureInfo.InvariantCulture));
                                    Log($"[BrioVfx] actor 距离变体[{_actorVariantDistance.ToString("F2", CultureInfo.InvariantCulture)}]: 实体占画面={recording.SolidShare * 100.0:F2}% 内容占画面={ContentShareOf(recording) * 100f:F1}% 评分={score:F4}（当前最高 {value2}） path={path}");
                                }
                                if (StopWhenScoreGoodEnough && num5 >= CompositionGoodEnoughScore)
                                {
                                    Log($"[BrioVfx] 角度{angleIndex} 构图分 {num5:F2} 已达阈值 {CompositionGoodEnoughScore:F2}，且开启了提前结束 → 定稿输出 ({path})");
                                    Recording recording3 = (await FinalizeWinnerAtNormalSpeedAsync(spawned, reference, recording, token)) ?? recording;
                                    result = SaveAndDumpRecording(path, recording3, useActor, angleIndex, fitted, score);
                                    break;
                                }
                                float num6 = score;
                                if (actorDistanceVariants != null)
                                {
                                    float num7 = ContentShareOf(recording);
                                    num6 = (0f - MathF.Abs(num7 - ActorVfxTargetContentShare)) * 100f;
                                    Log($"[BrioVfx] actor 距离变体[{_actorVariantDistance.ToString("F2", CultureInfo.InvariantCulture)}] 选档依据: 内容占画面={num7 * 100f:F1}% 目标={ActorVfxTargetContentShare * 100f:F0}% 偏差={MathF.Abs(num7 - ActorVfxTargetContentShare) * 100f:F1}% 比较分={num6:F2}（当前最好 {((_actorBestCompareScore == float.MinValue) ? "无" : _actorBestCompareScore.ToString("F2", CultureInfo.InvariantCulture))}） path={path}");
                                }
                                if ((actorDistanceVariants != null) ? (num6 > _actorBestCompareScore) : (score > bestCandidateScore))
                                {
                                    string value3 = ((bestCandidate == null) ? "无" : bestCandidateScore.ToString("F2", CultureInfo.InvariantCulture));
                                    DisposeRecordingFrames(bestCandidate);
                                    bestCandidate = recording;
                                    bestCandidateAngle = angleIndex;
                                    bestCandidateScore = score;
                                    _actorBestCompareScore = num6;
                                    bestCandidateDistance = ((actorDistanceVariants != null) ? _actorVariantDistance : 0f);
                                    Log($"[BrioVfx] 构图候选: 角度{angleIndex} 评分 {score:F2} 取代旧候选（旧评分 {value3}） ({path})");
                                }
                                else
                                {
                                    Log($"[BrioVfx] 构图候选: 角度{angleIndex} 评分 {score:F2} 不如已有候选 {bestCandidateScore:F2}，丢弃这一段 ({path})");
                                    DisposeRecordingFrames(recording);
                                }
                                if (angleIndex + 1 < maxAngleAttempts && (RecordEveryVariant || compositionRetries < MaxCompositionRetryAngles || actorDistanceVariants != null))
                                {
                                    compositionRetries++;
                                    Log((actorDistanceVariants != null) ? $"[BrioVfx] actor 距离变体[{_actorVariantDistance.ToString("F2", CultureInfo.InvariantCulture)}] 评分 {score:F4}，继续录下一个距离档（第 {angleIndex + 2}/{maxAngleAttempts} 档） ({path})" : $"[BrioVfx] 角度{angleIndex} 评分 {score:F4}，继续录下一个角度（第 {angleIndex + 2}/{maxAngleAttempts} 个） ({path})");
                                    goto IL_475e;
                                }
                                if (bestCandidate != null)
                                {
                                    Recording recording4 = bestCandidate;
                                    if (recording4.NonBlankPct <= 0.0 || bestCandidateScore < 0f)
                                    {
                                        LogWarning("[BrioVfx] 所有角度/距离都没有内容（特效可能已经播完）→ 放弃候选，交给「重新生成特效再录」兜底 (" + path + ")");
                                        DisposeRecordingFrames(recording4);
                                        bestCandidate = null;
                                    }
                                    else
                                    {
                                        Log((actorDistanceVariants != null) ? $"[BrioVfx] actor 距离变体胜出: 距离={bestCandidateDistance.ToString("F2", CultureInfo.InvariantCulture)} 评分={bestCandidateScore:F4}（本轮遍历 {maxAngleAttempts} 档，最高分即此档；评分用现成的 FinalScoreOf）→ 进入定稿 ({path})" : $"[BrioVfx] 角度预算用完（已录 {compositionRetries + 1} 段），当前最高分 角度{bestCandidateAngle} {bestCandidateScore:F4} → 进入定稿 ({path})");
                                    }
                                }
                                else
                                {
                                    LogWarning("[BrioVfx] 构图候选为空（不应发生），跳过本角度 (" + path + ")");
                                }
                            }
                        }
                        if (actorCameraDistanceAndAngleOnly && bestCandidate != null && bestCandidateScore > 0f && (MaxScaleVariants > 0 || MaxPanVariants > 0))
                        {
                            Log($"[BrioVfx] actor 相机策略: 已跳过 变体搜索（缩放变体 {MaxScaleVariants} 个 / 相机位置变体 {MaxPanVariants} 个）→ 直接用当前取景 ({path})");
                        }
                        else if (RecordEveryVariant && !preRestartFailed && spawned != null && bestCandidate != null)
                        {
                            Recording current2 = bestCandidate;
                            if (bestCandidateScore > 0f && (MaxScaleVariants > 0 || MaxPanVariants > 0))
                            {
                                angleIndex = Math.Clamp(bestCandidateAngle, 0, angles.Count - 1);
                                System.Numerics.Vector2 winningAngle = angles[angleIndex];
                                Bitmap? reference2 = null;
                                if (PathReferenceAllowed && !_cameraPannedForPath && HasReferenceImages)
                                {
                                    int num8 = ((angleIndex < angleReferenceIndex.Count) ? angleReferenceIndex[angleIndex] : angleIndex);
                                    if (num8 >= 0 && num8 < _referenceImages.Count)
                                    {
                                        reference2 = _referenceImages[num8];
                                    }
                                }
                                Log($"[BrioVfx] 开始变体搜索：基线=角度{bestCandidateAngle} 评分 {bestCandidateScore:F4}，缩放变体 {MaxScaleVariants} 个、相机位置变体 {MaxPanVariants} 个 ({path})");
                                var tuple4 = await SearchVariantRecordingsAsync(_liveVfx ?? spawned, useActor, winningAngle, reference2, current2, bestCandidateScore, token);
                                if (tuple4.Item1 != null && tuple4.Item1 != bestCandidate)
                                {
                                    Log($"[BrioVfx] 变体搜索胜出：{bestCandidateScore:F4} → {tuple4.Item2:F4}（角度{bestCandidateAngle}） ({path})");
                                    DisposeRecordingFrames(bestCandidate);
                                    bestCandidate = tuple4.Item1;
                                    bestCandidateScore = tuple4.Item2;
                                    bestCandidateAngle = angleIndex;
                                }
                                else
                                {
                                    Log($"[BrioVfx] 变体搜索未超过角度阶段的最高分 {bestCandidateScore:F4} ({path})");
                                }
                            }
                        }
                        if (bestCandidate != null)
                        {
                            Recording recording = bestCandidate;
                            if (recording.NonBlankPct > 0.0 && bestCandidateScore >= 0f)
                            {
                                Log((actorDistanceVariants != null) ? $"[BrioVfx] actor 距离变体: 全部 {maxAngleAttempts} 档距离试完，采用分数最高的一档：距离={bestCandidateDistance.ToString("F2", CultureInfo.InvariantCulture)} 评分={bestCandidateScore:F4} ({path})" : $"[BrioVfx] 全部角度试完，采用分数最高的一版：角度{bestCandidateAngle} 评分 {bestCandidateScore:F4} ({path})");
                                if (actorDistanceVariants != null)
                                {
                                    float winningDistance = ((bestCandidateDistance > 0.0001f) ? bestCandidateDistance : actorDistanceVariants[0]);
                                    System.Numerics.Vector2 winningAngle2 = actorFixedAngle;
                                    await _framework.RunOnFrameworkThread(() =>
                                    {
                                        VirtualCamera? currentCamera = _cameraManager.CurrentCamera;
                                        if (currentCamera != null && currentCamera.IsActiveCamera && !currentCamera.IsFreeCamera)
                                        {
                                            currentCamera.Angle = winningAngle2;
                                            currentCamera.Zoom = winningDistance;
                                        }
                                    });
                                    _zoomChangedForPath = true;
                                    _actorVariantDistance = winningDistance;
                                    bool finalMatched = TryMatchReferenceBand(_refSet, winningDistance, out var finalRefIndex, out score, out var _);
                                    _pathReferenceIndex = finalRefIndex;
                                    _pathReferenceDistanceMatched = finalMatched;
                                    if (angleReferenceIndex.Count > 0)
                                    {
                                        angleReferenceIndex[0] = finalRefIndex;
                                    }
                                    angleIndex = 0;
                                    await WaitFrames(3, token);
                                    Log($"[BrioVfx] actor 距离变体胜出: 距离={winningDistance.ToString("F2", CultureInfo.InvariantCulture)} 评分={bestCandidateScore:F4}（定稿前已把相机摆回这一档；只写 Zoom、角度固定={DescribeCameraAngle(winningAngle2)}；参考帧档=#{finalRefIndex}({score.ToString("F2", CultureInfo.InvariantCulture)}) 距离吻合={(finalMatched ? "是" : "否")}） ({path})");
                                }
                                else
                                {
                                    angleIndex = Math.Clamp(bestCandidateAngle, 0, angles.Count - 1);
                                }
                                Recording recording5 = recording;
                                Bitmap? reference = null;
                                if (PathReferenceAllowed && !_cameraPannedForPath && HasReferenceImages)
                                {
                                    int num9 = ((angleIndex < angleReferenceIndex.Count) ? angleReferenceIndex[angleIndex] : angleIndex);
                                    if (num9 >= 0 && num9 < _referenceImages.Count)
                                    {
                                        reference = _referenceImages[num9];
                                    }
                                }
                                IWorldObject? liveForFinal = _liveVfx ?? spawned;
                                if (liveForFinal != null)
                                {
                                    await SetCameraAngleAsync(angles[angleIndex], token);
                                    Recording? recording6 = await FinalizeWinnerAtNormalSpeedAsync(liveForFinal, reference, recording, token);
                                    if (recording6 != null)
                                    {
                                        recording5 = recording6;
                                    }
                                }
                                result = SaveAndDumpRecording(path, recording5, useActor, angleIndex, fitted, bestCandidateScore);
                                break;
                            }
                        }
                        if (bestCoverage <= 0.0 && bestRoiCoverage <= 0.0 && (bestRecording?.NonBlankPct ?? 0.0) <= 0.0)
                        {
                            Log("[BrioVfx] 全角度都没拍到内容，重新生成特效后再录一次: " + path);
                            var tuple5 = (_liveVfx ?? spawned) is { } previous ? await TryRestartVfxAsync(previous, token) : (null, false);
                            _ = tuple5.Item2;
                            var (worldObject, _) = tuple5;
                            if (worldObject != null)
                            {
                                _liveVfx = worldObject;
                                TrackSpawnedForCapture(worldObject);
                                _vfxLifeWatch.Restart();
                                Bitmap? reference3 = PathPrimaryReference();
                                Recording? recording7 = await RecordSingleLoopAsync(worldObject, reference3, token);
                                if (recording7 != null && recording7.Frames.Count > 0)
                                {
                                    Log($"[BrioVfx] 重新生成后: 帧数={recording7.Frames.Count} 整帧覆盖率={recording7.MaxCoverage:F5} 区域覆盖率={recording7.MaxRoiCoverage:F4} 非黑占比={recording7.NonBlankPct:F3}% ({path})");
                                    bestCoverage = Math.Max(bestCoverage, recording7.MaxCoverage);
                                    bestRoiCoverage = Math.Max(bestRoiCoverage, recording7.MaxRoiCoverage);
                                    bestEnergy = Math.Max(bestEnergy, recording7.MeanEnergy);
                                    bestHadReference |= recording7.HasReference;
                                    bestRecording = recording7;
                                    Math.Max(debugBestCoverage, recording7.MaxCoverage);
                                    debugBestFrame?.Dispose();
                                    debugBestFrame = CloneFrame(recording7.Frames[PickDumpFrameIndex(recording7)]);
                                    debugNote = $"重新生成后 角度=0 帧数={recording7.Frames.Count} 整帧覆盖率={recording7.MaxCoverage:F5} 区域覆盖率={recording7.MaxRoiCoverage:F4} 非黑占比={recording7.NonBlankPct:F3}%";
                                    if ((!recording7.HasReference || IsRecordingVisible(recording7)) && SaveRecording(path, recording7, useActor, 0))
                                    {
                                        Log("[BrioVfx] 重新生成后拍摄成功: " + path);
                                        result = true;
                                        break;
                                    }
                                    foreach (Bitmap frame4 in recording7.Frames)
                                    {
                                        frame4.Dispose();
                                    }
                                }
                            }
                        }
                        if (bestCoverage > 0.0 || !bestHadReference)
                        {
                            AddMetricRow(string.Join(',', new string[25]
                            {
                                path,
                                useActor ? "actor" : "static",
                                "0",
                                bestHadReference ? bestCoverage.ToString("F5", CultureInfo.InvariantCulture) : "-1",
                                bestHadReference ? bestEnergy.ToString("F2", CultureInfo.InvariantCulture) : "-1",
                                "0",
                                bestHadReference ? "1" : "0",
                                (bestRecording?.LoopDetected ?? false) ? "1" : "0",
                                (bestRecording?.EndedByEmptiness ?? false) ? "1" : "0",
                                (bestRecording?.TruncatedByCap ?? false) ? "1" : "0",
                                bestRecording?.Frames.Count.ToString(CultureInfo.InvariantCulture) ?? "0",
                                bestRecording?.LoopDurationMs.ToString(CultureInfo.InvariantCulture) ?? "0",
                                bestRecording?.SlowMotionFactor.ToString(CultureInfo.InvariantCulture) ?? "1",
                                bestRecording?.LoopRegion ?? "frame",
                                bestRecording?.PeakDistance.ToString("F3", CultureInfo.InvariantCulture) ?? "0",
                                bestHadReference ? bestRoiCoverage.ToString("F4", CultureInfo.InvariantCulture) : "-1",
                                bestRecording?.RoiAreaPx.ToString(CultureInfo.InvariantCulture) ?? "0",
                                bestRecording?.NonBlankPct.ToString("F3", CultureInfo.InvariantCulture) ?? "0",
                                ReferenceIsBlank ? "1" : "0",
                                bestRecording?.RecordMs.ToString(CultureInfo.InvariantCulture) ?? "0",
                                "0",
                                bestRecording?.LifeMs.ToString(CultureInfo.InvariantCulture) ?? "0",
                                CurrentCapMs().ToString(CultureInfo.InvariantCulture),
                                bestRecording?.SpeedUpFactor.ToString("F2", CultureInfo.InvariantCulture) ?? "1.00",
                                "-"
                            }));
                        }
                        DumpDebugFrame(path, debugBestFrame, debugNote, success: false);
                        if ((bestRecording?.NonBlankPct ?? 0.0) <= 0.0 && !_rendersNothingPaths.Contains(path))
                        {
                            _rendersNothingPaths.Add(path);
                        }
                        LogWarning($"[BrioVfx] 未能拍到: {path} (模式={(useActor ? kindName : "static")}, 最佳整帧覆盖率={bestCoverage:F5}, 区域覆盖率={bestRoiCoverage:F4}, 非黑占比={bestRecording?.NonBlankPct.ToString("F3", CultureInfo.InvariantCulture) ?? "0"}%, 对照组={((!bestHadReference) ? "无" : (ReferenceIsBlank ? "纯黑" : "正常"))}, 取景={(fitted ? "成功" : "失败")}, 已导出最佳帧到 vfx_debug/)");
                        result = false;
                        break;
                        IL_475e:
                        angleIndex++;
                    }
                }
            }
        }
        finally
        {
            try
            {
                debugBestFrame?.Dispose();
            }
            catch (Exception ex)
            {
                Brio.Log.Error(ex, "路径结束清理: 释放调试帧失败 " + path);
                LogWarning($"[BrioVfx] 路径结束清理: 释放调试帧抛出异常（已忽略，继续清理）path={path} 异常={ex.GetType().Name}: {ex.Message}");
            }
            try
            {
                DestroyLiveVfx("路径结束 " + path);
            }
            catch (Exception ex2)
            {
                Brio.Log.Error(ex2, "路径结束清理: 删除 VFX 对象失败 " + path);
                LogWarning($"[BrioVfx] 路径结束清理: 删除 VFX 对象抛出异常（已忽略，继续清理）path={path} 异常={ex2.GetType().Name}: {ex2.Message}");
            }
            try
            {
                await RestoreCameraBaselineAsync("路径结束 " + path);
            }
            catch (Exception ex3)
            {
                Brio.Log.Error(ex3, "路径结束清理: 还原相机基准失败 " + path);
                LogWarning($"[BrioVfx] 路径结束清理: 还原相机基准抛出异常（已忽略，继续清理）path={path} 异常={ex3.GetType().Name}: {ex3.Message}");
            }
            try
            {
                if (_appearanceShownByUs != null)
                {
                    try
                    {
                        ActorAppearanceCapability appearanceToRestore = _appearanceShownByUs;
                        _appearanceShownByUs = null;
                        await appearanceToRestore.Hide();
                        await WaitFrames(2, token);
                        Log($"[BrioVfx] 目标角色显示已恢复(透明度法): 已 Hide() → IsHidden={appearanceToRestore.IsHidden} path={path}");
                    }
                    catch (Exception ex4)
                    {
                        LogWarning($"[BrioVfx] 目标角色显示恢复(透明度法) 异常（已忽略）: {ex4.GetType().Name}: {ex4.Message} path={path}");
                    }
                }
                if (actorTargetVisibilityLease.AnythingChanged)
                {
                    List<(string Text, bool Warning)> restoreLogs = new List<(string, bool)>();
                    await _framework.RunOnFrameworkThread(() =>
                    {
                        ActorVfxTargetGuard.RestoreTargetVisibility(in actorTargetVisibilityLease, _actorRedrawService, path, (string message, bool warning) =>
                        {
                            restoreLogs.Add((message, warning));
                        });
                    });
                    foreach (var item8 in restoreLogs)
                    {
                        if (item8.Warning)
                        {
                            LogWarning(item8.Text);
                        }
                        else
                        {
                            Log(item8.Text);
                        }
                    }
                }
            }
            catch (Exception ex5)
            {
                Brio.Log.Error(ex5, "路径结束清理: 恢复目标角色显示状态失败 " + path);
                LogWarning($"[BrioVfx] 路径结束清理: 恢复目标角色显示状态抛出异常（已忽略，继续清理）path={path} 异常={ex5.GetType().Name}: {ex5.Message}");
            }
            _refSet = _refNoChar;
        }
        return result;
    }

    private unsafe static bool IsVfxFullyLoaded(StaticVfxObject staticVfx)
    {
        global::Brio.Game.VFX.Intertop.VfxResourceInstance* vfxResource = staticVfx.VfxResource;
        if (vfxResource == null)
        {
            return false;
        }
        global::Brio.Game.VFX.Intertop.VfxResourceObject* vfxResourceHandle = vfxResource->VfxResourceHandle;
        if (vfxResourceHandle == null)
        {
            return false;
        }
        ApricotResourceHandle* apricotResourceHandle = vfxResourceHandle->ApricotResourceHandle;
        if (apricotResourceHandle != null)
        {
            return apricotResourceHandle->LoadState >= 7;
        }
        return false;
    }

    private async Task<bool> WaitForVfxReadyAsync(IWorldObject obj, CancellationToken token)
    {
        bool reloaded = false;
        int i;
        for (i = 0; i < 240; i++)
        {
            token.ThrowIfCancellationRequested();
            switch (await _framework.RunOnFrameworkThread(() =>
            {
                if (obj is StaticVfxObject staticVfxObject)
                {
                    if (IsVfxFullyLoaded(staticVfxObject))
                    {
                        return VfxReadyState.Ready;
                    }
                    unsafe
                    {
                        var resource = staticVfxObject.VfxResource;
                        if (resource != null && resource->ActiveFlag >= 2 && i > 60)
                            return VfxReadyState.Ready;
                    }
                    if (!staticVfxObject.IsValid)
                    {
                        return VfxReadyState.Ended;
                    }
                    return VfxReadyState.NotReady;
                }
                if (obj is ActorVfxObject actorVfxObject)
                {
                    if (actorVfxObject.HasEnded)
                    {
                        return VfxReadyState.Ended;
                    }
                    if (!actorVfxObject.IsValid)
                    {
                        return VfxReadyState.NotReady;
                    }
                    return VfxReadyState.Ready;
                }
                return obj.IsValid ? VfxReadyState.Ready : VfxReadyState.Ended;
            }))
            {
            case VfxReadyState.Ready:
                await WaitFrames(6, token);
                return true;
            case VfxReadyState.Ended:
            {
                ActorVfxObject? actor = obj as ActorVfxObject;
                if (actor != null && !reloaded)
                {
                    reloaded = true;
                    await _framework.RunOnFrameworkThread(() =>
                    {
                        actor.Reload();
                    });
                    await WaitFrames(3, token);
                    break;
                }
                return false;
            }
            default:
                await WaitFrames(1, token);
                break;
            }
        }
        return false;
    }

    private async Task<bool> WaitForActorVfxAppearAsync(IWorldObject obj, CancellationToken token)
    {
        ActorVfxObject? actorVfx = obj as ActorVfxObject;
        if (actorVfx == null)
        {
            return true;
        }
        int timeoutMs = Math.Max(0, ActorVfxAppearTimeoutMs);
        if (timeoutMs <= 0)
        {
            return true;
        }
        int sampleFrames = Math.Max(1, ActorVfxAppearSampleFrames);
        Bitmap? reference = PathPrimaryReference();
        if (reference != null)
        {
            Log($"[BrioVfx] actor 等待出现: 参考帧={_pathReferenceName} 档位=#{_pathReferenceIndex} 距离吻合={(_pathReferenceDistanceMatched ? "是" : "否")} path={actorVfx.Path}");
        }
        else if (!_actorMissingBandReferenceWarned)
        {
            _actorMissingBandReferenceWarned = true;
            LogWarning("[BrioVfx] actor 等待出现: 没有该档可用的参考帧（有人物那套未采集 / 本路径距离档不吻合）→ 退化为「抓帧非全黑」弱判据（**不再**退回包围盒判定）path=" + actorVfx.Path);
        }
        Stopwatch appearWatch = Stopwatch.StartNew();
        int sample = 0;
        while (appearWatch.ElapsedMilliseconds < timeoutMs)
        {
            token.ThrowIfCancellationRequested();
            sample++;
            bool flag = false;
            if (ActorEngineBoundsProbeEnabled)
            {
                try
                {
                    flag = (await _framework.RunOnFrameworkThread(() => TryGetActorEngineBounds(actorVfx)?.Bounds)).HasValue;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex2)
                {
                    Brio.Log.Error(ex2, "actor 等待出现: 读取引擎包围盒抛出异常 path=" + actorVfx.Path);
                    LogDebugLine($"[BrioVfx] actor 等待出现: 第{sample}次采样读取包围盒抛出异常 → 停止等待（该条继续，不失败）path={actorVfx.Path} 异常={ex2.GetType().Name}: {ex2.Message}");
                    return false;
                }
            }
            bool flag2 = false;
            string text = "(未采样)";
            if (reference != null)
            {
                Bitmap? bitmap = CaptureToMemory();
                if (bitmap == null)
                {
                    text = "截图失败";
                }
                else
                {
                    try
                    {
                        System.Drawing.Rectangle? rectangle = VfxFrameAnalysis.DiffBounds(bitmap, reference, ActiveTolerance, PresenceTolerance);
                        double num = 0.0;
                        if (rectangle.HasValue)
                        {
                            long num2 = (long)rectangle.Value.Width * (long)rectangle.Value.Height;
                            num = (double)num2 / (double)Math.Max(1, bitmap.Width * bitmap.Height);
                            flag2 = num2 >= MinRoiAreaPx || num >= (double)MinCoverage;
                        }
                        text = "对照组差值=" + (rectangle.HasValue ? $"{rectangle.Value.Width}x{rectangle.Value.Height}(占画面 {num * 100.0:F3}%)" : "无");
                    }
                    finally
                    {
                        bitmap.Dispose();
                    }
                }
            }
            else
            {
                flag2 = flag;
                if (ActorEngineBoundsProbeEnabled)
                {
                    text = (flag ? "无对照组→包围盒有效" : "无对照组→包围盒仍读不到");
                }
                else
                {
                    text = "无对照组→靠「抓帧非全黑」弱判据（包围盒探针已关闭）";
                }
            }
            if (!flag2 && !flag && appearWatch.ElapsedMilliseconds >= timeoutMs / 2)
            {
                Bitmap? bitmap2 = CaptureToMemory();
                if (bitmap2 == null)
                {
                    text += " | 非全黑判据=截图失败";
                }
                else
                {
                    try
                    {
                        (double Fraction, System.Drawing.Rectangle Bounds, bool HasContent) tuple = VfxFrameAnalysis.NonBlankStats(bitmap2, 8, 2);
                        double item = tuple.Fraction;
                        bool item2 = tuple.HasContent;
                        double num3 = item * 100.0;
                        bool flag3 = item2 && num3 >= ActorReferenceMinNonBlankPct;
                        if (flag3)
                        {
                            flag2 = true;
                        }
                        text += $" | 非全黑判据=占比 {num3:F2}%(门槛 {ActorReferenceMinNonBlankPct:F1}%) 有内容={(item2 ? "是" : "否")} 弱判据启用={(flag3 ? "已判已出现" : "仍不足")}（无对照组 → 退化弱判据）";
                    }
                    finally
                    {
                        bitmap2.Dispose();
                    }
                }
            }
            LogDebugLine($"[BrioVfx] actor 等待出现: 第{sample}次采样 结果={(flag2 ? "已出现" : "仍无内容")} 耗时={appearWatch.ElapsedMilliseconds}ms 依据={text} 包围盒={((!ActorEngineBoundsProbeEnabled) ? "未读(探针关闭)" : (flag ? "有效" : "无"))} path={actorVfx.Path}");
            if (flag2)
            {
                return true;
            }
            if (await _framework.RunOnFrameworkThread(() => actorVfx.HasEnded || !actorVfx.IsValid))
            {
                Log("[BrioVfx] actor 等待出现: 特效在等待期间已结束/失效 → 停止等待（交回原流程）path=" + actorVfx.Path);
                return false;
            }
            await WaitFrames(sampleFrames, token);
        }
        LogWarning($"[BrioVfx] actor 等待出现超时（{timeoutMs}ms，已采样 {sample} 次）→ 继续原流程 path={actorVfx.Path}");
        return false;
    }

    private async Task ApplyActorFixedCameraAngleAsync(string reason, CancellationToken token)
    {
        System.Numerics.Vector2 fixedAngle = ResolveActorCameraAngle(out string angleSource);
        System.Numerics.Vector2? vector = await _framework.RunOnFrameworkThread(() =>
        {
            VirtualCamera? currentCamera = _cameraManager.CurrentCamera;
            if (currentCamera != null && currentCamera.IsActiveCamera && !currentCamera.IsFreeCamera)
            {
                currentCamera.Angle = fixedAngle;
                return currentCamera.Angle;
            }
            return (System.Numerics.Vector2?)null;
        });
        System.Numerics.Vector2? actorVfxCapturedAngle = ActorVfxCapturedAngle;
        string value;
        string value2;
        if (actorVfxCapturedAngle.HasValue)
        {
            System.Numerics.Vector2 valueOrDefault = actorVfxCapturedAngle.GetValueOrDefault();
            System.Numerics.Vector2 valueOrDefault2 = vector.GetValueOrDefault(fixedAngle);
            double val = (double)Math.Abs(valueOrDefault2.X - valueOrDefault.X) * (180.0 / Math.PI);
            double val2 = (double)Math.Abs(valueOrDefault2.Y - valueOrDefault.Y) * (180.0 / Math.PI);
            double num = Math.Max(val, val2);
            value = ((num <= 0.5) ? "是" : "否");
            value2 = num.ToString("F3", CultureInfo.InvariantCulture) + "°";
        }
        else
        {
            value = "否（没有采集时角度可对照 → 退回了属性角度）";
            value2 = "(无参考帧角度)";
        }
        Log($"[BrioVfx] actor 角度: 使用={((angleSource == "参考帧采集") ? "采集时角度" : "属性角度")}{DescribeCameraAngle(fixedAngle)} 来源={angleSource} 参考帧角度={(actorVfxCapturedAngle.HasValue ? DescribeCameraAngle(actorVfxCapturedAngle.Value) : "(无)")} 与参考帧一致={value} 与参考帧相差={value2} 请求弧度=({fixedAngle.X:F4}, {fixedAngle.Y:F4}) 实际相机={(vector.HasValue ? $"({vector.Value.X:F4}, {vector.Value.Y:F4})" : "(读不到相机/非游戏相机)")}（{reason}）path={CurrentPath}");
        await WaitFrames(3, token);
    }

    private async Task<bool> FitVfxAsync(IWorldObject obj, bool useActor, CancellationToken token)
    {
        float distance = await _framework.RunOnFrameworkThread(() => _cameraManager.CurrentCamera?.Zoom ?? 2.5f);
        if (!useActor && CameraAngles.Count > 0)
        {
            System.Numerics.Vector2 firstAngle = CameraAngles[0];
            await _framework.RunOnFrameworkThread(() =>
            {
                VirtualCamera? currentCamera = _cameraManager.CurrentCamera;
                if (currentCamera != null && currentCamera.IsActiveCamera && !currentCamera.IsFreeCamera)
                {
                    currentCamera.Angle = firstAngle;
                }
            });
            await WaitFrames(3, token);
        }
        StaticVfxObject? staticVfx = obj as StaticVfxObject;
        if (staticVfx != null)
        {
            VfxBounds? bounds = null;
            if (!_engineBoundsDisabledForStatic)
            {
                for (int attempt = 0; attempt < 30; attempt++)
                {
                    token.ThrowIfCancellationRequested();
                    bounds = await _framework.RunOnFrameworkThread(() => TryGetEngineBounds(staticVfx));
                    if (bounds.HasValue)
                    {
                        break;
                    }
                    await WaitFrames(1, token);
                }
                RegisterBoundsProbeResult(useActor: false, bounds.HasValue);
            }
            if (bounds.HasValue)
            {
                VfxBounds box = bounds.GetValueOrDefault();
                float diagonal = box.Diagonal;
                float staticDistance = ((StaticVfxCameraDistance > 0.01f) ? StaticVfxCameraDistance : distance);
                if (MathF.Abs(distance - staticDistance) > 0.01f)
                {
                    try
                    {
                        await _framework.RunOnFrameworkThread(() =>
                        {
                            if (_cameraManager.CurrentCamera != null)
                            {
                                _cameraManager.CurrentCamera.Zoom = staticDistance;
                            }
                        });
                        await WaitFrames(2, token);
                    }
                    catch (Exception ex)
                    {
                        LogWarning($"[BrioVfx] 静态默认距离 52.28 应用失败（改用当前距离 {distance:F2}）: {ex.GetType().Name} ({staticVfx.Path})");
                        staticDistance = distance;
                    }
                }
                float scaleFactor = ((diagonal > 0.0001f) ? (2f * FillRatio * staticDistance / diagonal) : 1f);
                System.Numerics.Vector3 vector = await _framework.RunOnFrameworkThread(() => staticVfx.GetTransform().Position);
                System.Numerics.Vector3 vector2 = box.Center - vector;
                bool flag = vector2.LengthSquared() < box.Center.LengthSquared();
                System.Numerics.Vector3 centerOffset = (flag ? vector2 : box.Center);
                LogBoundsProbe(staticVfx.Path, box, vector, flag);
                _lastFramingSummary = $"引擎包围盒={box.Size.X:F2}x{box.Size.Y:F2}x{box.Size.Z:F2} 对角={diagonal:F2} 相机距离={staticDistance:F2}(静态默认 {StaticVfxCameraDistance:F2}) 缩放={scaleFactor:F3}";
                await ApplyStaticFramingAsync(staticVfx, centerOffset, scaleFactor);
                await WaitFrames(3, token);
                await ConvergeStaticFramingAsync(staticVfx, centerOffset, scaleFactor, diagonal, MaxFramingCorrections, token);
                return true;
            }
            float num = await _framework.RunOnFrameworkThread(() =>
            {
                float num2 = staticVfx.GetTransform().Scale.Length();
                return (num2 > 0.0001f) ? (num2 / MathF.Sqrt(3f)) : 1f;
            });
            _lastFramingSummary = $"无引擎包围盒(画面差值取景) 相机距离={distance:F2} 起始缩放={num:F3}";
            if (!float.IsFinite(num) || num <= 0.0001f)
            {
                num = 1f;
            }
            return await ConvergeStaticFramingAsync(staticVfx, null, num, null, MaxFramingCorrections, token);
        }
        if (obj is ActorVfxObject actorVfx)
        {
            return await FitActorVfxAsync(actorVfx, distance, token);
        }
        return await FitByScreenDiffAsync(null, distance, useCameraDistance: true, token);
    }

    private async Task<bool> FitActorVfxAsync(ActorVfxObject actorVfx, float distance, CancellationToken token)
    {
        try
        {
            return await FitActorVfxCoreAsync(actorVfx, distance, token);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex2)
        {
            Brio.Log.Error(ex2, "actor 取景失败（异常，路径 " + ((actorVfx != null) ? actorVfx.Path : "(对象为空)") + "）");
            _lastFramingSummary = "角色特效取景异常 → 本次取景判为失败（该条继续，不中断整轮）";
            LogWarning($"[BrioVfx] actor 取景: 抛出异常 → 本次取景判为失败并继续（不中断整轮）path={((actorVfx != null) ? actorVfx.Path : "(对象为空)")} 异常={ex2.GetType().Name}: {ex2.Message}{Environment.NewLine}{DescribeExceptionChain(ex2)}");
            return false;
        }
    }

    private async Task<bool> FitActorVfxCoreAsync(ActorVfxObject actorVfx, float distance, CancellationToken token)
    {
        await ApplyActorFixedCameraAngleAsync("取景前", token);
        List<float> framingBands = ResolveActorFramingDistances();
        float framingDistance = ((framingBands.Count > 0) ? framingBands[0] : ResolveActorMinCameraDistance());
        _lastFramingSummary = $"角色特效固定距离档=[{DescribeDistanceLadder(framingBands)}] 取景起始档={framingDistance.ToString("F2", CultureInfo.InvariantCulture)}（不读引擎包围盒）";
        Log($"[BrioVfx] actor 取景距离: 固定 {framingBands.Count} 档 [{DescribeDistanceLadder(framingBands)}] 取景起始档={framingDistance:F2} 依据=用户决定（6 档距离遍历取最高分；不读引擎包围盒/扫描表/距离表，也不再 clamp 2.5~30） 包围盒探针={(ActorEngineBoundsProbeEnabled ? "开(仅排查用，不作为取景依据)" : "关")} path={actorVfx.Path}");
        if (AllowCameraDistanceChange)
        {
            float targetFramingDistance = framingDistance;
            await _framework.RunOnFrameworkThread(() =>
            {
                VirtualCamera? currentCamera = _cameraManager.CurrentCamera;
                if (currentCamera != null && currentCamera.IsActiveCamera && !currentCamera.IsFreeCamera)
                {
                    currentCamera.Zoom = targetFramingDistance;
                }
            });
            _zoomChangedForPath = true;
            await WaitFrames(3, token);
        }
        Stopwatch appearBeforeBoundsWatch = Stopwatch.StartNew();
        await TryMarkActorReferenceDistanceMatchedAsync(actorVfx.Path);
        bool flag = await WaitForActorVfxAppearAsync(actorVfx, token);
        if (!ActorEngineBoundsProbeEnabled)
        {
            LogDebugLine($"[BrioVfx] actor 取景: 走固定 6 档距离（包围盒探针已关闭）→ 距离档=[{DescribeDistanceLadder(framingBands)}] 起始档={framingDistance:F2} 等待出现={(flag ? "已出现" : "超时/已结束")} path={actorVfx.Path}");
            return true;
        }
        Log($"[BrioVfx] actor 包围盒读取时机: 等待出现之后（耗时={appearBeforeBoundsWatch.ElapsedMilliseconds}ms）→ 开始读取 等待结果={(flag ? "已出现" : "超时/已结束（仍会尝试读取）")}（注意：包围盒探针已开启，但它**不作为取景依据**）path={actorVfx.Path}");
        ActorEngineBoundsResult? foundBounds = null;
        int attemptsMade = 0;
        if (_actorBoundsGaveUpThisPath)
        {
            LogDebugLine($"[BrioVfx] actor 包围盒: 本条路径此前已用尽 {_actorBoundsPathAttempts} 次尝试预算 → 本次不再重试，直接画面差值取景（下一条路径会重新尝试）path={actorVfx.Path}");
        }
        else
        {
            for (int attempt = 0; attempt < 30; attempt++)
            {
                token.ThrowIfCancellationRequested();
                _actorBoundsPathAttempts++;
                attemptsMade++;
                foundBounds = await _framework.RunOnFrameworkThread(() => TryGetActorEngineBounds(actorVfx));
                if (foundBounds.HasValue)
                {
                    break;
                }
                await WaitFrames(1, token);
            }
            RegisterBoundsProbeResult(useActor: true, foundBounds.HasValue);
            if (foundBounds.HasValue)
            {
                _actorBoundsGaveUpThisPath = false;
            }
            else
            {
                _actorBoundsGaveUpThisPath = true;
                LogDebugLine($"[BrioVfx] actor 包围盒: 本条路径 {attemptsMade} 次尝试均失败 → 本条退化为画面差值取景（下一条路径会重新尝试）本轮累计未命中={_actorBoundsMissStreak} 条 path={actorVfx.Path}");
            }
        }
        VfxBounds? vfxBounds = foundBounds?.Bounds;
        if (!vfxBounds.HasValue)
        {
            float actorMin = ResolveActorMinCameraDistance();
            float actorMax = ResolveActorMaxCameraDistance();
            float? num = TryGetKnownActorDistance(actorVfx.Path);
            float fallbackDistance = distance;
            if (num.HasValue)
            {
                float valueOrDefault = num.GetValueOrDefault();
                fallbackDistance = Math.Clamp(valueOrDefault, actorMin, actorMax);
                LogDebugLine($"[BrioVfx] actor 取景: 读不到引擎包围盒 → 用距离表(actor_distances.txt)里的已知距离 {valueOrDefault:F2}（clamp 下限 {actorMin:F2}/上限 {actorMax:F2} → {fallbackDistance:F2}）当相机距离，再走画面差值取景（不失败，该条继续）path={actorVfx.Path}");
                LogActorDistanceLine("(本次没有包围盒)", 0f, MathF.Max(0.05f, FillRatio), fallbackDistance, valueOrDefault, actorVfx.Path, MathF.Abs(fallbackDistance - valueOrDefault) > 0.0001f);
                if (AllowCameraDistanceChange)
                {
                    float targetZoom = fallbackDistance;
                    await _framework.RunOnFrameworkThread(() =>
                    {
                        VirtualCamera? currentCamera = _cameraManager.CurrentCamera;
                        if (currentCamera != null && currentCamera.IsActiveCamera && !currentCamera.IsFreeCamera)
                        {
                            currentCamera.Zoom = targetZoom;
                        }
                    });
                    _zoomChangedForPath = true;
                    await WaitFrames(3, token);
                }
            }
            else
            {
                LogDebugLine("[BrioVfx] actor 取景: 读不到引擎包围盒、距离表里也没有这条路径 → 退化为画面差值取景（只改距离，不位移；不失败，该条继续）path=" + actorVfx.Path);
            }
            _lastFramingSummary = $"角色特效无引擎包围盒(画面差值取景，只改距离) 相机距离={fallbackDistance:F2}";
            return await FitByScreenDiffAsync(null, fallbackDistance, useCameraDistance: true, token, actorMin, actorMax);
        }
        VfxBounds box = vfxBounds.GetValueOrDefault();
        float diagonal = box.Diagonal;
        float min = ResolveActorMinCameraDistance();
        float max = ResolveActorMaxCameraDistance();
        float fillRatio = MathF.Max(0.05f, FillRatio);
        float computedDistance = diagonal / (2f * fillRatio);
        float requiredDistance = Math.Clamp(computedDistance, min, max);
        bool clamped = MathF.Abs(requiredDistance - computedDistance) > 0.0001f;
        RecordActorVfxDistance(actorVfx.Path, diagonal, requiredDistance, "拍摄");
        System.Numerics.Vector2 angle = ResolveActorCameraAngle(out string angleSource);
        System.Numerics.Vector3? vector = await _framework.RunOnFrameworkThread(() => GetCameraPivotWorldPosition());
        string text = (vector.HasValue ? FormatVector(vector.GetValueOrDefault()) : "(读不到角色位置)");
        string value = FormatVector(box.Center);
        string value2 = (vector.HasValue ? FormatVector(box.Center - vector.GetValueOrDefault()) : "(未知)");
        string value3 = DescribeCameraAngle(angle) + "(" + angleSource + ")";
        LogActorDistanceLine(text, diagonal, fillRatio, AllowCameraDistanceChange ? requiredDistance : distance, computedDistance, actorVfx.Path, clamped);
        ActorEngineBoundsResult valueOrDefault2 = foundBounds.GetValueOrDefault();
        float value4 = ((valueOrDefault2.MaxSingleDiagonal > 0.0001f) ? (diagonal / valueOrDefault2.MaxSingleDiagonal) : 1f);
        string value5 = valueOrDefault2.InstanceDiagonals ?? "(无)";
        LogDebugLine($"[BrioVfx] actor 距离来源: 包围盒读法=特效自身 DrawObject.ComputeOrientedBounds（世界单位=米，非角色包围盒）尺寸={box.Size.X:F4}x{box.Size.Y:F4}x{box.Size.Z:F4} 中心={value} 中心-角色={value2} 命中实例数={valueOrDefault2.HitInstanceCount} 各实例对角=({value5}) 并集对角={diagonal:F4} 单个最大对角={valueOrDefault2.MaxSingleDiagonal:F4} 并集/单个最大={value4:F3} 含兄弟实例={(valueOrDefault2.HasSiblingInstance ? "是" : "否")} 读取时机=等待出现之后 path={actorVfx.Path}");
        if (!AllowCameraDistanceChange)
        {
            _lastFramingSummary = $"角色特效引擎包围盒={box.Size.X:F2}x{box.Size.Y:F2}x{box.Size.Z:F2} 对角={diagonal:F2} 相机距离保持={distance:F2}（未允许改距离）";
            LogDebugLine($"[BrioVfx] actor 取景: 包围盒对角={diagonal:F2} 距离={distance:F2}(保持，未允许改距离) 角度={value3} 需求距离={requiredDistance:F2} pivot={text} 包围盒中心={value} 中心-角色={value2} 尺寸={box.Size.X:F2}x{box.Size.Y:F2}x{box.Size.Z:F2} path={actorVfx.Path}");
            LogDebugLine($"[BrioVfx] 角色特效：按设定不修改相机距离（保持 {distance:F2}），也不再改用平移取景（actor 相机策略只允许「改距离 + 固定角度」） ({actorVfx.Path})");
            return true;
        }
        _lastFramingSummary = $"角色特效引擎包围盒={box.Size.X:F2}x{box.Size.Y:F2}x{box.Size.Z:F2} 对角={diagonal:F2} 相机距离 {distance:F2}→{requiredDistance:F2}";
        LogDebugLine($"[BrioVfx] actor 取景: 包围盒对角={diagonal:F2} 距离={requiredDistance:F2}(原 {distance:F2}) 角度={value3} pivot={text} 包围盒中心={value} 中心-角色={value2} 尺寸={box.Size.X:F2}x{box.Size.Y:F2}x{box.Size.Z:F2} FillRatio={FillRatio:F2} path={actorVfx.Path}");
        await _framework.RunOnFrameworkThread(() =>
        {
            VirtualCamera? currentCamera = _cameraManager.CurrentCamera;
            if (currentCamera != null && currentCamera.IsActiveCamera && !currentCamera.IsFreeCamera)
            {
                currentCamera.Zoom = requiredDistance;
            }
        });
        _zoomChangedForPath = true;
        await WaitFrames(3, token);
        return true;
    }

    private float ResolveActorMinCameraDistance()
    {
        float num = ActorMinCameraDistance;
        if (!float.IsFinite(num) || num <= 0.0001f)
        {
            num = 2.5f;
        }
        return num;
    }

    private float ResolveActorMaxCameraDistance()
    {
        float num = ActorMaxCameraDistance;
        if (!float.IsFinite(num) || num <= 0.0001f)
        {
            num = 30f;
        }
        return MathF.Max(num, ResolveActorMinCameraDistance());
    }

    private void LogActorDistanceLine(string pivotText, float diagonal, float fillRatio, float finalDistance, float computedDistance, string path, bool? clamped = null)
    {
        float num = ResolveActorMinCameraDistance();
        float num2 = ResolveActorMaxCameraDistance();
        bool flag = clamped ?? (MathF.Abs(finalDistance - computedDistance) > 0.0001f);
        string value;
        if (diagonal <= 0.0001f)
        {
            value = "本次没有引擎包围盒（走距离表 / 画面差值兜底），最终距离按上下限 clamp";
        }
        else if (!flag)
        {
            value = "按公式取用";
        }
        else if (computedDistance < num)
        {
            float num3 = 2f * num * MathF.Max(0.05f, fillRatio);
            value = $"计算值 {computedDistance.ToString("F4", CultureInfo.InvariantCulture)} < 下限 {num.ToString("F2", CultureInfo.InvariantCulture)}（对角只有 {diagonal.ToString("F4", CultureInfo.InvariantCulture)}m，要到下限需要对角 ≥ {num3.ToString("F4", CultureInfo.InvariantCulture)}m → 包围盒偏小：只覆盖当前帧已生成的那部分粒子 / 读取时机偏早）";
        }
        else
        {
            value = "计算值 " + computedDistance.ToString("F4", CultureInfo.InvariantCulture) + " > 上限 " + num2.ToString("F2", CultureInfo.InvariantCulture);
        }
        LogDebugLine($"[BrioVfx] actor 距离: 对角={diagonal.ToString("F4", CultureInfo.InvariantCulture)} FillRatio={fillRatio.ToString("F2", CultureInfo.InvariantCulture)} 计算距离={computedDistance.ToString("F4", CultureInfo.InvariantCulture)} 最终距离={finalDistance.ToString("F4", CultureInfo.InvariantCulture)}（clamp 下限 {num.ToString("F2", CultureInfo.InvariantCulture)}/上限 {num2.ToString("F2", CultureInfo.InvariantCulture)}）截断={(flag ? "是" : "否")} 依据={value} pivot={pivotText} path={path}");
    }

    private void LogActorCameraPolicyOnce(string path)
    {
        if (!_actorCameraPolicyLogged)
        {
            _actorCameraPolicyLogged = true;
            if (!ActorCameraDistanceAndAngleOnly)
            {
                Log("[BrioVfx] actor 相机策略: 开关已关闭（ActorCameraDistanceAndAngleOnly=false）→ 退回改动前行为（平移/重缩放/变体都可能发生）path=" + path);
                return;
            }
            Log($"[BrioVfx] actor 相机策略: 只改距离+固定角度 → 已跳过 [平移/构图重缩放/角度变体/缩放变体/相机位置变体]（允许的相机操作只有 Zoom=距离、Angle=参考帧角度；距离下限 {ResolveActorMinCameraDistance():F2}/上限 {ResolveActorMaxCameraDistance():F2}）path={path}");
        }
    }

    private unsafe System.Numerics.Vector3? GetCameraPivotWorldPosition()
    {
        try
        {
            IPlayerCharacter? localPlayer = _objectTable.LocalPlayer;
            if (localPlayer == null)
            {
                return null;
            }
            IGameObject gameObject = localPlayer;
            DrawObject* drawObject = gameObject.GetDrawObject<DrawObject>();
            System.Numerics.Vector3 position = gameObject.Position;
            if (drawObject != null)
            {
                return new System.Numerics.Vector3(position.X, drawObject->Object.Position.Y, position.Z);
            }
            return position;
        }
        catch
        {
            return null;
        }
    }

    private static string FormatVector(System.Numerics.Vector3 value)
    {
        return $"({value.X:F2},{value.Y:F2},{value.Z:F2})";
    }

    private unsafe Task ApplyStaticFramingAsync(StaticVfxObject staticVfx, System.Numerics.Vector3? centerOffset, float scaleFactor, float verticalOffset = 0f)
    {
        return _framework.RunOnFrameworkThread(() =>
        {
            Transform transform = staticVfx.GetTransform();
            if (centerOffset.HasValue)
            {
                System.Numerics.Vector3 valueOrDefault = centerOffset.GetValueOrDefault();
                IPlayerCharacter? localPlayer = _objectTable.LocalPlayer;
                if (localPlayer != null)
                {
                    DrawObject* drawObject = localPlayer.GetDrawObject<DrawObject>();
                    System.Numerics.Vector3 vector = ((drawObject != null) ? new System.Numerics.Vector3(localPlayer.Position.X, drawObject->Object.Position.Y, localPlayer.Position.Z) : localPlayer.Position);
                    transform.Position = vector - valueOrDefault * scaleFactor + CenterOffset + new System.Numerics.Vector3(0f, verticalOffset, 0f);
                }
                else
                {
                    transform.Position = transform.Position - valueOrDefault * scaleFactor + CenterOffset + new System.Numerics.Vector3(0f, verticalOffset, 0f);
                }
            }
            else
            {
                transform.Position += new System.Numerics.Vector3(0f, verticalOffset, 0f);
            }
            transform.Scale = new System.Numerics.Vector3(scaleFactor, scaleFactor, scaleFactor);
            staticVfx.SetTransform(transform);
        });
    }

    private static bool TryScale(float scale, float factor, float max, out float next)
    {
        next = Math.Clamp(scale * factor, 0.01f, max);
        return MathF.Abs(next - scale) > scale * 0.01f;
    }

    private float? MeasureVisibleHeightRatio(Bitmap reference)
    {
        Bitmap? bitmap = CaptureToMemory();
        if (bitmap == null)
        {
            return null;
        }
        try
        {
            System.Drawing.Rectangle? rectangle = VfxFrameAnalysis.DiffBounds(bitmap, reference, ActiveTolerance, PresenceTolerance);
            if (!rectangle.HasValue || rectangle.Value.Width < 3 || rectangle.Value.Height < 3)
            {
                return null;
            }
            return (float)rectangle.Value.Height / (float)Math.Max(1, bitmap.Height);
        }
        finally
        {
            bitmap.Dispose();
        }
    }

    private ContentMeasurement MeasureContent(Bitmap reference)
    {
        Bitmap? bitmap = CaptureToMemory();
        if (bitmap == null)
        {
            return ContentMeasurement.None;
        }
        try
        {
            int activeTolerance = ActiveTolerance;
            System.Drawing.Rectangle? rectangle = VfxFrameAnalysis.DiffBounds(bitmap, reference, activeTolerance, PresenceTolerance);
            if (!rectangle.HasValue || rectangle.Value.Width < 2 || rectangle.Value.Height < 2)
            {
                return ContentMeasurement.None;
            }
            double item = VfxFrameAnalysis.DiffMetrics(bitmap, reference, null, activeTolerance, PresenceTolerance).Coverage;
            return new ContentMeasurement(Found: true, rectangle.Value, (float)rectangle.Value.Height / (float)Math.Max(1, bitmap.Height), item, bitmap.Width, bitmap.Height);
        }
        finally
        {
            bitmap.Dispose();
        }
    }

    private static float ScoreContent(ContentMeasurement m, bool densityMode, float targetHeightRatio, double targetCoverage)
    {
        if (!m.Found)
        {
            return -1f;
        }
        if (densityMode)
        {
            float num = (float)Math.Min(1.0, m.Coverage / Math.Max(1E-06, targetCoverage));
            if (!m.Clipped)
            {
                return num;
            }
            return num - 1f;
        }
        float num2 = 1f - MathF.Min(1f, MathF.Abs(m.HeightRatio - targetHeightRatio) / targetHeightRatio);
        if (!m.Clipped)
        {
            return num2;
        }
        return num2 - 1f;
    }

    private async Task<bool> ConvergeStaticFramingAsync(StaticVfxObject staticVfx, System.Numerics.Vector3? centerOffset, float startScale, float? naturalDiagonal, int maxCorrections, CancellationToken token)
    {
        if (!UseDiffBoundsFallback)
        {
            return false;
        }
        Bitmap? reference = ((HasReferenceImages && _referenceImages.Count > 0) ? _referenceImages[0] : null);
        if (reference == null)
        {
            LogWarning("[BrioVfx] 没有对照组，无法按可见内容取景: " + staticVfx.Path);
            return false;
        }
        float target = Math.Clamp(CompositionTargetShare, 0.05f, 1f);
        double targetCoverage = Math.Clamp(MinVisibleCoverage, 0.0005, 0.5);
        float scale = ((startScale > 0.0001f && float.IsFinite(startScale)) ? startScale : 1f);
        float vertical = 0f;
        float startScaleForCap = scale;
        ContentMeasurement m = MeasureContent(reference);
        if (!m.Found && NothingDetectedRetries > 0)
        {
            for (int retry = 0; retry < NothingDetectedRetries; retry++)
            {
                token.ThrowIfCancellationRequested();
                await WaitFrames(Math.Max(1, MeasureWaitFrames), token);
                m = MeasureContent(reference);
                if (m.Found || !TryScale(scale, 2f, 500f, out var next))
                {
                    break;
                }
                scale = next;
                await ApplyStaticFramingAsync(staticVfx, centerOffset, scale, vertical);
                await WaitFrames(3, token);
                m = MeasureContent(reference);
                if (m.Found)
                {
                    break;
                }
            }
            Log($"[BrioVfx] 可见内容取景: 等待重测后{(m.Found ? $"测到内容（占画面高 {m.HeightRatio * 100f:F1}%、内容占比 {m.Coverage * 100.0:F3}%）" : "仍测不到内容")}，缩放 {scale:F3} ({staticVfx.Path})");
        }
        if (!m.Found)
        {
            return false;
        }
        bool densityMode = m.HeightRatio >= 0.9f || m.Clipped;
        for (int retry = 0; retry < Math.Max(0, maxCorrections); retry++)
        {
            token.ThrowIfCancellationRequested();
            float score = ScoreContent(m, densityMode, target, targetCoverage);
            Log($"[BrioVfx] 可见内容取景 第{retry + 1}轮({(densityMode ? "密度模式" : "尺寸模式")}): 占画面高 {m.HeightRatio * 100f:F1}%（目标 {target * 100f:F1}%）、内容占比 {m.Coverage * 100.0:F3}%（目标 {targetCoverage * 100.0:F2}%）、包围盒 {m.Bbox.Width}x{m.Bbox.Height}@{m.Bbox.Left},{m.Bbox.Top}{(m.Clipped ? "、贴边(内容被裁)" : string.Empty)}，缩放 {scale:F3}，垂直偏移 {vertical:F2}，评分 {score:F2} ({staticVfx.Path})");
            if ((densityMode ? (m.Coverage >= targetCoverage) : (MathF.Abs(m.HeightRatio - target) / target <= 0.35f)) && !m.Clipped)
            {
                break;
            }
            float newVertical = vertical;
            float newScale = scale;
            if (!m.Clipped)
            {
                float num = Math.Clamp(densityMode ? MathF.Sqrt((float)Math.Max(1E-06, targetCoverage) / (float)Math.Max(1E-09, m.Coverage)) : (target / MathF.Max(0.002f, m.HeightRatio)), MathF.Min(1f, MaxScaleStepDown), MaxScaleStepUp);
                float value = MathF.Min(scale * num, MathF.Max(0.01f, startScaleForCap * MaxTotalScaleFactor));
                newScale = Math.Clamp(value, 0.01f, 500f);
            }
            if (MathF.Abs(newScale - scale) <= scale * 0.02f && MathF.Abs(newVertical - vertical) < 0.01f)
            {
                Log("[BrioVfx] 可见内容取景: 已无可执行的修正（贴边但无法居中/已到缩放上限），停止 (" + staticVfx.Path + ")");
                break;
            }
            Transform previous = await _framework.RunOnFrameworkThread(() => staticVfx.GetTransform());
            scale = newScale;
            vertical = newVertical;
            await ApplyStaticFramingAsync(staticVfx, centerOffset, scale, vertical);
            await WaitFrames(3, token);
            ContentMeasurement contentMeasurement = MeasureContent(reference);
            float afterScore = ScoreContent(contentMeasurement, densityMode, target, targetCoverage);
            if (afterScore < score)
            {
                await _framework.RunOnFrameworkThread(() =>
                {
                    staticVfx.SetTransform(previous);
                });
                await WaitFrames(2, token);
                Log($"[BrioVfx] 可见内容取景 第{retry + 1}轮: 修正后反而更差（评分 {afterScore:F2} < {score:F2}）→ 已回退 ({staticVfx.Path})");
                break;
            }
            m = contentMeasurement;
        }
        return true;
    }

    private async Task<bool> FitByScreenDiffAsync(StaticVfxObject? staticVfx, float distance, bool useCameraDistance, CancellationToken token, float minDistance = 0.5f, float maxDistance = 30f)
    {
        if (!UseDiffBoundsFallback)
        {
            return false;
        }
        float clampMin = ((float.IsFinite(minDistance) && minDistance > 0.0001f) ? minDistance : 0.5f);
        float clampMax = ((float.IsFinite(maxDistance) && maxDistance > clampMin) ? maxDistance : MathF.Max(30f, clampMin));
        Bitmap? reference = ((HasReferenceImages && _referenceImages.Count > 0) ? _referenceImages[0] : null);
        if (reference == null)
        {
            return false;
        }
        for (int attempt = 0; attempt < 3; attempt++)
        {
            token.ThrowIfCancellationRequested();
            Bitmap? bitmap = CaptureToMemory();
            if (bitmap == null)
            {
                return false;
            }
            int shotHeight = bitmap.Height;
            System.Drawing.Rectangle? diffBounds;
            try
            {
                diffBounds = VfxFrameAnalysis.DiffBounds(bitmap, reference, ActiveTolerance, PresenceTolerance);
            }
            finally
            {
                bitmap.Dispose();
            }
            if (!diffBounds.HasValue || diffBounds.Value.Width < 4 || diffBounds.Value.Height < 4)
            {
                if (!AllowCameraDistanceChange)
                {
                    Log("[BrioVfx] 兜底取景：按设定不修改相机距离，放弃本次取景尝试");
                    return false;
                }
                await _framework.RunOnFrameworkThread(() =>
                {
                    VirtualCamera? currentCamera = _cameraManager.CurrentCamera;
                    if (currentCamera != null && currentCamera.IsActiveCamera && !currentCamera.IsFreeCamera)
                    {
                        currentCamera.Zoom = Math.Clamp(currentCamera.Zoom * 0.5f, clampMin, clampMax);
                    }
                });
                _zoomChangedForPath = true;
                if (_autofitProbeLogged < 4)
                {
                    _autofitProbeLogged++;
                    Log($"[BrioVfx] 角色差值取景 第{attempt + 1}轮: 未测到特效 → 相机拉近一半再试");
                }
                await WaitFrames(3, token);
                continue;
            }
            float num = await _framework.RunOnFrameworkThread(() =>
            {
                float num5 = _cameraManager.CurrentCamera?.FoV ?? 0f;
                return (num5 > 0.01f) ? num5 : 0.7f;
            });
            float num2 = (float)diffBounds.Value.Height / (float)Math.Max(1, shotHeight);
            float num3 = 2f * distance * MathF.Tan(num / 2f) * num2;
            if (_autofitProbeLogged < 4)
            {
                _autofitProbeLogged++;
                Log($"[BrioVfx] 角色差值取景 第{attempt + 1}轮: 包围盒 {diffBounds.Value.Width}x{diffBounds.Value.Height}，占画面高 {num2 * 100f:F1}%（目标 {ContentTarget * 100f:F1}%）");
            }
            if (useCameraDistance)
            {
                if (!AllowCameraDistanceChange)
                {
                    Log("[BrioVfx] 差值取景：按设定不修改相机距离，跳过（只保留角度/平移取景）");
                    return false;
                }
                float num4 = num3 / (2f * MathF.Max(0.05f, FillRatio));
                float requiredDistance = Math.Clamp(num4, clampMin, clampMax);
                if (clampMin > 0.5001f)
                {
                    LogActorDistanceLine("(画面差值取景)", num3, MathF.Max(0.05f, FillRatio), requiredDistance, num4, CurrentPath, MathF.Abs(requiredDistance - num4) > 0.0001f);
                }
                await _framework.RunOnFrameworkThread(() =>
                {
                    VirtualCamera? currentCamera = _cameraManager.CurrentCamera;
                    if (currentCamera != null && currentCamera.IsActiveCamera && !currentCamera.IsFreeCamera)
                    {
                        currentCamera.Zoom = requiredDistance;
                    }
                });
                _zoomChangedForPath = true;
            }
            else if (staticVfx != null)
            {
                float scaleFactor = ((num3 > 0.0001f) ? (2f * FillRatio * distance / num3) : 1f);
                await _framework.RunOnFrameworkThread(() =>
                {
                    Transform transform = staticVfx.GetTransform();
                    transform.Scale = new System.Numerics.Vector3(scaleFactor, scaleFactor, scaleFactor);
                    staticVfx.SetTransform(transform);
                });
            }
            await WaitFrames(3, token);
            return true;
        }
        return false;
    }

    private unsafe VfxBounds? TryGetEngineBounds(StaticVfxObject staticVfx)
    {
        if (!IsVfxFullyLoaded(staticVfx))
        {
            return null;
        }
        VfxObject* vFX = staticVfx.VFX;
        if (vFX == null)
        {
            return null;
        }
        return ReadBoundsFromDrawObject((DrawObject*)vFX);
    }

    private ActorEngineBoundsResult? TryGetActorEngineBounds(ActorVfxObject actorVfx)
    {
        try
        {
            return TryGetActorEngineBoundsCore(actorVfx);
        }
        catch (Exception ex)
        {
            Brio.Log.Error(ex, "读取 actor 特效引擎包围盒失败（退化为 null / 画面差值取景）");
            if (_actorBoundsProbeErrors < 3)
            {
                _actorBoundsProbeErrors++;
                LogWarning($"[BrioVfx] actor 包围盒探针异常({_actorBoundsProbeErrors}/3): 读取引擎包围盒抛出异常 → 本次按「读不到」处理（返回 null，绝不中断路径）path={((actorVfx != null) ? actorVfx.Path : "(对象为空)")} 异常={ex.GetType().Name}: {ex.Message}{Environment.NewLine}{DescribeExceptionChain(ex)}");
            }
            return null;
        }
    }

    private unsafe static bool IsPlausibleVfxObjectPointer(nint candidate)
    {
        if (candidate == IntPtr.Zero || candidate < 65536)
        {
            return false;
        }
        if ((nuint)candidate > (nuint)((nint)UIntPtr.MaxValue - (nint)(672 + sizeof(void*))))
        {
            return false;
        }
        if ((candidate & 7) != 0)
        {
            return false;
        }
        if (!NativeMemoryGuard.IsSafeReadableRange(candidate, sizeof(VFXObject)))
        {
            return false;
        }
        return NativeMemoryGuard.IsSafeReadableRange(candidate + 672, sizeof(void*));
    }

    private unsafe static bool TryReadCandidatePointer(global::Brio.Game.VFX.Intertop.VfxData* vfxDataPointer, int offset, out nint candidate)
    {
        candidate = IntPtr.Zero;
        nint num = (nint)((byte*)vfxDataPointer + offset);
        if (!NativeMemoryGuard.IsSafeReadablePtr(num))
        {
            return false;
        }
        try
        {
            candidate = *(nint*)num;
            return true;
        }
        catch (Exception exception)
        {
            Brio.Log.Error(exception, "读取 actor 候选偏移上的指针失败（已跳过该偏移）");
            return false;
        }
    }

    private unsafe static bool TryReadVfxResourceInstance(nint candidate, out nint instancePointer)
    {
        instancePointer = IntPtr.Zero;
        if (!IsPlausibleVfxObjectPointer(candidate))
        {
            return false;
        }
        try
        {
            instancePointer = (nint)((VFXObject*)candidate)->VfxResourceInstance;
            return true;
        }
        catch (Exception exception)
        {
            Brio.Log.Error(exception, "读取 actor 候选对象的 VfxResourceInstance 字段失败（已跳过该候选）");
            return false;
        }
    }

    private void NoteRejectedCandidate(string path, int offset, nint candidate, string reason)
    {
        if (_actorBoundsCandidateRejects < 3)
        {
            _actorBoundsCandidateRejects++;
            LogDebugLine($"[BrioVfx] actor 包围盒候选被拒({_actorBoundsCandidateRejects}/3): 偏移=0x{offset:X} 指针=0x{candidate:X} 原因={reason}（只跳过该候选，其余候选继续并集）path={path}");
        }
    }

    private unsafe static nint ReadObjectVTableOrZero(nint instance)
    {
        try
        {
            if (!NativeMemoryGuard.IsSafeReadableRange(instance, sizeof(void*)))
            {
                return 0;
            }
            return *(nint*)instance;
        }
        catch (Exception exception)
        {
            Brio.Log.Error(exception, "读取对象虚表指针失败（按 0 处理）");
            return 0;
        }
    }

    private nint ResolveSceneVfxObjectVTable()
    {
        nint sceneVfxObjectVTableCache = _sceneVfxObjectVTableCache;
        if (sceneVfxObjectVTableCache != 0)
        {
            return sceneVfxObjectVTableCache;
        }
        try
        {
            if (_liveVfx is StaticVfxObject staticVfx)
            {
                nint num = ReadStaticVfxObjectVTable(staticVfx);
                if (num != 0)
                {
                    CacheSceneVfxObjectVTable(num);
                    return num;
                }
            }
            foreach (IWorldObject item in _spawnedForCapture)
            {
                if (item is StaticVfxObject staticVfx2)
                {
                    nint num2 = ReadStaticVfxObjectVTable(staticVfx2);
                    if (num2 != 0)
                    {
                        CacheSceneVfxObjectVTable(num2);
                        return num2;
                    }
                }
            }
            foreach (WorldObjectEntity spawnedEntity in _worldObjectService.SpawnedEntities)
            {
                if (spawnedEntity.GameBgObject is StaticVfxObject staticVfx3)
                {
                    nint num3 = ReadStaticVfxObjectVTable(staticVfx3);
                    if (num3 != 0)
                    {
                        CacheSceneVfxObjectVTable(num3);
                        return num3;
                    }
                }
            }
        }
        catch (Exception exception)
        {
            Brio.Log.Error(exception, "取参考 VfxObject 虚表失败（本轮主策略按“无法证明类型”处理）");
        }
        return 0;
    }

    private void CacheSceneVfxObjectVTable(nint vtable)
    {
        if (vtable != 0)
        {
            _sceneVfxObjectVTableCache = vtable;
            NoteReferenceVfxObjectVTable(vtable, "已存在的静态特效");
        }
    }

    private async Task<nint> EnsureReferenceVfxObjectVTableAsync(CancellationToken token)
    {
        if (_sceneVfxObjectVTableCache != 0)
        {
            return _sceneVfxObjectVTableCache;
        }
        try
        {
            nint num = await _framework.RunOnFrameworkThread(() => ResolveSceneVfxObjectVTable());
            if (num != 0)
            {
                return num;
            }
        }
        catch (Exception exception)
        {
            Brio.Log.Error(exception, "[BrioVfx] 从现场静态特效取参考虚表失败（继续试临时静态特效）");
        }
        string[] referenceVfxObjectProbePaths = ReferenceVfxObjectProbePaths;
        foreach (string probePath in referenceVfxObjectProbePaths)
        {
            if (token.IsCancellationRequested)
            {
                LogDebugLine("[BrioVfx] 参考VfxObject虚表: 预热被取消 → 本轮主策略不可用（只走候选偏移兜底）");
                return 0;
            }
            nint num3;
            try
            {
                if (IsPathInUseForStaticVfx(probePath))
                {
                    LogDebugLine("[BrioVfx] 参考VfxObject虚表: 候选路径正在被使用，跳过（避免摘掉它的 HandledVFX 注册）path=" + probePath);
                    continue;
                }
                num3 = await _worldObjectService.ProbeVfxObjectVTableAsync(probePath);
            }
            catch (Exception exception2)
            {
                Brio.Log.Error(exception2, "[BrioVfx] 临时静态特效取虚表失败（换下一条候选路径）path=" + probePath);
                continue;
            }
            if (num3 == 0)
            {
                LogDebugLine("[BrioVfx] 参考VfxObject虚表: 临时静态特效这条路径没取到（换下一条候选路径）path=" + probePath);
                continue;
            }
            _sceneVfxObjectVTableCache = num3;
            NoteReferenceVfxObjectVTable(num3, "临时静态特效（已立刻销毁）");
            return num3;
        }
        NoteReferenceVfxObjectVTableFailure();
        return 0;
    }

    private bool IsPathInUseForStaticVfx(string path)
    {
        try
        {
            foreach (string path2 in Paths)
            {
                if (string.Equals(path2?.Trim(), path, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            foreach (WorldObjectEntity spawnedEntity in _worldObjectService.SpawnedEntities)
            {
                if (spawnedEntity.GameBgObject is StaticVfxObject staticVfxObject && string.Equals(staticVfxObject.Path, path, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            foreach (IWorldObject item in _spawnedForCapture)
            {
                if (item is StaticVfxObject staticVfxObject2 && string.Equals(staticVfxObject2.Path, path, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        catch (Exception exception)
        {
            Brio.Log.Error(exception, "[BrioVfx] 判断候选探针路径是否在用失败（按「在用」处理，即放弃这条候选）path=" + path);
            return true;
        }
        return false;
    }

    private void NoteReferenceVfxObjectVTable(nint vtable, string source)
    {
        if (_referenceVfxObjectVTableSourceLogged == 0)
        {
            _referenceVfxObjectVTableSourceLogged = 1;
            Log($"[BrioVfx] 参考VfxObject虚表: 0x{vtable:X} 来源={source}（已缓存，本进程内不再生成）");
        }
    }

    private void NoteReferenceVfxObjectVTableFailure()
    {
        if (_referenceVfxObjectVTableSourceLogged == 0)
        {
            _referenceVfxObjectVTableSourceLogged = -1;
            LogWarning("[BrioVfx] 参考VfxObject虚表: 取不到（现场没有静态特效，临时生成也全部失败：" + string.Join(" / ", ReferenceVfxObjectProbePaths) + "）→ actor 包围盒主策略不可用，只走候选偏移兜底（不猜虚表地址）");
        }
    }

    private unsafe static nint ReadStaticVfxObjectVTable(StaticVfxObject staticVfx)
    {
        try
        {
            if (!staticVfx.IsEngineReady)
            {
                return 0;
            }
            VfxObject* vFX = staticVfx.VFX;
            if (vFX == null)
            {
                return 0;
            }
            return *(nint*)vFX;
        }
        catch (Exception exception)
        {
            Brio.Log.Error(exception, "读取静态特效对象的虚表失败（按 0 处理）");
            return 0;
        }
    }

    private void LogActorBoundsStagehandLine(string path, nint vfxData, nint vfxObject, int loadState, bool success, string reason, VfxBounds? bounds)
    {
        if (!string.Equals(_actorBoundsStagehandLoggedPath, path, StringComparison.Ordinal))
        {
            _actorBoundsStagehandLoggedPath = path;
            _actorBoundsStagehandLoggedFailure = false;
            _actorBoundsStagehandLoggedSuccess = false;
        }
        if (success)
        {
            if (_actorBoundsStagehandLoggedSuccess)
            {
                return;
            }
            _actorBoundsStagehandLoggedSuccess = true;
        }
        else
        {
            if (_actorBoundsStagehandLoggedFailure)
            {
                return;
            }
            _actorBoundsStagehandLoggedFailure = true;
        }
        string value = ((vfxObject == 0) ? "无" : $"0x{vfxObject:X}");
        string value2;
        if (success && bounds.HasValue)
        {
            VfxBounds valueOrDefault = bounds.GetValueOrDefault();
            value2 = $"结果=成功 对角={valueOrDefault.Diagonal:F3} 尺寸=({valueOrDefault.Size.X:F2},{valueOrDefault.Size.Y:F2},{valueOrDefault.Size.Z:F2}) 中心=({valueOrDefault.Center.X:F1},{valueOrDefault.Center.Y:F1},{valueOrDefault.Center.Z:F1})";
        }
        else
        {
            value2 = "结果=失败 原因=" + reason;
        }
        Log($"[BrioVfx] actor 包围盒(Stagehand式): VfxData=0x{vfxData:X} → VfxObject={value} LoadState={loadState} {value2} path={path}");
    }

    private unsafe ActorEngineBoundsResult? TryGetActorEngineBoundsCore(ActorVfxObject actorVfx)
    {
        string path = actorVfx.Path;
        global::Brio.Game.VFX.Intertop.VfxData* vfxDataPointer = actorVfx.VfxDataPointer;
        if (vfxDataPointer == null)
        {
            return null;
        }
        global::Brio.Game.VFX.Intertop.VfxResourceInstance* vfxResourceInstance = vfxDataPointer->VfxResourceInstance;
        if (vfxResourceInstance == null)
        {
            return null;
        }
        if (!NativeMemoryGuard.IsSafeReadableRange((nint)vfxResourceInstance, sizeof(global::Brio.Game.VFX.Intertop.VfxResourceInstance)))
        {
            return null;
        }
        global::Brio.Game.VFX.Intertop.VfxResourceObject* vfxResourceHandle = vfxResourceInstance->VfxResourceHandle;
        if (vfxResourceHandle == null)
        {
            return null;
        }
        if (!NativeMemoryGuard.IsSafeReadableRange((nint)vfxResourceHandle, sizeof(global::Brio.Game.VFX.Intertop.VfxResourceObject)))
        {
            return null;
        }
        ApricotResourceHandle* apricotResourceHandle = vfxResourceHandle->ApricotResourceHandle;
        if (apricotResourceHandle == null)
        {
            return null;
        }
        if (!NativeMemoryGuard.IsSafeReadableRange((nint)apricotResourceHandle, sizeof(ApricotResourceHandle)))
        {
            return null;
        }
        int loadState = apricotResourceHandle->LoadState;
        if (loadState < 7)
        {
            return null;
        }
        nint num = ReadObjectVTableOrZero((nint)vfxDataPointer);
        nint num2 = ResolveSceneVfxObjectVTable();
        if (num2 != 0 && num == num2)
        {
            VfxObject* ptr = (VfxObject*)vfxDataPointer;
            if (NativeMemoryGuard.IsSafeReadableRange((nint)ptr, sizeof(VfxObject)) && NativeMemoryGuard.IsSafeVirtualTablePointer((nint)ptr, 224))
            {
                try
                {
                    VfxBounds? vfxBounds = ReadBoundsFromDrawObject((DrawObject*)ptr);
                    if (vfxBounds.HasValue)
                    {
                        VfxBounds valueOrDefault = vfxBounds.GetValueOrDefault();
                        ActorEngineBoundsResult value = new ActorEngineBoundsResult(valueOrDefault, 1, valueOrDefault.Diagonal, valueOrDefault.Diagonal.ToString("F2", CultureInfo.InvariantCulture), HasSiblingInstance: false);
                        LogActorBoundsStagehandLine(path, (nint)vfxDataPointer, (nint)ptr, loadState, success: true, "ComputeOrientedBounds 直接成功（Stagehand 式）", valueOrDefault);
                        return value;
                    }
                    LogActorBoundsStagehandLine(path, (nint)vfxDataPointer, (nint)ptr, loadState, success: false, "ComputeOrientedBounds 返回退化/非有限尺寸", null);
                }
                catch (Exception ex)
                {
                    Brio.Log.Error(ex, "actor 包围盒(Stagehand式): ComputeOrientedBounds 抛出异常（已退回候选偏移兜底）");
                    LogActorBoundsStagehandLine(path, (nint)vfxDataPointer, (nint)ptr, loadState, success: false, "ComputeOrientedBounds 抛出 " + ex.GetType().Name, null);
                }
            }
            else
            {
                LogActorBoundsStagehandLine(path, (nint)vfxDataPointer, (nint)ptr, loadState, success: false, "结构体区间或虚表不可读（已退回候选偏移兜底）", null);
            }
        }
        else
        {
            string text = ((num2 == 0) ? $"没有参考 VfxObject 虚表（预热未成功/未执行，无法证明类型） VfxData虚表=0x{num:X}" : $"VfxData 虚表(0x{num:X}) ≠ VfxObject 虚表(0x{num2:X}) → 不是同一个类，禁止直接转 DrawObject");
            LogActorBoundsStagehandLine(path, (nint)vfxDataPointer, 0, loadState, success: false, text + "（已退回候选偏移兜底）", null);
        }
        nint num3 = (nint)vfxResourceInstance;
        nint* ptr2 = stackalloc nint[8];
        int num4 = 0;
        System.Numerics.Vector3 vector = default;
        System.Numerics.Vector3 vector2 = default;
        int num5 = 0;
        float num6 = 0f;
        bool hasSiblingInstance = false;
        string text2 = string.Empty;
        int value2 = 0;
        string value3 = string.Empty;
        string value4 = string.Empty;
        int[] actorVfxObjectCandidateOffsets = ActorVfxObjectCandidateOffsets;
        foreach (int num7 in actorVfxObjectCandidateOffsets)
        {
            if (!NativeMemoryGuard.IsSafeReadableRange((nint)((byte*)vfxDataPointer + num7), sizeof(void*)))
            {
                continue;
            }
            VfxBounds? vfxBounds2;
            if (!TryReadCandidatePointer(vfxDataPointer, num7, out var candidate))
            {
                NoteRejectedCandidate(path, num7, IntPtr.Zero, "候选偏移不可读/读取抛异常");
            }
            else
            {
                if (candidate == IntPtr.Zero)
                {
                    continue;
                }
                if (!NativeMemoryGuard.IsSafeReadableRange(candidate, sizeof(VFXObject)))
                {
                    NoteRejectedCandidate(path, num7, candidate, "VFXObject 区间不可读");
                    continue;
                }
                bool flag = false;
                for (int j = 0; j < num4; j++)
                {
                    if (ptr2[j] == candidate)
                    {
                        flag = true;
                        break;
                    }
                }
                if (flag)
                {
                    continue;
                }
                if (!TryReadVfxResourceInstance(candidate, out var instancePointer))
                {
                    NoteRejectedCandidate(path, num7, candidate, "VfxResourceInstance(0x2A0) 不可读/读取抛异常");
                    continue;
                }
                global::Brio.Game.VFX.Intertop.VfxResourceInstance* ptr3 = (global::Brio.Game.VFX.Intertop.VfxResourceInstance*)instancePointer;
                if (ptr3 == null)
                {
                    continue;
                }
                if (ptr3 != (global::Brio.Game.VFX.Intertop.VfxResourceInstance*)num3)
                {
                    if (!NativeMemoryGuard.IsSafeReadableRange((nint)ptr3, sizeof(global::Brio.Game.VFX.Intertop.VfxResourceInstance)) || ptr3->Owner != vfxDataPointer)
                    {
                        continue;
                    }
                    hasSiblingInstance = true;
                }
                try
                {
                    if (!NativeMemoryGuard.IsSafeVirtualTablePointer(candidate, sizeof(void*) * 2))
                    {
                        continue;
                    }
                    vfxBounds2 = ReadBoundsFromDrawObject((DrawObject*)candidate);
                    goto IL_04fe;
                }
                catch (Exception ex2)
                {
                    Brio.Log.Error(ex2, "读取单个 actor 绘制实例的包围盒失败（跳过该实例）");
                    if (_actorBoundsProbeErrors < 3)
                    {
                        _actorBoundsProbeErrors++;
                        LogWarning($"[BrioVfx] actor 包围盒探针异常({_actorBoundsProbeErrors}/3): 单个实例读包围盒抛出异常 → 已跳过该实例（其余实例继续并集）path={path} 实例=0x{candidate:X} 异常={ex2.GetType().Name}: {ex2.Message}");
                    }
                }
            }
            continue;
            IL_04fe:
            if (vfxBounds2.HasValue)
            {
                VfxBounds valueOrDefault2 = vfxBounds2.GetValueOrDefault();
                System.Numerics.Vector3 vector3 = valueOrDefault2.Size * 0.5f;
                System.Numerics.Vector3 vector4 = valueOrDefault2.Center - vector3;
                System.Numerics.Vector3 vector5 = valueOrDefault2.Center + vector3;
                if (num5 == 0)
                {
                    vector = vector4;
                    vector2 = vector5;
                }
                else
                {
                    vector = System.Numerics.Vector3.Min(vector, vector4);
                    vector2 = System.Numerics.Vector3.Max(vector2, vector5);
                }
                num5++;
                float diagonal = valueOrDefault2.Diagonal;
                num6 = MathF.Max(num6, diagonal);
                text2 = ((text2.Length == 0) ? diagonal.ToString("F2", CultureInfo.InvariantCulture) : (text2 + "/" + diagonal.ToString("F2", CultureInfo.InvariantCulture)));
                if (num4 == 0)
                {
                    value2 = num7;
                    value3 = $"{valueOrDefault2.Size.X:F2},{valueOrDefault2.Size.Y:F2},{valueOrDefault2.Size.Z:F2}";
                    value4 = $"{valueOrDefault2.Center.X:F1},{valueOrDefault2.Center.Y:F1},{valueOrDefault2.Center.Z:F1}";
                }
                if (num4 < 8)
                {
                    ptr2[num4] = candidate;
                    num4++;
                }
            }
        }
        if (num5 == 0)
        {
            return null;
        }
        System.Numerics.Vector3 size = vector2 - vector;
        System.Numerics.Vector3 center = (vector2 + vector) * 0.5f;
        float num8 = size.LengthSquared();
        if (!float.IsFinite(num8) || num8 < 1E-06f || num8 > 1000000f)
        {
            return null;
        }
        if (!float.IsFinite(center.X) || !float.IsFinite(center.Y) || !float.IsFinite(center.Z))
        {
            return null;
        }
        ActorEngineBoundsResult value5 = new ActorEngineBoundsResult(new VfxBounds(size, center), num5, num6, text2, hasSiblingInstance);
        if (_actorBoundsProbeLogged < 3)
        {
            _actorBoundsProbeLogged++;
            Log($"[BrioVfx] 角色特效包围盒探针({_actorBoundsProbeLogged}/3): {path} 首个命中偏移=0x{value2:X} 首个实例 size=({value3}) center=({value4}) {value5.Describe()}");
        }
        if (!string.Equals(_actorBoundsUnionLoggedPath, path, StringComparison.Ordinal))
        {
            _actorBoundsUnionLoggedPath = path;
            Log("[BrioVfx] actor 包围盒: " + value5.Describe() + " path=" + path);
        }
        return value5;
    }

    private unsafe static VfxBounds? ReadBoundsFromDrawObject(DrawObject* drawObject)
    {
        if (drawObject == null)
        {
            return null;
        }
        OrientedBounds orientedBounds = default;
        drawObject->ComputeOrientedBounds(&orientedBounds);
        System.Numerics.Vector3 vector = orientedBounds.HalfExtents;
        System.Numerics.Vector3 size = new System.Numerics.Vector3(MathF.Abs(vector.X) * 2f, MathF.Abs(vector.Y) * 2f, MathF.Abs(vector.Z) * 2f);
        float num = size.LengthSquared();
        if (!float.IsFinite(num) || num < 1E-06f || num > 1000000f)
        {
            return null;
        }
        System.Numerics.Vector3 center = new System.Numerics.Vector3(orientedBounds.Transform.M41, orientedBounds.Transform.M42, orientedBounds.Transform.M43);
        if (!float.IsFinite(center.X) || !float.IsFinite(center.Y) || !float.IsFinite(center.Z))
        {
            return null;
        }
        return new VfxBounds(size, center);
    }

    private async Task CaptureCameraBaselineAsync()
    {
        (System.Numerics.Vector2, float, System.Numerics.Vector3, System.Numerics.Vector3)? tuple = await _framework.RunOnFrameworkThread(() =>
        {
            VirtualCamera? currentCamera = _cameraManager.CurrentCamera;
            return (currentCamera != null) ? new (System.Numerics.Vector2, float, System.Numerics.Vector3, System.Numerics.Vector3)?((currentCamera.Angle, currentCamera.Zoom, currentCamera.TargetOffset, currentCamera.PositionOffset)) : (((System.Numerics.Vector2, float, System.Numerics.Vector3, System.Numerics.Vector3)?)null);
        });
        if (tuple.HasValue)
        {
            (System.Numerics.Vector2, float, System.Numerics.Vector3, System.Numerics.Vector3) valueOrDefault = tuple.GetValueOrDefault();
            _baselineAngle = valueOrDefault.Item1;
            _baselineZoom = valueOrDefault.Item2;
            _baselineTargetOffset = valueOrDefault.Item3;
            _baselinePositionOffset = valueOrDefault.Item4;
            _hasBaselineZoom = valueOrDefault.Item2 > 0.01f;
            _hasCameraBaseline = true;
            _savedTargetOffset = valueOrDefault.Item3;
            Log($"[BrioVfx] 相机基准已记录：角度=({valueOrDefault.Item1.X * 180f / (float)Math.PI:F1}°,{valueOrDefault.Item1.Y * 180f / (float)Math.PI:F1}°) 距离={valueOrDefault.Item2:F2} 平移=({valueOrDefault.Item3.X:F2},{valueOrDefault.Item3.Y:F2},{valueOrDefault.Item3.Z:F2})");
        }
        else
        {
            _hasBaselineZoom = false;
            LogWarning("[BrioVfx] 取不到相机，本轮不做相机基准还原（取景仍会逐条自行设定角度/距离）");
        }
    }

    private async Task RestoreCameraBaselineAsync(string reason)
    {
        if (!_hasCameraBaseline)
        {
            return;
        }
        System.Numerics.Vector2 angle = _baselineAngle;
        float zoom = _baselineZoom;
        System.Numerics.Vector3 targetOffset = _baselineTargetOffset;
        System.Numerics.Vector3 positionOffset = _baselinePositionOffset;
        try
        {
            await _framework.RunOnFrameworkThread(() =>
            {
                VirtualCamera? currentCamera = _cameraManager.CurrentCamera;
                if (currentCamera != null && currentCamera.IsActiveCamera && !currentCamera.IsFreeCamera)
                {
                    currentCamera.Angle = angle;
                    currentCamera.TargetOffset = targetOffset;
                    currentCamera.PositionOffset = positionOffset;
                    if (zoom > 0.01f)
                    {
                        currentCamera.Zoom = zoom;
                    }
                }
            });
            _cameraPanOffset = System.Numerics.Vector3.Zero;
            _cameraPannedForPath = false;
            _zoomChangedForPath = false;
            _savedTargetOffset = targetOffset;
        }
        catch (Exception exception)
        {
            Brio.Log.Error(exception, "还原相机基准状态失败（" + reason + "）");
        }
    }

    private void RegisterBoundsProbeResult(bool useActor, bool hit)
    {
        if (hit)
        {
            if (useActor)
            {
                _actorBoundsMissStreak = 0;
            }
            else
            {
                _staticBoundsMissStreak = 0;
            }
            return;
        }
        if (useActor)
        {
            _actorBoundsMissStreak++;
            return;
        }
        _staticBoundsMissStreak++;
        if (_staticBoundsMissStreak >= 20 && !_engineBoundsDisabledForStatic)
        {
            _engineBoundsDisabledForStatic = true;
            LogWarning($"[BrioVfx] 连续 {20} 条静态特效都取不到引擎包围盒，本轮剩余路径改用画面差值取景");
        }
    }

    private void LogBoundsProbe(string path, VfxBounds bounds, System.Numerics.Vector3 objectPosition, bool usedRelativeCenter)
    {
        if (_boundsProbeLogged < 3)
        {
            _boundsProbeLogged++;
            Log($"[BrioVfx] 包围盒探针({_boundsProbeLogged}/3): {path} size=({bounds.Size.X:F2},{bounds.Size.Y:F2},{bounds.Size.Z:F2}) center=({bounds.Center.X:F1},{bounds.Center.Y:F1},{bounds.Center.Z:F1}) objPos=({objectPosition.X:F1},{objectPosition.Y:F1},{objectPosition.Z:F1}) 采用相对偏移={usedRelativeCenter}");
        }
    }

    private unsafe VfxTimelineSnapshot ReadTimelineSnapshot(nint instance)
    {
        if (!IsSafeInstancePtr(instance))
        {
            return VfxTimelineSnapshot.Invalid;
        }
        try
        {
            return new VfxTimelineSnapshot(Valid: true, ((global::Brio.Game.VFX.VfxResourceInstance*)instance)->ElapsedFrames, ((global::Brio.Game.VFX.VfxResourceInstance*)instance)->PlayMode, ((global::Brio.Game.VFX.VfxResourceInstance*)instance)->SpeedFlag, ((global::Brio.Game.VFX.VfxResourceInstance*)instance)->ActiveFlag, *(float*)(instance + 112), *(int*)(instance + 112), instance);
        }
        catch (Exception exception)
        {
            Brio.Log.Error(exception, "读取 VFX 时间轴字段失败");
            return VfxTimelineSnapshot.Invalid;
        }
    }

    private unsafe nint ResolveResourceInstance(IWorldObject obj)
    {
        try
        {
            if (!(obj is StaticVfxObject staticVfxObject))
            {
                if (obj is ActorVfxObject { VfxDataPointer: var vfxDataPointer })
                {
                    if (vfxDataPointer == null)
                    {
                        return IntPtr.Zero;
                    }
                    if (!ActorVfxObject.IsSafeReadablePtr((nint)((byte*)vfxDataPointer + 440)))
                    {
                        return IntPtr.Zero;
                    }
                    nint vfxResourceInstance = (nint)vfxDataPointer->VfxResourceInstance;
                    return IsSafeInstancePtr(vfxResourceInstance) ? vfxResourceInstance : IntPtr.Zero;
                }
                return IntPtr.Zero;
            }
            if (!staticVfxObject.IsValid || staticVfxObject.VFX == null)
            {
                return IntPtr.Zero;
            }
            nint vfxResource = (nint)staticVfxObject.VfxResource;
            return IsSafeInstancePtr(vfxResource) ? vfxResource : IntPtr.Zero;
        }
        catch (Exception exception)
        {
            Brio.Log.Error(exception, "解析 VFX 资源实例失败");
            return IntPtr.Zero;
        }
    }

    private static bool IsSafeInstancePtr(nint instance)
    {
        if (instance != IntPtr.Zero && ActorVfxObject.IsSafeReadablePtr(instance) && ActorVfxObject.IsSafeReadablePtr(instance + 112))
        {
            return ActorVfxObject.IsSafeReadablePtr(instance + 196);
        }
        return false;
    }

    private static bool IsSafeWritablePtr(nint address, int length)
    {
        if (address == IntPtr.Zero || length <= 0)
        {
            return false;
        }
        if (IsPageWritable(address))
        {
            return IsPageWritable(address + length - 1);
        }
        return false;
    }

    private static bool IsPageWritable(nint address)
    {
        MemoryBasicInformation lpBuffer = default;
        if (VirtualQuery(address, out lpBuffer, (nuint)Marshal.SizeOf<MemoryBasicInformation>()) == 0)
        {
            return false;
        }
        if (lpBuffer.State != 4096)
        {
            return false;
        }
        return (lpBuffer.Protect & 0xFF & 0xCC) != 0;
    }

    [DllImport("kernel32.dll")]
    private static extern nuint VirtualQuery(nint lpAddress, out MemoryBasicInformation lpBuffer, nuint dwLength);

    private void LogTimelineCalibration(TimelineProbe probe)
    {
        string value = TakeRestartFirstFrameText(probe);
        if (!probe.HasAny)
        {
            Log($"[BrioVfx] 时间轴标定: 首帧=读不到 末帧=读不到 最大=读不到 回绕=0次 用时={probe.LastMs - probe.FirstMs}ms 速度=未知（{probe.Misses} 次读数全部失败：实例未就绪或指针不可读）（重播后首帧={value}） ({CurrentPath})");
            return;
        }
        Log($"[BrioVfx] 时间轴标定: 首帧={probe.First} 末帧={probe.Last} 最大={probe.Max} 回绕={probe.Wraps}次 用时={probe.LastMs - probe.FirstMs}ms 速度={probe.FramesPerSecond:F2}帧/秒（重播后首帧={value}） ({CurrentPath})");
        DefaultInterpolatedStringHandler defaultInterpolatedStringHandler = new DefaultInterpolatedStringHandler(107, 10);
        defaultInterpolatedStringHandler.AppendLiteral("[BrioVfx] 时间轴标定(诊断): 采样=");
        defaultInterpolatedStringHandler.AppendFormatted(probe.Samples);
        defaultInterpolatedStringHandler.AppendLiteral("次 读失败=");
        defaultInterpolatedStringHandler.AppendFormatted(probe.Misses);
        defaultInterpolatedStringHandler.AppendLiteral("次 递增步=");
        defaultInterpolatedStringHandler.AppendFormatted(probe.Increases);
        defaultInterpolatedStringHandler.AppendLiteral(" 最小=");
        defaultInterpolatedStringHandler.AppendFormatted(probe.Min);
        defaultInterpolatedStringHandler.AppendLiteral(" 累计增帧=");
        defaultInterpolatedStringHandler.AppendFormatted(probe.AdvancedFrames);
        defaultInterpolatedStringHandler.AppendLiteral(" ");
        defaultInterpolatedStringHandler.AppendLiteral("引擎速度0x70按float=");
        defaultInterpolatedStringHandler.AppendFormatted(probe.LastSpeedFloat, "F2");
        defaultInterpolatedStringHandler.AppendLiteral(" 末次读数[");
        defaultInterpolatedStringHandler.AppendFormatted(probe.LastSnapshot.Describe());
        defaultInterpolatedStringHandler.AppendLiteral("] 本段时间轴寿命=");
        defaultInterpolatedStringHandler.AppendFormatted(probe.LastMs - probe.FirstMs);
        defaultInterpolatedStringHandler.AppendLiteral("ms ");
        defaultInterpolatedStringHandler.AppendLiteral("（时长表寿命=");
        int num = KnownLifeMsOf(CurrentPath);
        defaultInterpolatedStringHandler.AppendFormatted((num > 0) ? $"{num}ms" : "未知");
        defaultInterpolatedStringHandler.AppendLiteral("：回绕周期≈它 说明确实在循环） (");
        defaultInterpolatedStringHandler.AppendFormatted(CurrentPath);
        defaultInterpolatedStringHandler.AppendLiteral(")");
        Log(defaultInterpolatedStringHandler.ToStringAndClear());
    }

    private string TakeRestartFirstFrameText(TimelineProbe probe)
    {
        string text = ((string.Equals(_timelineSegmentPath, CurrentPath, StringComparison.OrdinalIgnoreCase) && _timelinePrevSegmentFirstFrame >= 0) ? $"本路径上一段首帧={_timelinePrevSegmentFirstFrame}、末帧={_timelinePrevSegmentLastFrame}" : "本路径第一段，无上一段可比");
        if (!probe.HasAny)
        {
            return "读不到；" + text;
        }
        _timelineSegmentPath = CurrentPath;
        _timelinePrevSegmentFirstFrame = probe.First;
        _timelinePrevSegmentLastFrame = probe.Last;
        return $"{probe.First}；{text}";
    }

    private async Task<bool> TryFreezeAtFrameAsync(IWorldObject obj, int frame, CancellationToken token)
    {
        List<string> steps = new List<string>();
        if (obj == null || !obj.IsValid)
        {
            steps.Add("对象无效（未生成 / 已结束）→ 无法冻结");
            FinishFreezeDiagnostics(frame, success: false, steps);
            return false;
        }
        FreezeAttemptResult attempt = await _framework.RunOnFrameworkThread(() => RunFreezeAttempts(obj, frame, steps));
        VfxTimelineSnapshot vfxTimelineSnapshot;
        try
        {
            await WaitFrames(1, token);
            vfxTimelineSnapshot = await _framework.RunOnFrameworkThread(() => ReadTimelineSnapshot(ResolveResourceInstance(obj)));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex2)
        {
            steps.Add("过一帧后读回=异常 " + ex2.GetType().Name + ": " + ex2.Message);
            vfxTimelineSnapshot = VfxTimelineSnapshot.Invalid;
        }
        bool flag = attempt.Wrote && vfxTimelineSnapshot.Valid && vfxTimelineSnapshot.ElapsedFrames == frame;
        steps.Add(flag ? $"过一帧后读数: {vfxTimelineSnapshot.Describe()} → **仍停在请求帧 {frame}**，这一种写法引擎认了（写法{attempt.AcceptedStep}）" : $"过一帧后读数: {vfxTimelineSnapshot.Describe()} → 没有停在请求帧（{(attempt.Wrote ? $"写法{attempt.AcceptedStep} 写进去了但被引擎改写" : "没有任何写法把帧号写进去")}）");
        FinishFreezeDiagnostics(frame, flag, steps);
        return flag;
    }

    private void FinishFreezeDiagnostics(int frame, bool success, List<string> steps)
    {
        string lastFreezeDiagnostics;
        if (success)
        {
            lastFreezeDiagnostics = $"成功：请求帧={frame}，引擎接受了写帧并在下一帧保持";
        }
        else
        {
            lastFreezeDiagnostics = ((steps.Count > 0) ? $"失败：请求帧={frame}；最后一步 = {steps[steps.Count - 1]}" : $"失败：请求帧={frame}");
        }
        LastFreezeDiagnostics = lastFreezeDiagnostics;
        Log($"[BrioVfx] 冻结时间轴: 请求帧={frame} 结论={(success ? "成功（引擎认了写帧）" : "失败（四种写法都没让引擎停在指定帧）")} 写法={LastFreezeDiagnostics}");
        if (!_freezeVerboseLog)
        {
            return;
        }
        foreach (string step in steps)
        {
            Log("[BrioVfx] 冻结时间轴·" + step);
        }
    }

    private unsafe FreezeAttemptResult RunFreezeAttempts(IWorldObject obj, int frame, List<string> steps)
    {
        nint num = ResolveResourceInstance(obj);
        if (num == IntPtr.Zero)
        {
            steps.Add("解析资源实例失败：指针为空或不在可读页内（未就绪 / 已失效）→ 后面每一步都无法进行");
            return new FreezeAttemptResult(Wrote: false, 0, VfxTimelineSnapshot.Invalid);
        }
        global::Brio.Game.VFX.VfxResourceInstance* ptr = (global::Brio.Game.VFX.VfxResourceInstance*)num;
        VfxTimelineSnapshot vfxTimelineSnapshot = ReadTimelineSnapshot(num);
        steps.Add("写前读数: " + vfxTimelineSnapshot.Describe());
        try
        {
            bool flag = TryPauseInstance(obj);
            VfxTimelineSnapshot vfxTimelineSnapshot2 = ReadTimelineSnapshot(num);
            steps.Add("写法a 引擎暂停=" + (flag ? "已下发" : "未下发（对象类型不支持）") + "；暂停后读数: " + vfxTimelineSnapshot2.Describe());
            if (vfxTimelineSnapshot2.Valid && (vfxTimelineSnapshot2.PlayMode != vfxTimelineSnapshot.PlayMode || vfxTimelineSnapshot2.SpeedFlag != vfxTimelineSnapshot.SpeedFlag))
            {
                steps.Add($"写法a 暂停态观察: 引擎**确实**改写了 PlayMode/SpeedFlag —— 这就是引擎自己的「暂停态」表示（PlayMode 0x{vfxTimelineSnapshot.PlayMode:X}→0x{vfxTimelineSnapshot2.PlayMode:X}、SpeedFlag 0x{vfxTimelineSnapshot.SpeedFlag:X}→0x{vfxTimelineSnapshot2.SpeedFlag:X}）");
            }
            else
            {
                steps.Add("写法a 暂停态观察: 引擎没有改写 PlayMode/SpeedFlag → **拒绝猜位模式硬写**（0xB4 的 PlayMode 与 0xB5 的 SpeedFlag 地址重叠，猜错会破坏实例状态）");
            }
        }
        catch (Exception ex)
        {
            steps.Add("写法a 引擎暂停=失败 " + ex.GetType().Name + ": " + ex.Message);
        }
        bool wrote = false;
        int acceptedStep = 0;
        VfxTimelineSnapshot written = VfxTimelineSnapshot.Invalid;
        if (!IsSafeWritablePtr(num + 116, 4))
        {
            steps.Add("写法b 直接写帧=跳过：0x74 不在可写页内（指针越界 / 已失效）");
        }
        else
        {
            try
            {
                ptr->ElapsedFrames = frame;
                VfxTimelineSnapshot vfxTimelineSnapshot3 = ReadTimelineSnapshot(num);
                bool flag2 = vfxTimelineSnapshot3.Valid && vfxTimelineSnapshot3.ElapsedFrames == frame;
                steps.Add($"写法b 直接写帧(0x74)={frame} → 读回={(vfxTimelineSnapshot3.Valid ? vfxTimelineSnapshot3.ElapsedFrames.ToString(CultureInfo.InvariantCulture) : "读失败")}（{(flag2 ? "一致：写得进去，但还要看下一帧是否被引擎覆盖" : "不一致：写不进去")}）");
                if (flag2)
                {
                    wrote = true;
                    acceptedStep = 2;
                    written = vfxTimelineSnapshot3;
                }
            }
            catch (Exception ex2)
            {
                steps.Add("写法b 直接写帧=异常 " + ex2.GetType().Name + ": " + ex2.Message);
            }
        }
        nint num2 = ResolveUpdateTarget(obj);
        if (num2 == IntPtr.Zero)
        {
            steps.Add("写法c 写帧+Update=跳过：拿不到可信的 VfxObject*（角色特效需要自校验命中候选偏移，没命中就不冒险调用）");
        }
        else
        {
            float[] freezeUpdateDeltas = FreezeUpdateDeltas;
            for (int i = 0; i < freezeUpdateDeltas.Length; i++)
            {
                float deltaSeconds = freezeUpdateDeltas[i];
                try
                {
                    if (!IsSafeWritablePtr(num + 116, 4))
                    {
                        steps.Add("写法c 写帧+Update=跳过：0x74 不在可写页内");
                        break;
                    }
                    ptr->ElapsedFrames = frame;
                    ((VfxObject*)num2)->Update(deltaSeconds);
                    VfxTimelineSnapshot vfxTimelineSnapshot4 = ReadTimelineSnapshot(num);
                    bool flag3 = vfxTimelineSnapshot4.Valid && vfxTimelineSnapshot4.ElapsedFrames == frame;
                    steps.Add($"写法c 写帧(0x74)={frame} + Update({deltaSeconds.ToString("F4", CultureInfo.InvariantCulture)}f) → 读回={(vfxTimelineSnapshot4.Valid ? vfxTimelineSnapshot4.ElapsedFrames.ToString(CultureInfo.InvariantCulture) : "读失败")}（{(flag3 ? "保持" : "被引擎改写")}）");
                    if (flag3)
                    {
                        wrote = true;
                        acceptedStep = 3;
                        written = vfxTimelineSnapshot4;
                    }
                }
                catch (Exception ex3)
                {
                    steps.Add($"写法c 写帧+Update({deltaSeconds.ToString("F4", CultureInfo.InvariantCulture)}f)=异常 {ex3.GetType().Name}: {ex3.Message}");
                }
            }
        }
        try
        {
            bool flag4 = TrySetSpeedZero(obj);
            bool flag5 = TryPauseInstance(obj);
            VfxTimelineSnapshot vfxTimelineSnapshot5 = ReadTimelineSnapshot(num);
            steps.Add($"写法d 置暂停态: 引擎速度归零={(flag4 ? "已下发" : "不支持")}、引擎暂停={(flag5 ? "已下发" : "不支持")}；读数: {vfxTimelineSnapshot5.Describe()}");
            if (!IsSafeWritablePtr(num + 116, 4))
            {
                steps.Add("写法d 暂停态下写帧=跳过：0x74 不在可写页内");
            }
            else
            {
                ptr->ElapsedFrames = frame;
                if (num2 != IntPtr.Zero)
                {
                    ((VfxObject*)num2)->Update(1f / 60f);
                }
                VfxTimelineSnapshot vfxTimelineSnapshot6 = ReadTimelineSnapshot(num);
                bool flag6 = vfxTimelineSnapshot6.Valid && vfxTimelineSnapshot6.ElapsedFrames == frame;
                steps.Add($"写法d 暂停态下写帧(0x74)={frame}{((num2 != IntPtr.Zero) ? "+Update(1/60f)" : "（无可信 VfxObject*，跳过 Update）")} → 读回={(vfxTimelineSnapshot6.Valid ? vfxTimelineSnapshot6.ElapsedFrames.ToString(CultureInfo.InvariantCulture) : "读失败")}（{(flag6 ? "保持" : "被引擎改写")}）");
                if (flag6)
                {
                    wrote = true;
                    acceptedStep = 4;
                    written = vfxTimelineSnapshot6;
                }
            }
        }
        catch (Exception ex4)
        {
            steps.Add("写法d 置暂停态后写帧=异常 " + ex4.GetType().Name + ": " + ex4.Message);
        }
        return new FreezeAttemptResult(wrote, acceptedStep, written);
    }

    private bool TryPauseInstance(IWorldObject obj)
    {
        if (!(obj is StaticVfxObject staticVfxObject))
        {
            if (obj is ActorVfxObject actorVfxObject)
            {
                actorVfxObject.Pause();
                return true;
            }
            return false;
        }
        staticVfxObject.Pause();
        return true;
    }

    private bool TrySetSpeedZero(IWorldObject obj)
    {
        if (!(obj is StaticVfxObject staticVfxObject))
        {
            if (obj is ActorVfxObject actorVfxObject)
            {
                actorVfxObject.SetSpeed(0f);
                return true;
            }
            return false;
        }
        staticVfxObject.SetSpeed(0f);
        return true;
    }

    private void RestorePlayback(IWorldObject obj)
    {
        if (!(obj is StaticVfxObject staticVfxObject))
        {
            if (obj is ActorVfxObject actorVfxObject)
            {
                actorVfxObject.Resume();
            }
        }
        else
        {
            staticVfxObject.SetSpeed(1f);
            staticVfxObject.Resume();
        }
    }

    private unsafe nint ResolveUpdateTarget(IWorldObject obj)
    {
        try
        {
            if (!(obj is StaticVfxObject staticVfxObject))
            {
                if (obj is ActorVfxObject { VfxDataPointer: var vfxDataPointer })
                {
                    if (vfxDataPointer == null)
                    {
                        return IntPtr.Zero;
                    }
                    global::Brio.Game.VFX.Intertop.VfxResourceInstance* vfxResourceInstance = vfxDataPointer->VfxResourceInstance;
                    if (vfxResourceInstance == null)
                    {
                        return IntPtr.Zero;
                    }
                    nint num = (nint)vfxResourceInstance;
                    int[] actorVfxObjectCandidateOffsets = ActorVfxObjectCandidateOffsets;
                    foreach (int num2 in actorVfxObjectCandidateOffsets)
                    {
                        if (ActorVfxObject.IsSafeReadablePtr((nint)((byte*)vfxDataPointer + num2)))
                        {
                            nint num3 = *(nint*)((byte*)vfxDataPointer + num2);
                            if (num3 != IntPtr.Zero && ActorVfxObject.IsSafeReadablePtr(num3) && ActorVfxObject.IsSafeReadablePtr(num3 + 672) && ((VFXObject*)num3)->VfxResourceInstance == (global::Brio.Game.VFX.Intertop.VfxResourceInstance*)num)
                            {
                                return num3;
                            }
                        }
                    }
                    return IntPtr.Zero;
                }
                return IntPtr.Zero;
            }
            return (staticVfxObject.IsValid && staticVfxObject.VFX != null) ? ((nint)staticVfxObject.VFX) : IntPtr.Zero;
        }
        catch (Exception exception)
        {
            Brio.Log.Error(exception, "解析 VfxObject 指针失败");
            return IntPtr.Zero;
        }
    }

    private async Task<Recording?> TryRecordFrozenTimelineAsync(IWorldObject obj, Bitmap? reference, Stopwatch watch, CancellationToken token)
    {
        Recording recording = new Recording
        {
            SpeedUpFactor = 1f
        };
        using Bitmap? smallReference = ((reference != null) ? VfxPreviewEncoder.ResizeForOutput(reference, DiffSampleSize) : null);
        bool flag = (recording.HasReference = smallReference != null);
        bool hasReference = flag;
        System.Drawing.Rectangle? roi = DetermineLoopRoi(reference);
        recording.LoopRegion = ((!roi.HasValue) ? "frame" : $"{roi.Value.Width}x{roi.Value.Height}");
        int roiAreaPx;
        if (roi.HasValue)
        {
            System.Drawing.Rectangle valueOrDefault = roi.GetValueOrDefault();
            roiAreaPx = valueOrDefault.Width * valueOrDefault.Height;
        }
        else
        {
            roiAreaPx = 0;
        }
        recording.RoiAreaPx = roiAreaPx;
        int num = CurrentCapMs();
        int val = Math.Max(MaxRecordFrames, MaxLifeRecordFrames);
        int maxFrames = Math.Max(8, Math.Min(val, (int)Math.Round((double)Math.Max(TargetFps, 18) * ((double)num / 1000.0))));
        int frameMs = (int)Math.Round(16.666666666666668);
        byte[]? firstSignature = null;
        double maxSignatureDistance = 0.0;
        int maxDistanceFrame = 0;
        int lastContentFrame = 0;
        bool sawContent = false;
        int sampleCounter = 0;
        Recording? result = null;
        try
        {
            int frame = 0;
            while (frame < maxFrames)
            {
                token.ThrowIfCancellationRequested();
                _freezeVerboseLog = frame < 2;
                if (!(await TryFreezeAtFrameAsync(obj, frame, token)))
                {
                    LogWarning($"[BrioVfx] 冻结时间轴采样：第 {frame} 帧冻结失败 → 本段放弃冻结通路 ({CurrentPath})");
                    DisposeRecordingFrames(recording);
                    result = null;
                }
                else
                {
                    Bitmap? bitmap = CaptureToMemory();
                    if (bitmap != null)
                    {
                        byte[] array = VfxFrameAnalysis.ComputeRegionSignature(bitmap, roi, LoopSignatureSize);
                        int count = recording.Frames.Count;
                        recording.Frames.Add(bitmap);
                        recording.DurationsMs.Add(Math.Clamp(frameMs, 10, 1000));
                        if (count == 0)
                        {
                            firstSignature = array;
                        }
                        else if (firstSignature != null)
                        {
                            double num2 = VfxFrameAnalysis.SignatureDistance(array, firstSignature);
                            if (num2 > maxSignatureDistance)
                            {
                                maxSignatureDistance = num2;
                                maxDistanceFrame = count;
                            }
                            bool flag3 = maxSignatureDistance >= (double)LoopMinChangeDistance;
                            bool flag4 = num2 <= Math.Max(LoopReturnDistance, maxSignatureDistance * (double)LoopReturnRatio);
                            if ((((count >= MinLoopFrames) & flag3) && count > maxDistanceFrame + 1) & flag4)
                            {
                                recording.LoopDetected = true;
                                recording.LoopDurationMs = recording.DurationsMs.Sum();
                                recording.PeakDistance = maxSignatureDistance;
                                break;
                            }
                        }
                        if (sampleCounter++ % Math.Max(1, SampleStride) == 0)
                        {
                            EnsureContentHistograms(recording, bitmap.Width, bitmap.Height);
                            VfxFrameAnalysis.SolidContentStats solidContentStats = VfxFrameAnalysis.AnalyzeSolidContent(bitmap, reference, ActiveTolerance, PresenceTolerance, SolidThresholdBias, recording.ColumnHits, recording.RowHits);
                            double num3 = solidContentStats.DiffShare * 100.0;
                            if (num3 > recording.NonBlankPct)
                            {
                                recording.NonBlankPct = num3;
                                recording.BestContentFrameIndex = count;
                            }
                            if (solidContentStats.SolidShare > recording.SolidShare)
                            {
                                recording.SolidShare = solidContentStats.SolidShare;
                                recording.SolidFillRatio = solidContentStats.SolidFillRatio;
                                recording.SolidThreshold = solidContentStats.Threshold;
                            }
                            if (hasReference && smallReference != null)
                            {
                                using Bitmap bitmap2 = VfxPreviewEncoder.ResizeForOutput(bitmap, DiffSampleSize);
                                var (num4, meanEnergy, _) = VfxFrameAnalysis.DiffMetrics(bitmap2, smallReference, null, ActiveTolerance, PresenceTolerance);
                                if (num4 > recording.MaxCoverage)
                                {
                                    recording.MaxCoverage = num4;
                                    recording.MeanEnergy = meanEnergy;
                                    recording.BestFrameIndex = count;
                                }
                                double num5 = 0.0;
                                System.Drawing.Rectangle? rectangle = MapRoiToSmall(roi, bitmap.Width, bitmap.Height, bitmap2.Width, bitmap2.Height);
                                if (rectangle.HasValue)
                                {
                                    System.Drawing.Rectangle valueOrDefault2 = rectangle.GetValueOrDefault();
                                    double item = VfxFrameAnalysis.DiffMetrics(bitmap2, smallReference, valueOrDefault2, ActiveTolerance, PresenceTolerance).Coverage;
                                    num5 = item;
                                    if (item > recording.MaxRoiCoverage)
                                    {
                                        recording.MaxRoiCoverage = item;
                                    }
                                }
                                if (num4 >= (double)MinCoverage * 0.25 || num5 >= (double)MinRoiCoverage || (ReferenceIsBlank && num3 >= (double)MinPresencePct * 100.0))
                                {
                                    lastContentFrame = count;
                                    sawContent = true;
                                }
                                else if (sawContent && count >= MinLoopFrames && count - lastContentFrame >= Math.Max(4, TargetFps / 2))
                                {
                                    TrimTrailingFrames(recording, lastContentFrame);
                                    recording.EndedByEmptiness = true;
                                    break;
                                }
                            }
                            else if (num3 >= (double)MinPresencePct * 100.0)
                            {
                                lastContentFrame = count;
                                sawContent = true;
                            }
                            else if (sawContent && count >= MinLoopFrames && count - lastContentFrame >= Math.Max(4, TargetFps / 2))
                            {
                                TrimTrailingFrames(recording, lastContentFrame);
                                recording.EndedByEmptiness = true;
                                break;
                            }
                        }
                        frame++;
                        continue;
                    }
                    if (_nullCaptureCount < 5)
                    {
                        _nullCaptureCount++;
                        LogWarning($"[BrioVfx] 截图返回空（PrintWindow 失败），本条录制中止（第{_nullCaptureCount}次）");
                    }
                    DisposeRecordingFrames(recording);
                    result = null;
                }
                goto IL_0a4a;
            }
        }
        finally
        {
            _freezeVerboseLog = false;
            try
            {
                await _framework.RunOnFrameworkThread(() =>
                {
                    RestorePlayback(obj);
                });
            }
            catch (Exception exception)
            {
                Brio.Log.Error(exception, "冻结采样结束后恢复播放状态失败");
            }
        }
        if (recording.Frames.Count == 0)
        {
            return null;
        }
        recording.RecordMs = watch.ElapsedMilliseconds;
        recording.PeakDistance = maxSignatureDistance;
        Log($"[BrioVfx] 冻结时间轴采样完成：{recording.Frames.Count} 帧（每帧 {frameMs}ms ≈ 引擎 1/60 秒步长），循环闭合={recording.LoopDetected} 自然结束={recording.EndedByEmptiness} 峰值偏差={recording.PeakDistance:F3} 用时={recording.RecordMs}ms ({CurrentPath})");
        return recording;
        IL_0a4a:
        return result;
    }

    public void StartFreezeTest()
    {
        if (_worldObjectService.CanCapture && !IsCapturingReference && !IsGenerating && !IsDistanceScanning && !FreezeTestRunning)
        {
            FreezeTestRunning = true;
            FreezeTestResult = "测试中…（详情见日志）";
            _ = RunFreezeTestAsync();
        }
    }

    private async Task RunFreezeTestAsync()
    {
        try
        {
            FreezeTestResult = await TestFreezeCaptureAsync();
        }
        catch (Exception ex)
        {
            FreezeTestResult = "测试异常：" + ex.GetType().Name + ": " + ex.Message;
            Brio.Log.Error(ex, "冻结抓帧测试失败");
        }
        finally
        {
            FreezeTestRunning = false;
        }
    }

    public async Task<string> TestFreezeCaptureAsync()
    {
        if (string.IsNullOrWhiteSpace(OutputDirectory))
        {
            return "失败：请先在「输入输出」页签填写输出文件夹";
        }
        string path;
        if (string.IsNullOrWhiteSpace(CurrentPath))
        {
            path = ((Paths.Count > 0) ? Paths[0] : string.Empty);
        }
        else
        {
            path = CurrentPath;
        }
        if (string.IsNullOrWhiteSpace(path))
        {
            return "失败：清单里没有路径（请先添加一条路径）";
        }
        _freezeVerboseLog = true;
        bool spawnedHere = false;
        IWorldObject? target = _liveVfx;
        Bitmap? shotRequested = null;
        Bitmap? shotZero = null;
        string result;
        try
        {
            try
            {
                if (target != null && target.IsValid)
                {
                    goto IL_0329;
                }
                Log("[BrioVfx] 冻结抓帧测试：当前没有存活特效，临时生成一个用于测试 (" + path + ")");
                await ThrottleSpawnAsync("冻结抓帧测试(临时生成)", CancellationToken.None);
                target = await _worldObjectService.SpawnStaticVfxAsync(path, allowActorRedirect: false);
                if (target is { IsValid: false }) _worldObjectService.Destroy(target);
                if (target == null || !target.IsValid)
                {
                    result = "失败：临时生成特效失败（" + path + "）";
                }
                else
                {
                    spawnedHere = true;
                    _liveVfx = target;
                    _vfxLifeWatch.Restart();
                    TrackSpawnedForCapture(target);
                    if (await WaitForVfxReadyAsync(target, CancellationToken.None))
                    {
                        goto IL_0329;
                    }
                    result = "失败：特效未就绪（" + path + "）";
                }
                goto end_IL_0109;
                IL_0329:
                int frame = Math.Max(0, FreezeTestFrame);
                bool froze = await TryFreezeAtFrameAsync(target, frame, CancellationToken.None);
                VfxTimelineSnapshot readBack = await _framework.RunOnFrameworkThread(() => ReadTimelineSnapshot(ResolveResourceInstance(target)));
                Stopwatch captureWatch = Stopwatch.StartNew();
                shotRequested = CaptureToMemory();
                captureWatch.Stop();
                await TryFreezeAtFrameAsync(target, 0, CancellationToken.None);
                shotZero = CaptureToMemory();
                double value = ((shotRequested == null) ? (-1.0) : (VfxFrameAnalysis.NonBlankFraction(shotRequested, Math.Max(2, ActiveTolerance)) * 100.0));
                double num = -1.0;
                if (shotRequested != null && shotZero != null)
                {
                    num = VfxFrameAnalysis.SignatureDistance(VfxFrameAnalysis.ComputeRegionSignature(shotZero, null, LoopSignatureSize), VfxFrameAnalysis.ComputeRegionSignature(shotRequested, null, LoopSignatureSize));
                }
                bool flag = SaveFreezeTestFrame(shotRequested, out string error);
                string value2;
                if (froze)
                {
                    value2 = ((readBack.Valid && readBack.ElapsedFrames == frame) ? "成功：引擎接受了写帧，且过一帧后仍停在指定帧" : ("部分成功：写帧被接受，但过一帧后读回=" + (readBack.Valid ? readBack.ElapsedFrames.ToString(CultureInfo.InvariantCulture) : "读失败") + "（引擎每帧仍在推进时间轴）"));
                }
                else
                {
                    value2 = "失败：没有任何一种「写帧」写法被引擎接受（失败在哪一步见状态行与日志的逐步诊断）";
                }
                string value3;
                if (num >= 0.0)
                {
                    value3 = ((num > 0.5) ? "帧0 与请求帧的画面签名不同 → 帧位置确实改变了画面" : "帧0 与请求帧的画面签名几乎相同 → 帧位置**没有**改变画面（这个偏移很可能不是引擎真正使用的时间轴字段）");
                }
                else
                {
                    value3 = "可见性对照未成立（其中一张抓帧为空）";
                }
                string value4 = $"请求帧={frame} 读回帧={(readBack.Valid ? readBack.ElapsedFrames.ToString(CultureInfo.InvariantCulture) : "读失败")} 抓帧耗时={captureWatch.ElapsedMilliseconds}ms 非黑占比={value:F3}% 签名差(帧0vs请求帧)={num:F2} 保存={(flag ? "vfx_debug/freeze_test.png" : error)}";
                Log($"[BrioVfx] 冻结抓帧测试: {value4} ({path})");
                Log($"[BrioVfx] 冻结抓帧测试结论: {value2}；{value3} ({path})");
                result = $"{value2}｜{value4}｜{value3}";
                end_IL_0109:;
            }
            catch (Exception ex)
            {
                Brio.Log.Error(ex, "冻结抓帧测试失败");
                result = "失败：" + ex.GetType().Name + ": " + ex.Message;
            }
        }
        finally
        {
            _freezeVerboseLog = false;
            shotZero?.Dispose();
            shotRequested?.Dispose();
            try
            {
                if (target != null)
                {
                    await _framework.RunOnFrameworkThread(() =>
                    {
                        RestorePlayback(target);
                    });
                }
            }
            catch (Exception exception)
            {
                Brio.Log.Error(exception, "冻结抓帧测试：恢复播放状态失败");
            }
            if (spawnedHere)
            {
                DestroyLiveVfx("冻结抓帧测试结束（临时对象）");
            }
        }
        return result;
    }

    private bool SaveFreezeTestFrame(Bitmap? frame, out string error)
    {
        error = string.Empty;
        if (frame == null)
        {
            error = "抓帧失败（截图返回空）";
            return false;
        }
        try
        {
            string text = Path.Combine(OutputDirectory, "vfx_debug");
            Directory.CreateDirectory(text);
            frame.Save(Path.Combine(text, "freeze_test.png"), ImageFormat.Png);
            return true;
        }
        catch (Exception ex)
        {
            error = "保存失败 " + ex.GetType().Name + ": " + ex.Message;
            Brio.Log.Error(ex, "保存冻结抓帧测试图失败");
            return false;
        }
    }

    private System.Drawing.Rectangle? DetermineLoopRoi(Bitmap? reference)
    {
        Bitmap? bitmap = CaptureToMemory();
        if (bitmap == null)
        {
            return null;
        }
        try
        {
            if (reference == null)
            {
                return CenterRoi(bitmap);
            }
            System.Drawing.Rectangle? rectangle = VfxFrameAnalysis.DiffBounds(bitmap, reference, ActiveTolerance, PresenceTolerance);
            if (!rectangle.HasValue)
            {
                return CenterRoi(bitmap);
            }
            System.Drawing.Rectangle value = rectangle.Value;
            int num = Math.Max(4, (int)((double)value.Width * 0.3));
            int num2 = Math.Max(4, (int)((double)value.Height * 0.3));
            System.Drawing.Rectangle rectangle2 = System.Drawing.Rectangle.FromLTRB(Math.Max(0, value.Left - num), Math.Max(0, value.Top - num2), Math.Min(bitmap.Width, value.Right + num), Math.Min(bitmap.Height, value.Bottom + num2));
            return (rectangle2.Width >= 8 && rectangle2.Height >= 8) ? rectangle2 : CenterRoi(bitmap);
        }
        finally
        {
            bitmap.Dispose();
        }
    }

    private static System.Drawing.Rectangle CenterRoi(Bitmap shot)
    {
        return System.Drawing.Rectangle.FromLTRB(shot.Width / 5, shot.Height / 5, shot.Width * 4 / 5, shot.Height * 4 / 5);
    }

    private static System.Drawing.Rectangle? MapRoiToSmall(System.Drawing.Rectangle? roi, int fullWidth, int fullHeight, int smallWidth, int smallHeight)
    {
        if (roi.HasValue)
        {
            System.Drawing.Rectangle valueOrDefault = roi.GetValueOrDefault();
            if (fullWidth > 0 && fullHeight > 0 && smallWidth > 0 && smallHeight > 0)
            {
                double num = (double)smallWidth / (double)fullWidth;
                double num2 = (double)smallHeight / (double)fullHeight;
                int num3 = Math.Clamp((int)Math.Floor((double)valueOrDefault.Left * num), 0, smallWidth - 1);
                int num4 = Math.Clamp((int)Math.Floor((double)valueOrDefault.Top * num2), 0, smallHeight - 1);
                int right = Math.Clamp((int)Math.Ceiling((double)valueOrDefault.Right * num), num3 + 1, smallWidth);
                int bottom = Math.Clamp((int)Math.Ceiling((double)valueOrDefault.Bottom * num2), num4 + 1, smallHeight);
                System.Drawing.Rectangle value = System.Drawing.Rectangle.FromLTRB(num3, num4, right, bottom);
                if (value.Width < 4 || value.Height < 4)
                {
                    return null;
                }
                return value;
            }
        }
        return null;
    }

    private async Task<Recording?> RecordSingleLoopAsync(IWorldObject obj, Bitmap? reference, CancellationToken token)
    {
        Stopwatch watch = Stopwatch.StartNew();
        Recording? recording = null;
        if (FreezeTimelineSampling)
        {
            recording = await TryRecordFrozenTimelineAsync(obj, reference, watch, token);
            if (recording == null && _freezeFallbackWarned.Add(CurrentPath))
            {
                LogWarning("[BrioVfx] 冻结时间轴采样不可用 → 本条自动回退为实时录制（本路径只警告这一次）：" + CurrentPath);
            }
        }
        if (recording == null)
        {
            recording = await RecordRealtimeLoopAsync(obj, reference, watch, token);
        }
        if (recording == null)
        {
            return null;
        }
        if (!recording.LoopDetected)
        {
            recording.LoopDurationMs = recording.DurationsMs.Sum();
            recording.TruncatedByCap = !recording.EndedByEmptiness;
        }
        recording.RecordMs = watch.ElapsedMilliseconds;
        if (recording.NonBlankPct <= 0.0)
        {
            try
            {
                int num = Math.Clamp(recording.BestFrameIndex, 0, recording.Frames.Count - 1);
                EnsureContentHistograms(recording, recording.Frames[num].Width, recording.Frames[num].Height);
                recording.NonBlankPct = VfxFrameAnalysis.NonBlankHistogram(recording.Frames[num], Math.Max(2, ActiveTolerance), 1, recording.ColumnHits, recording.RowHits).Fraction * 100.0;
                recording.BestContentFrameIndex = num;
            }
            catch (Exception exception)
            {
                Brio.Log.Error(exception, "统计画面内容占比失败");
            }
        }
        recording.ContentBounds = VfxFrameAnalysis.PercentileBounds(recording.ColumnHits, recording.RowHits, ContentBoundsTrimRatio);
        recording.LifeMs = (recording.EndedByEmptiness ? recording.DurationsMs.Take(Math.Min(recording.Frames.Count, recording.DurationsMs.Count)).Sum() : recording.LoopDurationMs);
        _pathLifeMs = recording.LifeMs;
        if (!recording.IsComparisonClip)
        {
            NoteMeasuredLife(recording.LifeMs, recording.EndedByEmptiness || recording.LoopDetected);
        }
        return recording;
    }

    private async Task<Recording?> RecordRealtimeLoopAsync(IWorldObject obj, Bitmap? reference, Stopwatch stopwatch, CancellationToken token)
    {
        Recording recording = new Recording();
        long previousCapture = 0L;
        int sampleCounter = 0;
        TimelineProbe timelineProbe = new TimelineProbe();
        using Bitmap? smallReference = ((reference != null) ? VfxPreviewEncoder.ResizeForOutput(reference, DiffSampleSize) : null);
        bool flag = (recording.HasReference = smallReference != null);
        bool hasReference = flag;
        System.Drawing.Rectangle? roi = DetermineLoopRoi(reference);
        recording.LoopRegion = ((!roi.HasValue) ? "frame" : $"{roi.Value.Width}x{roi.Value.Height}");
        int roiAreaPx;
        if (roi.HasValue)
        {
            System.Drawing.Rectangle valueOrDefault = roi.GetValueOrDefault();
            roiAreaPx = valueOrDefault.Width * valueOrDefault.Height;
        }
        else
        {
            roiAreaPx = 0;
        }
        recording.RoiAreaPx = roiAreaPx;
        byte[]? firstSignature = null;
        double maxSignatureDistance = 0.0;
        int maxDistanceFrame = 0;
        int lastContentFrame = 0;
        bool sawContent = false;
        int num = CurrentCapMs();
        double capSeconds = (double)num / 1000.0;
        int val = Math.Max(MaxRecordFrames, MaxLifeRecordFrames);
        int maxFrames = Math.Max(8, Math.Min(val, (int)Math.Round((double)Math.Max(TargetFps, 18) * capSeconds)));
        double minFrameIntervalMs = ((num > MaxLoopSeconds * 1000) ? (1000.0 / Math.Max(MinRecordFps, Math.Min(TargetFps, (double)MaxLifeRecordFrames * 1000.0 / (double)num))) : 0.0);
        long lastCaptureMs = 0L;
        int loopFloorMs = ((_pathLifeMs > 0) ? ((int)((double)_pathLifeMs * 0.85)) : 0);
        int accumulatedMs = 0;
        while (recording.Frames.Count < maxFrames)
        {
            token.ThrowIfCancellationRequested();
            if (stopwatch.Elapsed.TotalSeconds > capSeconds)
            {
                break;
            }
            if (minFrameIntervalMs > 0.0 && (double)(stopwatch.ElapsedMilliseconds - lastCaptureMs) < minFrameIntervalMs)
            {
                await WaitFrames(1, token);
                continue;
            }
            long elapsedMilliseconds = stopwatch.ElapsedMilliseconds;
            int value = (int)((previousCapture == 0L) ? (1000 / Math.Max(1, TargetFps)) : (elapsedMilliseconds - previousCapture));
            previousCapture = elapsedMilliseconds;
            lastCaptureMs = elapsedMilliseconds;
            Bitmap? bitmap = CaptureToMemory();
            if (bitmap == null)
            {
                if (_nullCaptureCount < 5)
                {
                    _nullCaptureCount++;
                    LogWarning($"[BrioVfx] 截图返回空（PrintWindow 失败），本条录制中止（第{_nullCaptureCount}次）");
                }
                break;
            }
            byte[] array = VfxFrameAnalysis.ComputeRegionSignature(bitmap, roi, LoopSignatureSize);
            int count = recording.Frames.Count;
            recording.Frames.Add(bitmap);
            recording.DurationsMs.Add(Math.Clamp(value, 10, 1000));
            accumulatedMs += Math.Clamp(value, 10, 1000);
            if (count == 0)
            {
                firstSignature = array;
            }
            else if (firstSignature != null)
            {
                double num2 = VfxFrameAnalysis.SignatureDistance(array, firstSignature);
                if (num2 > maxSignatureDistance)
                {
                    maxSignatureDistance = num2;
                    maxDistanceFrame = count;
                }
                bool flag3 = maxSignatureDistance >= (double)LoopMinChangeDistance;
                bool flag4 = num2 <= Math.Max(LoopReturnDistance, maxSignatureDistance * (double)LoopReturnRatio);
                if (((((count >= MinLoopFrames) & flag3) && count > maxDistanceFrame + 1) & flag4) && accumulatedMs >= loopFloorMs)
                {
                    recording.LoopDetected = true;
                    recording.LoopDurationMs = recording.DurationsMs.Sum();
                    recording.PeakDistance = maxSignatureDistance;
                    break;
                }
            }
            if (sampleCounter++ % Math.Max(1, SampleStride) == 0)
            {
                timelineProbe.Sample(ReadTimelineSnapshot(ResolveResourceInstance(obj)), stopwatch.ElapsedMilliseconds);
                EnsureContentHistograms(recording, bitmap.Width, bitmap.Height);
                VfxFrameAnalysis.SolidContentStats solidContentStats = VfxFrameAnalysis.AnalyzeSolidContent(bitmap, reference, ActiveTolerance, PresenceTolerance, SolidThresholdBias, recording.ColumnHits, recording.RowHits);
                double num3 = solidContentStats.DiffShare * 100.0;
                if (num3 > recording.NonBlankPct)
                {
                    recording.NonBlankPct = num3;
                    recording.BestContentFrameIndex = count;
                }
                if (solidContentStats.SolidShare > recording.SolidShare)
                {
                    recording.SolidShare = solidContentStats.SolidShare;
                    recording.SolidFillRatio = solidContentStats.SolidFillRatio;
                    recording.SolidThreshold = solidContentStats.Threshold;
                }
                if (hasReference && smallReference != null)
                {
                    using Bitmap bitmap2 = VfxPreviewEncoder.ResizeForOutput(bitmap, DiffSampleSize);
                    var (num4, meanEnergy, _) = VfxFrameAnalysis.DiffMetrics(bitmap2, smallReference, null, ActiveTolerance, PresenceTolerance);
                    if (num4 > recording.MaxCoverage)
                    {
                        recording.MaxCoverage = num4;
                        recording.MeanEnergy = meanEnergy;
                        recording.BestFrameIndex = count;
                    }
                    double num5 = 0.0;
                    System.Drawing.Rectangle? rectangle = MapRoiToSmall(roi, bitmap.Width, bitmap.Height, bitmap2.Width, bitmap2.Height);
                    if (rectangle.HasValue)
                    {
                        System.Drawing.Rectangle valueOrDefault2 = rectangle.GetValueOrDefault();
                        double item = VfxFrameAnalysis.DiffMetrics(bitmap2, smallReference, valueOrDefault2, ActiveTolerance, PresenceTolerance).Coverage;
                        num5 = item;
                        if (item > recording.MaxRoiCoverage)
                        {
                            recording.MaxRoiCoverage = item;
                        }
                    }
                    if (num4 >= (double)MinCoverage * 0.25 || num5 >= (double)MinRoiCoverage || (ReferenceIsBlank && num3 >= (double)MinPresencePct * 100.0))
                    {
                        lastContentFrame = count;
                        sawContent = true;
                    }
                    else if (sawContent && count >= MinLoopFrames && count - lastContentFrame >= Math.Max(4, TargetFps / 2))
                    {
                        TrimTrailingFrames(recording, lastContentFrame);
                        recording.EndedByEmptiness = true;
                        break;
                    }
                }
                else if (num3 >= (double)MinPresencePct * 100.0)
                {
                    lastContentFrame = count;
                    sawContent = true;
                }
                else if (sawContent && count >= MinLoopFrames && count - lastContentFrame >= Math.Max(4, TargetFps / 2))
                {
                    TrimTrailingFrames(recording, lastContentFrame);
                    recording.EndedByEmptiness = true;
                    break;
                }
            }
            await WaitFrames(1, token);
        }
        LogTimelineCalibration(timelineProbe);
        if (recording.Frames.Count == 0)
        {
            return null;
        }
        recording.PeakDistance = maxSignatureDistance;
        return recording;
    }

    private bool LoadVfxDurationTable()
    {
        _knownLifeMs.Clear();
        _knownLifeByFile.Clear();
        DurationTableIsExternalFile = false;
        string vfxDurationTablePath = VfxDurationTablePath;
        if (!string.IsNullOrWhiteSpace(vfxDurationTablePath))
        {
            try
            {
                if (!File.Exists(vfxDurationTablePath))
                {
                    LogWarning("[BrioVfx] 外部时长表不存在，改用内嵌时长表: " + vfxDurationTablePath);
                }
                else
                {
                    using StreamReader reader = new StreamReader(vfxDurationTablePath);
                    int num = ParseVfxDurationTable(reader);
                    if (num > 0)
                    {
                        DurationTableIsExternalFile = true;
                        Log($"[BrioVfx] 已载入时长表: {num} 条（外部文件 {vfxDurationTablePath}）");
                        return true;
                    }
                    LogWarning("[BrioVfx] 外部时长表没有可用数据，改用内嵌时长表: " + vfxDurationTablePath);
                }
            }
            catch (Exception exception)
            {
                Brio.Log.Error(exception, "载入外部时长表失败（改用内嵌表）: " + vfxDurationTablePath);
            }
            _knownLifeMs.Clear();
            _knownLifeByFile.Clear();
        }
        try
        {
            using Stream? stream = OpenEmbeddedDurationTableStream();
            if (stream == null)
            {
                LogWarning("[BrioVfx] 内嵌时长表资源不存在（Brio.Resources.Embedded.Data.avfx_durations.csv）→ 按实测寿命收紧录制上限（首条会录满上限）");
                return false;
            }
            using StreamReader reader2 = new StreamReader(stream);
            int num2 = ParseVfxDurationTable(reader2);
            if (num2 > 0)
            {
                Log($"[BrioVfx] 已载入时长表: {num2} 条（内嵌 {"Brio.Resources.Embedded.Data.avfx_durations.csv"}）");
                return true;
            }
            LogWarning("[BrioVfx] 内嵌时长表没有解析出任何条目 → 按实测寿命收紧录制上限（首条会录满上限）");
            return false;
        }
        catch (Exception exception2)
        {
            Brio.Log.Error(exception2, "载入内嵌时长表失败（继续采集）");
            return false;
        }
    }

    private int ParseVfxDurationTable(TextReader reader)
    {
        int num = 0;
        string? text;
        while ((text = reader.ReadLine()) != null)
        {
            if (string.IsNullOrWhiteSpace(text) || text.StartsWith("path", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            string[] array = text.Split(',');
            if (array.Length < 2 || !int.TryParse(array[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var result) || result <= 0)
            {
                continue;
            }
            string text2 = array[0].Trim().Replace('\\', '/').ToLowerInvariant();
            if (text2.Length != 0)
            {
                _knownLifeMs[text2] = result;
                int num2 = text2.LastIndexOf('/');
                if (num2 >= 0 && num2 + 1 < text2.Length)
                {
                    _knownLifeByFile[text2.Substring(num2 + 1)] = result;
                }
                num++;
            }
        }
        return num;
    }

    private static Stream? OpenEmbeddedDurationTableStream()
    {
        Assembly executingAssembly = Assembly.GetExecutingAssembly();
        Stream? manifestResourceStream = executingAssembly.GetManifestResourceStream("Brio.Resources.Embedded.Data.avfx_durations.csv");
        if (manifestResourceStream != null)
        {
            return manifestResourceStream;
        }
        string[] manifestResourceNames = executingAssembly.GetManifestResourceNames();
        foreach (string text in manifestResourceNames)
        {
            if (text.EndsWith("avfx_durations.csv", StringComparison.OrdinalIgnoreCase))
            {
                return executingAssembly.GetManifestResourceStream(text);
            }
        }
        return null;
    }

    private int KnownLifeMsOf(string path)
    {
        if (_knownLifeMs.Count == 0 || string.IsNullOrEmpty(path))
        {
            return 0;
        }
        string text = path.Replace('\\', '/').ToLowerInvariant();
        if (_knownLifeMs.TryGetValue(text, out var value))
        {
            return value;
        }
        int num = text.LastIndexOf('/');
        // Only an external list may deliberately use a name instead of the full path.
        if (!DurationTableIsExternalFile || num < 0 || !_knownLifeByFile.TryGetValue(text.Substring(num + 1), out var value2))
        {
            return 0;
        }
        return value2;
    }

    private int CapFromLife(int lifeMs)
    {
        int val = Math.Min((int)((float)lifeMs * (LifeCapMarginRatio - 1f)), LifeCapMaxMarginMs);
        return Math.Clamp(lifeMs + Math.Max(LifeCapPadMs, val), 1000, Math.Max(1000, MaxLifeCapSeconds * 1000));
    }

    private void PrimePathRecordCap(string path, bool useActor)
    {
        _pathCapMs = 0;
        _pathCapSource = string.Empty;
        _pathLifeMs = 0;
        if (!useActor)
        {
            int num = KnownLifeMsOf(path);
            if (num > 0)
            {
                _pathLifeMs = num;
                _pathCapMs = CapFromLife(num);
                _pathCapSource = $"时长表({num}ms)";
            }
        }
    }

    private void NoteMeasuredLife(int lifeMs, bool endedNaturally)
    {
        if ((lifeMs > 0) & endedNaturally)
        {
            int num = CapFromLife(lifeMs);
            if (_pathCapMs <= 0 || num < _pathCapMs)
            {
                _pathCapMs = num;
                _pathCapSource = $"实测({lifeMs}ms)";
            }
        }
    }

    private int CurrentCapMs()
    {
        if (_capOverrideMs <= 0)
        {
            if (_pathCapMs <= 0)
            {
                return Math.Max(1000, MaxLoopSeconds * 1000);
            }
            return _pathCapMs;
        }
        return _capOverrideMs;
    }

    private static void EnsureContentHistograms(Recording recording, int width, int height)
    {
        if (recording.ColumnHits == null || recording.ColumnHits.Length != width)
        {
            recording.ColumnHits = new long[Math.Max(1, width)];
        }
        if (recording.RowHits == null || recording.RowHits.Length != height)
        {
            recording.RowHits = new long[Math.Max(1, height)];
        }
    }

    private async Task TryReshootWithSlowMotionAsync(IWorldObject obj, Bitmap? reference, Recording recording, CancellationToken token)
    {
        if (FreezeTimelineSampling)
        {
            Log("[BrioVfx] 冻结时间轴采样已开启 → 跳过「放慢特效重录」（该通路的帧数由引擎帧号决定，不需要靠放慢补帧） (" + CurrentPath + ")");
            return;
        }
        int factor = Math.Clamp((int)Math.Ceiling((double)MinDesiredFrames / (double)Math.Max(1, recording.Frames.Count)), 2, Math.Max(2, MaxSlowMotionFactor));
        if (!(await _framework.RunOnFrameworkThread(() =>
        {
            if (obj is StaticVfxObject staticVfxObject)
            {
                staticVfxObject.SetSpeed(1f / (float)factor);
                return true;
            }
            if (obj is ActorVfxObject actorVfxObject)
            {
                actorVfxObject.SetSpeed(1f / (float)factor);
                return true;
            }
            return false;
        })))
        {
            return;
        }
        try
        {
            await WaitFrames(2, token);
            Recording? recording2 = await RecordSingleLoopAsync(obj, reference, token);
            if (recording2 == null || recording2.Frames.Count <= recording.Frames.Count || (!recording2.LoopDetected && !recording2.EndedByEmptiness))
            {
                if (recording2 == null)
                {
                    return;
                }
                foreach (Bitmap frame in recording2.Frames)
                {
                    frame.Dispose();
                }
                return;
            }
            foreach (Bitmap frame2 in recording.Frames)
            {
                frame2.Dispose();
            }
            recording.Frames.Clear();
            recording.DurationsMs.Clear();
            recording.Frames.AddRange(recording2.Frames);
            foreach (int durationsM in recording2.DurationsMs)
            {
                recording.DurationsMs.Add(Math.Clamp((int)Math.Round((double)durationsM / (double)factor), 10, 1000));
            }
            recording.SlowMotionFactor = factor;
            recording.LoopDetected = recording2.LoopDetected;
            recording.EndedByEmptiness = recording2.EndedByEmptiness;
            recording.TruncatedByCap = recording2.TruncatedByCap;
            recording.LoopDurationMs = recording2.DurationsMs.Sum();
            recording.MaxCoverage = ((recording2.MaxCoverage > 0.0) ? recording2.MaxCoverage : recording.MaxCoverage);
            recording.MeanEnergy = ((recording2.MeanEnergy > 0.0) ? recording2.MeanEnergy : recording.MeanEnergy);
            recording.MaxRoiCoverage = ((recording2.MaxRoiCoverage > 0.0) ? recording2.MaxRoiCoverage : recording.MaxRoiCoverage);
            recording.NonBlankPct = ((recording2.NonBlankPct > 0.0) ? recording2.NonBlankPct : recording.NonBlankPct);
            recording.BestFrameIndex = ((recording2.Frames.Count > 0) ? recording2.BestFrameIndex : recording.BestFrameIndex);
            recording.BestContentFrameIndex = ((recording2.Frames.Count > 0) ? recording2.BestContentFrameIndex : recording.BestContentFrameIndex);
            if (!string.IsNullOrEmpty(recording2.LoopRegion))
            {
                recording.LoopRegion = recording2.LoopRegion;
                recording.RoiAreaPx = recording2.RoiAreaPx;
            }
            System.Drawing.Rectangle? contentBounds = recording2.ContentBounds;
            if (contentBounds.HasValue)
            {
                System.Drawing.Rectangle valueOrDefault = contentBounds.GetValueOrDefault();
                recording.ContentBounds = valueOrDefault;
                recording.ColumnHits = recording2.ColumnHits;
                recording.RowHits = recording2.RowHits;
            }
        }
        finally
        {
            await _framework.RunOnFrameworkThread(() =>
            {
                if (!(obj is StaticVfxObject staticVfxObject))
                {
                    if (obj is ActorVfxObject actorVfxObject)
                    {
                        actorVfxObject.SetSpeed(1f);
                    }
                }
                else
                {
                    staticVfxObject.SetSpeed(1f);
                }
            });
        }
    }

    private void TrimTrailingFrames(Recording recording, int lastContentFrame)
    {
        int num = Math.Max(lastContentFrame + 1, Math.Min(MinLoopFrames, recording.Frames.Count));
        while (recording.Frames.Count > num)
        {
            List<Bitmap> frames = recording.Frames;
            frames[frames.Count - 1].Dispose();
            recording.Frames.RemoveAt(recording.Frames.Count - 1);
            recording.DurationsMs.RemoveAt(recording.DurationsMs.Count - 1);
        }
    }

    public string? ResolveFfmpegPath()
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(FfmpegPath))
            {
                if (File.Exists(FfmpegPath))
                {
                    return FfmpegPath;
                }
                if (Directory.Exists(FfmpegPath))
                {
                    string? text = Directory.EnumerateFiles(FfmpegPath, "ffmpeg.exe", SearchOption.AllDirectories).FirstOrDefault();
                    if (text != null)
                    {
                        return text;
                    }
                }
            }
            string[] array = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries);
            foreach (string text2 in array)
            {
                try
                {
                    string text3 = Path.Combine(text2.Trim(), "ffmpeg.exe");
                    if (File.Exists(text3))
                    {
                        return text3;
                    }
                }
                catch
                {
                }
            }
        }
        catch (Exception exception)
        {
            Brio.Log.Error(exception, "查找 ffmpeg 失败");
        }
        return null;
    }

    public static string DescribeNameMode(VfxOutputNameMode mode)
    {
        return mode switch
        {
            VfxOutputNameMode.FullPathWhenDuplicate => "重名时用完整路径（其余用基础名）",
            VfxOutputNameMode.FullPathAlways => "全部用完整路径",
            _ => "最短唯一（默认）",
        };
    }

    private static string FlattenPathName(string path)
    {
        string[] array = SplitSegments(path);
        if (array.Length == 0)
        {
            return "_";
        }
        array[^1] = Path.GetFileNameWithoutExtension(array[^1]);
        char[] invalidFileNameChars = Path.GetInvalidFileNameChars();
        List<string> list = new List<string>(array.Length);
        string[] array2 = array;
        for (int i = 0; i < array2.Length; i++)
        {
            string text = array2[i];
            char[] array3 = invalidFileNameChars;
            foreach (char oldChar in array3)
            {
                text = text.Replace(oldChar, '_');
            }
            list.Add(text);
        }
        string text2 = string.Join('~', list).TrimEnd(new char[2] { '.', ' ' });
        if (text2.Length != 0)
        {
            return text2;
        }
        return "_";
    }

    private static bool TrySplitFlattenedName(string name, string extension, out string path)
    {
        path = string.Empty;
        string[] array = name.Split('~');
        if (array.Length == 0)
        {
            return false;
        }
        string[] array2 = array;
        for (int i = 0; i < array2.Length; i++)
        {
            if (array2[i].Length == 0)
            {
                return false;
            }
        }
        array[^1] = array[^1] + extension;
        path = string.Join("/", array);
        return true;
    }

    private void VerifyFlattenRoundTrip(Dictionary<string, string> all)
    {
        int num = 0;
        int num2 = 0;
        List<string> list = new List<string>();
        foreach (KeyValuePair<string, string> item in all)
        {
            if (string.Equals(item.Value, StemOf(item.Key), StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            string extension = Path.GetExtension(item.Key);
            string text = item.Key.Replace('\\', '/');
            if (TrySplitFlattenedName(item.Value, extension, out string path) && string.Equals(path, text, StringComparison.OrdinalIgnoreCase))
            {
                num++;
                continue;
            }
            num2++;
            if (list.Count < 3)
            {
                list.Add(item.Value + " ⇏ " + text);
            }
        }
        if (num2 == 0)
        {
            Log($"[BrioVfx] 命名可逆性自检: {num} 条文件名全部可以还原成原路径 ✓（分隔符 '{'~'}' 未在数据中出现）");
        }
        else
        {
            LogWarning($"[BrioVfx] 命名可逆性自检: {num2}/{all.Count} 条无法由文件名还原（哈希兜底的条目属正常），样例: {string.Join(" | ", list)}");
        }
    }

    private void RecordContentSignature(string path, Recording recording)
    {
        try
        {
            if (recording.Frames.Count != 0)
            {
                Bitmap bitmap = recording.Frames[recording.Frames.Count / 2];
                if (bitmap != null)
                {
                    _contentSignatures[path] = VfxFrameAnalysis.ComputeAverageHash(bitmap);
                }
            }
        }
        catch
        {
        }
    }

    private void ExportSameContentReport()
    {
        if (_contentSignatures.Count < 2 || string.IsNullOrWhiteSpace(OutputDirectory))
        {
            return;
        }
        try
        {
            List<KeyValuePair<string, ulong>> list = _contentSignatures.Where((KeyValuePair<string, ulong> pair) => pair.Value == 0).OrderBy((KeyValuePair<string, ulong> pair) => pair.Key, StringComparer.OrdinalIgnoreCase).ToList();
            List<KeyValuePair<string, List<KeyValuePair<string, ulong>>>> list2 = (from @group in _contentSignatures.GroupBy((KeyValuePair<string, ulong> pair) => StemOf(pair.Key), StringComparer.OrdinalIgnoreCase)
                where @group.Count() > 1
                select new KeyValuePair<string, List<KeyValuePair<string, ulong>>>(@group.Key, @group.ToList()) into pair
                where IsSameOrNear(pair.Value)
                orderby pair.Value.Count descending
                select pair).ToList();
            int num = Enumerable.Count(list2, (KeyValuePair<string, List<KeyValuePair<string, ulong>>> pair) => pair.Value.Select((KeyValuePair<string, ulong> v) => v.Value).Distinct().Count() == 1);
            int value = list2.Count - num;
            Log($"[BrioVfx] 内容指纹自检: 输出 {_contentSignatures.Count} 条 / 全黑 {list.Count} 条 / 同基础名里『同图』{num} 组、『近似同图』{value} 组");
            if (list.Count == 0 && list2.Count == 0)
            {
                Log("[BrioVfx] 内容指纹自检: 没有发现『不同路径 → 同一张图』的情况 ✓");
                return;
            }
            List<string> list3 = new List<string>
            {
                "# 内容指纹自检（每条路径定稿画面的 16×16 灰度均值哈希，64 位）",
                "# 目的：回答『这些只有目录不同的路径，拍出来的画面到底是不是同一个东西』",
                "# 判读：",
                "#   · A 段『全黑』= 指纹为 0，整帧没有内容。不是命名问题，而是这些特效单独生成时缺上下文",
                "#     （常见于 chara/weapon、chara/monster 的绑定特效）→ 换生成方式或直接判为拍不出来。",
                "#   · B 段『同基础名』= 同一基础名下的多条路径，指纹完全相同（同图）或汉明距离 ≤ 6（近似同图）。",
                "#     同图基本可以断定画面一致；近似同图也可能是 16×16 抹平了细微差别，建议抽 2~3 条看原图。",
                $"# 生成时间: {DateTime.Now:yyyy-MM-dd HH:mm:ss}",
                $"# 输出条数: {_contentSignatures.Count}  全黑: {list.Count} 条  同基础名异常组: {list2.Count}（同图 {num} / 近似 {value}）",
                string.Empty
            };
            if (list.Count > 0)
            {
                list3.Add($"===== A. 全黑 / 无内容  共 {list.Count} 条 =====");
                foreach (KeyValuePair<string, ulong> item in list.Take(300))
                {
                    list3.Add("  " + item.Key + "  ->  " + OutputNameFor(item.Key));
                }
                if (list.Count > 300)
                {
                    list3.Add($"  ...（还有 {list.Count - 300} 条，见 vfx_metrics.csv 里 nonBlankPct=0 的行）");
                }
                list3.Add(string.Empty);
            }
            int num2 = 0;
            foreach (KeyValuePair<string, List<KeyValuePair<string, ulong>>> item2 in list2)
            {
                num2++;
                bool flag = item2.Value.Select((KeyValuePair<string, ulong> v) => v.Value).Distinct().Count() == 1;
                list3.Add($"===== B. 第 {num2} 组  基础名={item2.Key}  已拍 {item2.Value.Count} 条  {(flag ? "指纹完全相同（同图）" : "指纹接近（近似同图，最大汉明距离 ≤ 6）")} =====");
                foreach (KeyValuePair<string, ulong> item3 in item2.Value.OrderBy((KeyValuePair<string, ulong> p) => p.Key, StringComparer.OrdinalIgnoreCase))
                {
                    list3.Add($"  {item3.Key}  ->  {OutputNameFor(item3.Key)}   指纹 {item3.Value:x16}");
                }
                list3.Add(string.Empty);
            }
            File.WriteAllLines(Path.Combine(OutputDirectory, "vfx_same_content.txt"), list3, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            if (list.Count > 0)
            {
                LogWarning($"[BrioVfx] ⚠ {list.Count} 条路径渲染结果是全黑 —— 详见 vfx_same_content.txt A 段，这些不是重名问题");
            }
        }
        catch (Exception exception)
        {
            Brio.Log.Error(exception, "导出内容指纹自检失败");
        }
    }

    private static bool IsSameOrNear(List<KeyValuePair<string, ulong>> group)
    {
        if (group.Count < 2)
        {
            return false;
        }
        ulong value = group[0].Value;
        bool flag = true;
        foreach (KeyValuePair<string, ulong> item in group)
        {
            if (item.Value != value)
            {
                flag = false;
            }
        }
        if (flag)
        {
            return true;
        }
        for (int i = 0; i < group.Count; i++)
        {
            for (int j = i + 1; j < group.Count; j++)
            {
                if (VfxFrameAnalysis.HammingDistance(group[i].Value, group[j].Value) > 6)
                {
                    return false;
                }
            }
        }
        return true;
    }

    private static string StemOf(string path)
    {
        string fileNameWithoutExtension = Path.GetFileNameWithoutExtension(path.Split('/', '\\').Last());
        if (!string.IsNullOrEmpty(fileNameWithoutExtension))
        {
            return fileNameWithoutExtension;
        }
        return "_";
    }

    private static string[] SplitSegments(string path)
    {
        return path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
    }

    private static string PathHash8(string path)
    {
        ulong num = 14695981039346656037uL;
        string text = path.Replace('\\', '/').ToLowerInvariant();
        foreach (char c in text)
        {
            num ^= c;
            num *= 1099511628211L;
        }
        return (num & 0xFFFFFFFFu).ToString("x8");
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
                Log($"[BrioVfx] 命名基准清单: {outputNameListFile}（补充 {num} 条，合计 {list.Count} 条）");
            }
            catch (Exception exception)
            {
                Brio.Log.Error(exception, "读取命名基准清单失败，退回本次加载的路径: " + outputNameListFile);
            }
        }
        else
        {
            LogWarning("[BrioVfx] 命名基准清单不存在，唯一性只按本次加载的 " + list.Count + " 条算（分批跑可能重名）: " + outputNameListFile);
        }
        return list;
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
        Dictionary<string, string> dictionary = new Dictionary<string, string>(list.Count, StringComparer.OrdinalIgnoreCase);
        Dictionary<string, List<string>> dictionary2 = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (string item in list)
        {
            string key = StemOf(item);
            if (!dictionary2.TryGetValue(key, out var value))
            {
                value = (dictionary2[key] = new List<string>());
            }
            value.Add(item);
        }
        HashSet<string> hashSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "reference", "vfx_debug" };
        if (OutputNameMode == VfxOutputNameMode.FullPathAlways)
        {
            AssignFullPathNames(dictionary2, hashSet, dictionary, onlyDuplicates: false);
        }
        else
        {
            foreach (KeyValuePair<string, List<string>> item2 in dictionary2)
            {
                if (item2.Value.Count == 1)
                {
                    hashSet.Add(item2.Key);
                    dictionary[item2.Value[0]] = item2.Key;
                }
            }
            if (OutputNameMode == VfxOutputNameMode.FullPathWhenDuplicate)
            {
                AssignFullPathNames(dictionary2, hashSet, dictionary, onlyDuplicates: true);
            }
            else
            {
                AssignShortestUniqueNames(dictionary2, hashSet, dictionary);
            }
        }
        if (OutputNameMode != VfxOutputNameMode.ShortestUnique)
        {
            VerifyFlattenRoundTrip(dictionary);
        }
        HashSet<string> hashSet2 = new HashSet<string>(Paths, StringComparer.OrdinalIgnoreCase);
        foreach (KeyValuePair<string, string> item3 in dictionary)
        {
            if (hashSet2.Contains(item3.Key))
            {
                _outputNameMap[item3.Key] = item3.Value;
                if (!string.Equals(item3.Value, StemOf(item3.Key), StringComparison.OrdinalIgnoreCase))
                {
                    _nameDisambiguatedCount++;
                }
            }
        }
        int num = _outputNameMap.Values.Distinct(StringComparer.OrdinalIgnoreCase).Count();
        Log($"[BrioVfx] 输出命名表（{DescribeNameMode(OutputNameMode)}）: 本轮 {Paths.Count} 条 / 命名基准 {list.Count} 条 / 文件名 {num} 个 / 非基础名 {_nameDisambiguatedCount} 条");
        if (num != _outputNameMap.Count)
        {
            Brio.Log.Error($"[BrioVfx] 输出文件名仍有重复（{_outputNameMap.Count} 条路径只有 {num} 个名字），继续拍会互相覆盖");
        }
    }

    private void AssignFullPathNames(Dictionary<string, List<string>> groups, HashSet<string> used, Dictionary<string, string> all, bool onlyDuplicates)
    {
        foreach (KeyValuePair<string, List<string>> item in groups.OrderBy((KeyValuePair<string, List<string>> g) => g.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (onlyDuplicates && item.Value.Count <= 1)
            {
                continue;
            }
            foreach (string item2 in item.Value.OrderBy((string p) => p, StringComparer.OrdinalIgnoreCase))
            {
                string text = FlattenPathName(item2);
                if (used.Add(text))
                {
                    all[item2] = text;
                    continue;
                }
                string text2 = text + "~" + PathHash8(item2);
                string text3 = text2;
                int num = 2;
                while (!used.Add(text3))
                {
                    text3 = text2 + "~" + num++;
                }
                all[item2] = text3;
                Brio.Log.Error($"[BrioVfx] 完整路径展开后撞名（已改用哈希后缀）: {item2} → {text3}；说明存在另一条路径展开成 {text}，请把这条日志发给作者");
            }
        }
    }

    private static void AssignShortestUniqueNames(Dictionary<string, List<string>> groups, HashSet<string> used, Dictionary<string, string> all)
    {
        foreach (KeyValuePair<string, List<string>> item in groups.OrderBy((KeyValuePair<string, List<string>> g) => g.Key, StringComparer.OrdinalIgnoreCase))
        {
            List<string> value = item.Value;
            if (value.Count <= 1)
            {
                continue;
            }
            List<int> positions = DistinguishingPositions(value);
            List<string> list = value.OrderBy((string p) => p, StringComparer.OrdinalIgnoreCase).ToList();
            bool flag = false;
            for (int num = 1; num <= 8; num++)
            {
                if (flag)
                {
                    break;
                }
                List<string> list2 = new List<string>(list.Count);
                foreach (string item2 in list)
                {
                    list2.Add(NameAtDepth(item2, item.Key, positions, num));
                }
                if (list2.Distinct(StringComparer.OrdinalIgnoreCase).Count() == list2.Count && !list2.Any(used.Contains))
                {
                    for (int num2 = 0; num2 < list2.Count; num2++)
                    {
                        used.Add(list2[num2]);
                        all[list[num2]] = list2[num2];
                    }
                    flag = true;
                }
            }
            if (flag)
            {
                continue;
            }
            foreach (string item3 in list)
            {
                string text = item.Key + "__" + PathHash8(item3);
                string text2 = text;
                int num3 = 2;
                while (!used.Add(text2))
                {
                    text2 = text + "_" + num3++;
                }
                all[item3] = text2;
            }
        }
    }

    private static List<int> DistinguishingPositions(List<string> group)
    {
        List<int> list = new List<int>();
        List<string[]> list2 = group.Select(SplitSegments).ToList();
        int num = 0;
        foreach (string[] item in list2)
        {
            num = Math.Max(num, item.Length - 1);
        }
        for (int i = 1; i <= Math.Min(8, num); i++)
        {
            string? b = AtTail(list2[0], i);
            for (int j = 1; j < list2.Count; j++)
            {
                if (!string.Equals(AtTail(list2[j], i), b, StringComparison.OrdinalIgnoreCase))
                {
                    list.Add(i);
                    break;
                }
            }
        }
        return list;
    }

    private static string? AtTail(string[] segments, int distance)
    {
        int num = segments.Length - 1 - distance;
        if (num < 0 || num >= segments.Length)
        {
            return null;
        }
        return segments[num];
    }

    private static string NameAtDepth(string path, string stem, List<int> positions, int depth)
    {
        string[] segments = SplitSegments(path);
        List<string> list = new List<string>(positions.Count + 1);
        for (int num = positions.Count - 1; num >= 0; num--)
        {
            int num2 = positions[num];
            if (num2 <= depth)
            {
                string? text = AtTail(segments, num2);
                if (text != null)
                {
                    list.Add(text);
                }
            }
        }
        list.Add(stem);
        return string.Join("_", list);
    }

    private string OutputNameFor(string path)
    {
        if (_outputNameMap.TryGetValue(path, out string? value) && !string.IsNullOrEmpty(value))
        {
            return value;
        }
        value = StemOf(path) + "__" + PathHash8(path);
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
                $"# 生成时间: {DateTime.Now:yyyy-MM-dd HH:mm:ss}",
                $"# 数量: {_outputNameMap.Count}（其中 {_nameDisambiguatedCount} 条因重名加长）",
                string.Empty
            };
            foreach (KeyValuePair<string, string> item in _outputNameMap.OrderBy((KeyValuePair<string, string> p) => p.Key, StringComparer.OrdinalIgnoreCase))
            {
                list.Add(item.Key + "\t" + item.Value);
            }
            File.WriteAllLines(Path.Combine(OutputDirectory, "vfx_names.txt"), list, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
        catch (Exception exception)
        {
            Brio.Log.Error(exception, "导出输出文件名对照表失败");
        }
    }

    private bool SaveRecording(string path, Recording recording, bool useActor, int angleIndex)
    {
        try
        {
            string text = OutputNameFor(path);
            string outputPath = Path.Combine(OutputDirectory, text + "." + (UseMp4Output ? "mp4" : "webp"));
            string? encoder = VfxPreviewEncoder.ResolveEncoder(EncoderPath);
            System.Drawing.Rectangle? rectangle = ComputeOutputCrop(recording);
            RecordContentSignature(path, recording);
            if (UseMp4Output)
            {
                string? ffmpeg = ResolveFfmpegPath();
                if (ffmpeg == null)
                {
                    LogWarning("[BrioVfx] 找不到 ffmpeg，无法输出 MP4（配置路径：" + FfmpegPath + "）");
                    AddEncoderFailPath(path);
                    AddMetric(path, useActor, angleIndex, recording, "mp4:no-ffmpeg");
                    return false;
                }
                FlushPendingEncode();
                List<Bitmap> framesMp4 = recording.Frames;
                List<int> durationsMp4 = new List<int>(recording.DurationsMs);
                string outputPathMp4 = outputPath;
                System.Drawing.Rectangle? cropMp4 = rectangle;
                int sizeMp4 = OutputSize;
                int cqMp4 = Mp4Quality;
                bool useActorMp4 = useActor;
                int angleMp4 = angleIndex;
                Recording recordingMp4 = recording;
                _pendingEncodes.Add(Task.Run(() =>
                {
                    try
                    {
                        Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
                    }
                    catch
                    {
                    }
                    try
                    {
                        Stopwatch stopwatch = Stopwatch.StartNew();
                        bool flag = VfxPreviewEncoder.TryEncodeMp4(ffmpeg, framesMp4, durationsMp4, outputPathMp4, sizeMp4, cropMp4, cqMp4, out string? error, out long bytes, out string? encoderUsed);
                        recordingMp4.EncodeMs = stopwatch.ElapsedMilliseconds;
                        if (!flag)
                        {
                            Brio.Log.Error("编码 MP4 失败: " + path + " -> " + error);
                            LogWarning($"[BrioVfx] 编码 MP4 失败 {path} -> {error}（已按 HEVC/NVENC → H.264/NVENC → libx264 顺序试过）");
                            AddEncoderFailPath(path);
                            AddMetric(path, useActorMp4, angleMp4, recordingMp4, "mp4-error");
                        }
                        else
                        {
                            string value = encoderUsed switch
                            {
                                "hevc_nvenc" => "HEVC",
                                "h264_nvenc" => "H264/NVENC",
                                "libx264" => "H264/CPU",
                                _ => "未知",
                            };
                            AddMetric(path, useActorMp4, angleMp4, recordingMp4, bytes.ToString(CultureInfo.InvariantCulture), encoderUsed ?? string.Empty);
                            Log($"[BrioVfx] 编码完成(MP4/{value}) {path} 编码器={encoderUsed} 帧数={framesMp4.Count} 体积={bytes} 用时={recordingMp4.EncodeMs}ms");
                        }
                    }
                    catch (Exception ex)
                    {
                        Brio.Log.Error(ex, "后台 MP4 编码异常: " + path);
                        LogWarning("[BrioVfx] 后台 MP4 编码异常 " + path + ": " + ex.Message);
                        AddEncoderFailPath(path);
                        AddMetric(path, useActorMp4, angleMp4, recordingMp4, "mp4-exception");
                    }
                    finally
                    {
                        foreach (Bitmap item in framesMp4)
                        {
                            try
                            {
                                item.Dispose();
                            }
                            catch
                            {
                            }
                        }
                        framesMp4.Clear();
                    }
                }));
                return true;
            }
            if (encoder == null)
            {
                string directory = Path.Combine(OutputDirectory, text);
                int num = VfxPreviewEncoder.SaveFramesAsPng(recording.Frames, directory, OutputSize, rectangle);
                AddEncoderFailPath(path);
                AddMetric(path, useActor, angleIndex, recording, $"png:{num}", "png");
                return num > 0;
            }
            FlushPendingEncode();
            List<Bitmap> frames = recording.Frames;
            List<int> durations = new List<int>(recording.DurationsMs);
            float quality = WebpQuality;
            bool lossless = WebpLossless;
            int outputSize = OutputSize;
            int method = WebpMethod;
            bool useActorLocal = useActor;
            int angleIndexLocal = angleIndex;
            System.Drawing.Rectangle? cropLocal = rectangle;
            Recording recordingLocal = recording;
            _pendingEncodes.Add(Task.Run(() =>
            {
                try
                {
                    Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
                }
                catch
                {
                }
                try
                {
                    Stopwatch stopwatch = Stopwatch.StartNew();
                    bool flag = VfxPreviewEncoder.TryEncodeAnimatedWebp(encoder, frames, durations, outputPath, quality, lossless, outputSize, out string error, out long outputBytes, method, cropLocal);
                    recordingLocal.EncodeMs = stopwatch.ElapsedMilliseconds;
                    if (!flag)
                    {
                        Brio.Log.Error("编码动画 WebP 失败: " + path + " -> " + error);
                        LogWarning("[BrioVfx] 编码失败 " + path + " -> " + error);
                        AddEncoderFailPath(path);
                    }
                    else
                    {
                        AddMetric(path, useActorLocal, angleIndexLocal, recordingLocal, outputBytes.ToString(CultureInfo.InvariantCulture), "img2webp");
                        BulkVfxCaptureCapability bulkVfxCaptureCapability = this;
                        DefaultInterpolatedStringHandler defaultInterpolatedStringHandler = new DefaultInterpolatedStringHandler(33, 5);
                        defaultInterpolatedStringHandler.AppendLiteral("[BrioVfx] 编码完成 ");
                        defaultInterpolatedStringHandler.AppendFormatted(path);
                        defaultInterpolatedStringHandler.AppendLiteral(" 帧数=");
                        defaultInterpolatedStringHandler.AppendFormatted(frames.Count);
                        defaultInterpolatedStringHandler.AppendLiteral(" 体积=");
                        defaultInterpolatedStringHandler.AppendFormatted(outputBytes);
                        defaultInterpolatedStringHandler.AppendLiteral(" 用时=");
                        defaultInterpolatedStringHandler.AppendFormatted(recordingLocal.EncodeMs);
                        defaultInterpolatedStringHandler.AppendLiteral("ms 裁切=");
                        string value;
                        if (cropLocal.HasValue)
                        {
                            System.Drawing.Rectangle valueOrDefault = cropLocal.GetValueOrDefault();
                            value = $"{valueOrDefault.Width}@{valueOrDefault.Left},{valueOrDefault.Top}";
                        }
                        else
                        {
                            value = "整帧";
                        }
                        defaultInterpolatedStringHandler.AppendFormatted(value);
                        bulkVfxCaptureCapability.Log(defaultInterpolatedStringHandler.ToStringAndClear());
                    }
                }
                catch (Exception ex)
                {
                    Brio.Log.Error(ex, "后台编码异常: " + path);
                    LogWarning("[BrioVfx] 后台编码异常 " + path + ": " + ex.Message);
                    AddEncoderFailPath(path);
                    AddMetric(path, useActorLocal, angleIndexLocal, recordingLocal, "error");
                }
                finally
                {
                    foreach (Bitmap item2 in frames)
                    {
                        try
                        {
                            item2.Dispose();
                        }
                        catch
                        {
                        }
                    }
                    frames.Clear();
                }
            }));
            return true;
        }
        catch (Exception exception)
        {
            Brio.Log.Error(exception, "保存动态预览失败: " + path);
            return false;
        }
    }

    private System.Drawing.Rectangle? ComputeOutputCrop(Recording recording)
    {
        if (NormalizeOutputComposition)
        {
            System.Drawing.Rectangle? contentBounds = recording.ContentBounds;
            if (contentBounds.HasValue)
            {
                System.Drawing.Rectangle valueOrDefault = contentBounds.GetValueOrDefault();
                if (recording.Frames.Count != 0)
                {
                    Bitmap bitmap = recording.Frames[0];
                    System.Drawing.Rectangle? result = VfxPreviewEncoder.ComputeCompositionCrop(bitmap.Width, bitmap.Height, valueOrDefault, CompositionTargetShare, MinCompositionCropSize);
                    if (result.HasValue)
                    {
                        System.Drawing.Rectangle valueOrDefault2 = result.GetValueOrDefault();
                        float num = ((Math.Max(valueOrDefault2.Width, valueOrDefault2.Height) > 0) ? ((float)Math.Max(valueOrDefault.Width, valueOrDefault.Height) / (float)Math.Max(valueOrDefault2.Width, valueOrDefault2.Height)) : 0f);
                        Log($"[BrioVfx] 输出构图裁切: 内容 {valueOrDefault.Width}x{valueOrDefault.Height}@{valueOrDefault.Left},{valueOrDefault.Top} → 裁切 {valueOrDefault2.Width}@{valueOrDefault2.Left},{valueOrDefault2.Top}（内容占输出 {num * 100f:F0}%）");
                    }
                    else
                    {
                        Log($"[BrioVfx] 输出构图裁切: 内容 {valueOrDefault.Width}x{valueOrDefault.Height} 已不小于画面，放弃裁切（应由引擎重缩放解决）");
                    }
                    return result;
                }
            }
        }
        return null;
    }

    private void FlushPendingEncode(int timeoutMs = 120)
    {
        _pendingEncodes.RemoveAll((Task t) => t.IsCompleted);
        if (_pendingEncodes.Count < Math.Max(1, MaxConcurrentEncodes))
        {
            return;
        }
        Task task = _pendingEncodes[0];
        try
        {
            if (task.Wait(timeoutMs))
            {
                _pendingEncodes.Remove(task);
                return;
            }
            LogWarning($"[BrioVfx] 已有 {Enumerable.Count(_pendingEncodes, (Task t) => !t.IsCompleted)} 条编码在跑且最老的还没完，放行以免卡住游戏；收尾时会等它们结束");
        }
        catch (Exception exception)
        {
            Brio.Log.Error(exception, "后台编码任务失败");
            _pendingEncodes.Remove(task);
        }
    }

    public double EstimateEncodeSeconds()
    {
        double num = EstimateAverageFramesPerPath();
        int num2 = Math.Max(1, MaxConcurrentEncodes);
        if (UseMp4Output)
        {
            return num * 12.0 / 1000.0 / (double)num2;
        }
        double num3 = WebpMethod switch
        {
            0 => 21.0,
            1 => 23.0,
            2 => 27.0,
            3 => 38.0,
            4 => 52.0,
            5 => 120.0,
            _ => 500.0,
        };
        if (WebpQuality >= 98f)
        {
            num3 *= 1.3;
        }
        if (WebpLossless)
        {
            num3 = Math.Max(num3, 120.0 + (double)WebpMethod * 40.0);
        }
        return num * num3 / 1000.0 / (double)num2;
    }

    private double EstimateAverageCapMs()
    {
        List<string> paths = Paths;
        if (paths.Count == 0)
        {
            return Math.Max(1000, MaxLoopSeconds * 1000);
        }
        double num = 0.0;
        int num2 = 0;
        foreach (string item in paths)
        {
            int num3 = KnownLifeMsOf(item);
            // End of emission is not end of playback. Use it for planning only.
            if (num3 == 0 && !DurationTableIsExternalFile)
                num3 = global::Brio.Resources.Extra.AvfxTimeline.Estimate(item);
            num += (double)((num3 > 0) ? CapFromLife(num3) : Math.Max(1000, MaxLoopSeconds * 1000));
            if (++num2 >= 5000)
            {
                break;
            }
        }
        if (num2 <= 0)
        {
            return Math.Max(1000, MaxLoopSeconds * 1000);
        }
        return num / (double)num2;
    }

    private double EstimateAverageFramesPerPath()
    {
        double num = EstimateAverageCapMs();
        double num2 = num / 1000.0;
        double num3 = num * 0.8;
        double val = Math.Min(Math.Max(MaxRecordFrames, MaxLifeRecordFrames), (double)Math.Max(TargetFps, 18) * num2);
        double val2 = num3 / 1000.0 * 18.0;
        return Math.Max(8.0, Math.Min(val, val2));
    }

    public (double Record, double Overhead, double Encode) EstimatePerPathCost()
    {
        double num = EstimateAverageCapMs();
        int num2 = Math.Max(1, RecordingsPerPath);
        double val = (FastCompareRecordings ? Math.Max(200.0, (double)MinCompareFrames * 1000.0 / Math.Max(1.0, EstimatedCaptureFps)) : double.MaxValue);
        return (Record: Math.Min(num * 0.8, val) / 1000.0 * (double)num2 + num * 0.8 / 1000.0 + (double)num2 * 0.45, Overhead: 1.6 + (double)(num2 - 1) * 0.3, Encode: EstimateEncodeSeconds());
    }

    private async Task<(IWorldObject? Restarted, bool OldConsumed)> TryRestartVfxAsync(IWorldObject current, CancellationToken token)
    {
        try
        {
            ActorVfxObject? actorVfx = current as ActorVfxObject;
            if (actorVfx != null)
            {
                await ThrottleSpawnAsync("重播(角色特效)", token);
                await _framework.RunOnFrameworkThread(() =>
                {
                    actorVfx.Reload();
                });
                await WaitFrames(2, token);
                if (!actorVfx.IsValid)
                {
                    Log("[BrioVfx] 角色特效重新生成后无效");
                    return (Restarted: null, OldConsumed: false);
                }
                return (Restarted: (await WaitForVfxReadyAsync(actorVfx, token)) ? actorVfx : null, OldConsumed: false);
            }
            StaticVfxObject? staticVfx = current as StaticVfxObject;
            if (staticVfx == null)
            {
                return (Restarted: null, OldConsumed: false);
            }
            int maxAttempts = Math.Clamp(MaxReloadAttempts, 1, 10);
            int retryFrames = Math.Clamp(ReloadRetryFrames, 1, 10);
            Log($"[BrioVfx] 重新生成（就地重播）：Destroy + Reload，同一对象，不触碰实体；未就绪时最多试 {maxAttempts} 次（每次间隔 {retryFrames} 帧） ({CurrentPath})");
            bool notReady = false;
            StaticVfxObject.VfxReadyStatus lastStatus = StaticVfxObject.VfxReadyStatus.Ready;
            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                await ThrottleSpawnAsync($"就地重播 第 {attempt}/{maxAttempts} 次", token);
                bool ready = false;
                await _framework.RunOnFrameworkThread(() =>
                {
                    if (staticVfx.IsValid)
                    {
                        staticVfx.Destroy();
                    }
                    ready = staticVfx.Reload();
                    staticVfx.IsLooping = true;
                });
                lastStatus = staticVfx.LastReadyStatus;
                if (ready)
                {
                    notReady = false;
                    break;
                }
                notReady = true;
                if (attempt < maxAttempts)
                {
                    Log($"[BrioVfx] 重播{StaticVfxObject.DescribeReadyStatus(lastStatus)} → 等 {retryFrames} 帧后重试（第 {attempt + 1}/{maxAttempts} 次） ({CurrentPath})");
                    await WaitFrames(retryFrames, token);
                }
            }
            await WaitFrames(2, token);
            if (notReady)
            {
                LogWarning($"[BrioVfx] 重试{maxAttempts}次仍不就绪（{StaticVfxObject.DescribeReadyStatus(lastStatus)}） → 本段放弃重播，沿用当前实例继续拍 ({CurrentPath})");
                return (Restarted: staticVfx.IsValid ? staticVfx : null, OldConsumed: false);
            }
            if (!staticVfx.IsValid)
            {
                Log("[BrioVfx] 就地重播后特效无效");
                return (Restarted: null, OldConsumed: false);
            }
            return (Restarted: (await WaitForVfxReadyAsync(staticVfx, token)) ? staticVfx : null, OldConsumed: false);
        }
        catch (Exception exception)
        {
            Brio.Log.Error(exception, "重新生成特效失败");
            return (Restarted: null, OldConsumed: false);
        }
    }

    private async Task<(int AngleIndex, double Score, bool Found)> ProbeBestAngleAsync(CancellationToken token)
    {
        if (!AutoProbeAngles || MaxAngleProbes <= 0 || CameraAngles.Count == 0)
        {
            return (AngleIndex: -1, Score: 0.0, Found: false);
        }
        int probes = 0;
        int bestIndex = -1;
        double bestScore = 0.0;
        bool anyContent = false;
        Bitmap? reference = PathPrimaryReference();
        float deg = (float)Math.PI / 180f;
        double frontScore = await ProbeAsync(FindAngleIndex(0f, 0f), "正面水平");
        if (frontScore >= ProbeEarlyStopSolidShare)
        {
            Log($"[BrioVfx] 角度探测: 正面水平已经够清楚（评分 {frontScore:F4} ≥ {ProbeEarlyStopSolidShare:F2}），直接采用");
            return (AngleIndex: bestIndex, Score: bestScore, Found: true);
        }
        double num = await ProbeAsync(FindAngleIndex(180f * deg, 0f), "背面水平");
        if (!(frontScore > 0.0) || !(num > 0.0) || !((double)MathF.Max((float)frontScore, (float)num) >= (double)MathF.Min((float)frontScore, (float)num) * ProbeOrientationDecisiveRatio))
        {
            await ProbeAsync(FindAngleIndex(90f * deg, 0f), "左侧水平");
            await ProbeAsync(FindAngleIndex(270f * deg, 0f), "右侧水平");
        }
        else
        {
            Log($"[BrioVfx] 角度探测: 正/背差异已 ≥ {ProbeOrientationDecisiveRatio:F1} 倍，跳过左右两侧");
        }
        if (bestIndex >= 0)
        {
            float bestYaw = CameraAngles[bestIndex].X;
            await ProbeAsync(FindAngleIndex(bestYaw, -40f * deg), "最佳方向·低看-40°");
            await ProbeAsync(FindAngleIndex(bestYaw, 75f * deg), "最佳方向·俯视+75°");
        }
        string value = ((bestIndex >= 0) ? $"yaw={CameraAngles[bestIndex].X * 180f / (float)Math.PI:F0}° pitch={CameraAngles[bestIndex].Y * 180f / (float)Math.PI:F0}°" : "无");
        Log($"[BrioVfx] 角度探测完成: 共试拍 {probes} 次，最佳[{bestIndex}] {value} 评分 {bestScore:F4}{(anyContent ? string.Empty : "（全程没内容）")}");
        return (AngleIndex: bestIndex, Score: bestScore, Found: bestScore > 0.0);
        async Task<double> ProbeAsync(int index, string label)
        {
            if (index < 0 || index >= CameraAngles.Count || probes >= MaxAngleProbes)
            {
                return -1.0;
            }
            probes++;
            System.Numerics.Vector2 angle = CameraAngles[index];
            await _framework.RunOnFrameworkThread(() =>
            {
                VirtualCamera? currentCamera = _cameraManager.CurrentCamera;
                if (currentCamera != null && currentCamera.IsActiveCamera && !currentCamera.IsFreeCamera)
                {
                    currentCamera.Angle = angle;
                }
            });
            await WaitFrames(3, token);
            Bitmap? bitmap = CaptureToMemory();
            if (bitmap == null)
            {
                return -1.0;
            }
            try
            {
                Bitmap? bitmap3;
                if (HasReferenceImages && index < _referenceImages.Count)
                {
                    Bitmap? bitmap2 = _referenceImages[index];
                    if (bitmap2 != null)
                    {
                        bitmap3 = bitmap2;
                        goto IL_01e7;
                    }
                }
                bitmap3 = reference;
                goto IL_01e7;
                IL_01e7:
                Bitmap? reference2 = bitmap3;
                VfxFrameAnalysis.SolidContentStats solidContentStats = VfxFrameAnalysis.AnalyzeSolidContent(bitmap, reference2, ActiveTolerance, PresenceTolerance, SolidThresholdBias);
                double score = solidContentStats.Score;
                anyContent |= solidContentStats.HasContent;
                Log($"[BrioVfx] 角度试拍[{index}] {label}: 实体占画面 {solidContentStats.SolidShare * 100.0:F2}%、集中度 {solidContentStats.SolidFillRatio * 100.0:F0}%、评分 {score:F4}{(solidContentStats.Clipped ? "、贴边" : "")} ({CurrentPath})");
                if (score > bestScore)
                {
                    bestScore = score;
                    bestIndex = index;
                }
                return score;
            }
            finally
            {
                bitmap.Dispose();
            }
        }
    }

    private static float ContentShareOf(Recording recording)
    {
        System.Drawing.Rectangle? contentBounds = recording.ContentBounds;
        if (contentBounds.HasValue)
        {
            System.Drawing.Rectangle valueOrDefault = contentBounds.GetValueOrDefault();
            if (recording.Frames.Count != 0)
            {
                Bitmap bitmap = recording.Frames[0];
                int num = Math.Max(1, Math.Min(bitmap.Width, bitmap.Height));
                return (float)Math.Max(valueOrDefault.Width, valueOrDefault.Height) / (float)num;
            }
        }
        return 0f;
    }

    private float CompositionScoreOf(Recording recording)
    {
        if (recording.Frames.Count == 0 || recording.NonBlankPct <= 0.0)
        {
            return -1f;
        }
        float num = ContentShareOf(recording);
        if (num <= 0.0001f)
        {
            return -1f;
        }
        float num2 = Math.Clamp(CompositionTargetShare, 0.05f, 1f);
        float num3 = 1f - MathF.Min(1f, MathF.Abs(num - num2) / num2);
        System.Drawing.Rectangle? contentBounds = recording.ContentBounds;
        if (contentBounds.HasValue)
        {
            System.Drawing.Rectangle valueOrDefault = contentBounds.GetValueOrDefault();
            Bitmap bitmap = recording.Frames[0];
            if (bitmap != null)
            {
                int num4 = Math.Max(2, (int)((float)Math.Min(bitmap.Width, bitmap.Height) * 0.01f));
                if (valueOrDefault.Left <= num4 || valueOrDefault.Top <= num4 || valueOrDefault.Right >= bitmap.Width - num4 || valueOrDefault.Bottom >= bitmap.Height - num4)
                {
                    num3 *= 0.25f;
                }
            }
        }
        return num3;
    }

    private async Task ApplyCharacterTransparencyRuleAsync(bool useActor, string path, CancellationToken token)
    {
        try
        {
            (IGameObject? target, string description, string targetName) resolved = await _worldObjectService.ResolveActorVfxTargetAsync();
            var (character, _, _) = resolved;
            if (character == null)
            {
                LogWarning("[BrioVfx] 角色透明度规则: 拿不到角色对象（" + resolved.description + "）→ 本路径不动透明度 path=" + path);
                return;
            }
            string shown = string.Empty;
            ActorAppearanceCapability? capabilityToChange = null;
            bool wasHidden = true;
            await _framework.RunOnFrameworkThread(() =>
            {
                try
                {
                    if (Entity.EntityManager.TryGetEntity(new EntityId(character), out Entity? entity) && entity is ActorEntity actorEntity && actorEntity.TryGetCapability<ActorAppearanceCapability>(out var capability) && capability != null)
                    {
                        capabilityToChange = capability;
                        wasHidden = capability.IsHidden;
                    }
                    else
                    {
                        shown = "拿不到 ActorAppearanceCapability → 不动";
                    }
                }
                catch (Exception ex2)
                {
                    shown = "取能力异常（已忽略）: " + ex2.GetType().Name;
                }
            });
            if (capabilityToChange != null)
            {
                if (useActor)
                {
                    if (wasHidden)
                    {
                        await capabilityToChange.ToggleHide();
                        shown = $"角色特效 + 隐藏(1) → 已切换为显示；改后 IsHidden={capabilityToChange.IsHidden}";
                    }
                    else
                    {
                        shown = "角色特效 + 显示(0) → 不动";
                    }
                }
                else if (!wasHidden)
                {
                    await capabilityToChange.ToggleHide();
                    shown = $"非角色特效 + 显示(0) → 已切换为隐藏；改后 IsHidden={capabilityToChange.IsHidden}";
                }
                else
                {
                    shown = "非角色特效 + 隐藏(1) → 不动";
                }
            }
            await WaitFrames(3, token);
            Log($"[BrioVfx] 角色透明度规则: 类型={(useActor ? "角色特效" : "非角色特效")} 角色=「{resolved.targetName}」 决策={shown}（拍摄全程不再改动，下一条路径重新判断） path={path}");
        }
        catch (Exception ex)
        {
            LogWarning($"[BrioVfx] 角色透明度规则 异常（已忽略）: {ex.GetType().Name}: {ex.Message} path={path}");
        }
    }

    private float FinalScoreOf(Recording recording)
    {
        float num = CompositionScoreOf(recording);
        if (num < 0f)
        {
            return -1f;
        }
        float num2 = (float)(recording.SolidShare * (0.5 + 0.5 * Math.Clamp(recording.SolidFillRatio, 0.0, 1.0)));
        if (num2 <= 0f)
        {
            num2 = (float)(recording.NonBlankPct / 100.0) * 0.5f;
        }
        return num2 * num;
    }

    private async Task<float> MultiplyVfxScaleAsync(StaticVfxObject staticVfx, float factor)
    {
        return await _framework.RunOnFrameworkThread(() =>
        {
            Transform transform = staticVfx.GetTransform();
            float num = transform.Scale.X;
            if (num <= 0.0001f || !float.IsFinite(num))
            {
                num = 1f;
            }
            float num2 = Math.Clamp(num * factor, 0.01f, 500f);
            transform.Scale = new System.Numerics.Vector3(num2, num2, num2);
            staticVfx.SetTransform(transform);
            return num2 / num;
        });
    }

    private async Task<bool> SetVfxSpeedAsync(IWorldObject obj, float speed)
    {
        return await _framework.RunOnFrameworkThread(() =>
        {
            if (obj is StaticVfxObject staticVfxObject)
            {
                staticVfxObject.SetSpeed(speed);
                return true;
            }
            if (obj is ActorVfxObject actorVfxObject)
            {
                actorVfxObject.SetSpeed(speed);
                return true;
            }
            return false;
        });
    }

    private async Task SetCameraAngleAsync(System.Numerics.Vector2 angle, CancellationToken token)
    {
        await _framework.RunOnFrameworkThread(() =>
        {
            VirtualCamera? currentCamera = _cameraManager.CurrentCamera;
            if (currentCamera != null && currentCamera.IsActiveCamera && !currentCamera.IsFreeCamera)
            {
                currentCamera.Angle = angle;
            }
        });
        await WaitFrames(2, token);
    }

    private async Task EnsureFreshVfxAsync(CancellationToken token)
    {
        if (!RestartBeforeEachRecording || _liveVfx == null)
        {
            return;
        }
        if (!string.Equals(_restartsPathKey, CurrentPath, StringComparison.Ordinal))
        {
            _restartsPathKey = CurrentPath;
            _restartsThisPath = 0;
        }
        int num = ((_pathLifeMs > 0) ? _pathLifeMs : KnownLifeMsOf(CurrentPath));
        long elapsedMilliseconds = _vfxLifeWatch.ElapsedMilliseconds;
        double num2;
        if (num <= 0)
        {
            num2 = ((RestartLifeFraction <= 0f) ? 0.0 : ((double)Math.Max(200, ShortLifeRestartMs)));
        }
        else
        {
            num2 = (float)num * Math.Clamp(RestartLifeFraction, 0f, 1f);
        }
        if ((double)elapsedMilliseconds < num2)
        {
            return;
        }
        if (MaxRestartsPerPath > 0 && _restartsThisPath >= MaxRestartsPerPath)
        {
            Log($"[BrioVfx] 本路径重播次数已达应急上限 {MaxRestartsPerPath}，这一段沿用当前实例 ({CurrentPath})");
            return;
        }
        Log($"[BrioVfx] 录制前重新生成特效：本实例已跑 {elapsedMilliseconds}ms（寿命 {((num > 0) ? $"{num}ms" : "未知")}，超过阈值 {num2:F0}ms）→ 让这一段从特效「出生」开始录（本路径第 {_restartsThisPath + 1} 次重播{((MaxRestartsPerPath > 0) ? $"，应急上限 {MaxRestartsPerPath}" : "，不限制")}） ({CurrentPath})");
        _restartsThisPath++;
        var tuple = await TryRestartVfxAsync(_liveVfx, token);
        if (tuple.Item2)
        {
            _liveVfx = null;
        }
        if (tuple.Item1 != null)
        {
            (_liveVfx, _) = tuple;
            TrackSpawnedForCapture(tuple.Item1);
        }
        else if (tuple.Item2)
        {
            LogWarning("[BrioVfx] 重新生成失败且旧对象已销毁 → 这一段录不了 (" + CurrentPath + ")");
        }
        else
        {
            LogWarning("[BrioVfx] 重新生成失败，继续用原对象 (" + CurrentPath + ")");
        }
        _vfxLifeWatch.Restart();
    }

    private void DestroyLiveVfx(string reason)
    {
        var target = _liveVfx;
        _liveVfx = null;
        if (target == null || !_spawnedForCapture.Remove(target)) return;
        _worldObjectService.Destroy(target);
        Brio.Log.Verbose($"已释放本次拍摄的特效（{reason}）");
    }

    private void ReleaseCaptureObjects()
    {
        // Never clear the user's scene or adopt an existing effect with the same path.
        foreach (var obj in _spawnedForCapture.ToArray())
            _worldObjectService.Destroy(obj);
        _spawnedForCapture.Clear();
    }

    private void TrackSpawnedForCapture(IWorldObject obj)
    {
        if (!_spawnedForCapture.Contains(obj))
        {
            obj.IsEphemeral = true;
            _spawnedForCapture.Add(obj);
        }
    }

    private async Task<Recording?> RecordNormalSpeedClipAsync(Bitmap? reference, CancellationToken token)
    {
        await EnsureFreshVfxAsync(token);
        if (_liveVfx == null)
        {
            return null;
        }
        int previousOverride = _capOverrideMs;
        if (FinalRecordSeconds > 0)
        {
            _capOverrideMs = FinalRecordSeconds * 1000;
        }
        try
        {
            return await RecordSingleLoopAsync(_liveVfx, reference, token);
        }
        finally
        {
            _capOverrideMs = previousOverride;
        }
    }

    private async Task<Recording?> RecordComparisonClipAsync(IWorldObject obj, Bitmap? reference, CancellationToken token)
    {
        await EnsureFreshVfxAsync(token);
        obj = _liveVfx ?? obj;
        if (FreezeTimelineSampling)
        {
            Log("[BrioVfx] 比较片段：冻结时间轴采样已开启 → 不做加速比较，直接按引擎原始帧录制 (" + CurrentPath + ")");
            return await RecordSingleLoopAsync(obj, reference, token);
        }
        int life = ((_pathLifeMs > 0) ? _pathLifeMs : KnownLifeMsOf(CurrentPath));
        if (!FastCompareRecordings)
        {
            string value = ((life > 0) ? $"{life}ms" : "未知");
            Log($"[BrioVfx] 比较片段：寿命 {value}（加速比较已关闭）→ 正常速度录制 ({CurrentPath})");
            return await RecordSingleLoopAsync(obj, reference, token);
        }
        double num = Math.Max(1.0, EstimatedCaptureFps);
        int frameTarget = ((life >= FastSearchMinLifeMs) ? FastCompareFrames : MinCompareFrames);
        double windowMs = Math.Max(200.0, (double)frameTarget * 1000.0 / num);
        windowMs = Math.Min(windowMs, Math.Max(400.0, (double)MaxLifeCapSeconds * 1000.0 - 400.0));
        float speed = (float)Math.Clamp((double)life / windowMs, 1.0, Math.Max(1f, MaxFastCompareSpeed));
        bool flag = speed <= 1.05f;
        if (!flag)
        {
            flag = !(await SetVfxSpeedAsync(obj, speed));
        }
        if (flag)
        {
            Log($"[BrioVfx] 比较片段：寿命 {life}ms、目标窗口 {windowMs:F0}ms → 算出加速 {speed:F2}× （<=1.05 或引擎不接受）→ 正常速度录制 ({CurrentPath})");
            return await RecordSingleLoopAsync(obj, reference, token);
        }
        Log($"[BrioVfx] 比较片段：寿命 {life}ms ÷ 目标窗口 {windowMs:F0}ms（{frameTarget} 帧）→ **加速 {speed:F1}×** 录制 ({CurrentPath})");
        int previousOverride = _capOverrideMs;
        _capOverrideMs = (int)Math.Round(windowMs) + 400;
        Recording? result;
        try
        {
            await WaitFrames(2, token);
            Recording? recording = await RecordSingleLoopAsync(obj, reference, token);
            if (recording != null && recording.Frames.Count < Math.Max(4, MinScoreFrames))
            {
                LogWarning($"[BrioVfx] 加速 {speed:F1}× 只拿到 {recording.Frames.Count} 帧（低于保底 {MinScoreFrames} 帧）→ 改为不加速重录，保证分数可信 ({CurrentPath})");
                DisposeRecordingFrames(recording);
                _capOverrideMs = previousOverride;
                await SetVfxSpeedAsync(obj, 1f);
                await WaitFrames(2, token);
                result = await RecordSingleLoopAsync(obj, reference, token);
            }
            else if (recording != null && recording.NonBlankPct <= 0.0 && recording.Frames.Count >= Math.Max(4, MinScoreFrames))
            {
                LogWarning($"[BrioVfx] 重新生成+加速 {speed:F1}× 后画面全空 → 自动退回不加速重录一次 ({CurrentPath})");
                DisposeRecordingFrames(recording);
                _capOverrideMs = previousOverride;
                await SetVfxSpeedAsync(obj, 1f);
                await WaitFrames(2, token);
                Recording? recording2 = await RecordSingleLoopAsync(obj, reference, token);
                Log((recording2 == null) ? "[BrioVfx] 不加速重录：没有产出（对象可能已失效）" : ($"[BrioVfx] 不加速重录结果：帧数={recording2.Frames.Count} 非黑占比={recording2.NonBlankPct:F3}% → " + ((recording2.NonBlankPct > 0.0) ? "**能拍到 ⇒ 问题是加速导致的**（重新生成本身没问题）" : "**不加速也全空 ⇒ 问题是重新生成导致的**")));
                result = recording2;
            }
            else
            {
                if (recording != null)
                {
                    recording.SpeedUpFactor = speed;
                    for (int i = 0; i < recording.DurationsMs.Count; i++)
                    {
                        recording.DurationsMs[i] = Math.Clamp((int)Math.Round((float)recording.DurationsMs[i] * speed), 10, 60000);
                    }
                }
                result = recording;
            }
        }
        finally
        {
            _capOverrideMs = previousOverride;
            await SetVfxSpeedAsync(obj, 1f);
        }
        return result;
    }

    private async Task<Recording?> FinalizeWinnerAtNormalSpeedAsync(IWorldObject obj, Bitmap? reference, Recording winner, CancellationToken token)
    {
        if (!winner.IsComparisonClip)
        {
            return winner;
        }
        Log($"[BrioVfx] 定稿：按正常速度重录一条（比较片段是 {winner.SpeedUpFactor:F1}× 加速、{winner.Frames.Count} 帧） ({CurrentPath})");
        await SetVfxSpeedAsync(_liveVfx ?? obj, 1f);
        await WaitFrames(2, token);
        Recording? recording = await RecordNormalSpeedClipAsync(reference, token);
        if (recording == null || recording.Frames.Count == 0)
        {
            LogWarning($"[BrioVfx] 正常速度重录失败 → 退回用加速片段（播放速度已按 {winner.SpeedUpFactor:F1}× 还原） ({CurrentPath})");
            return winner;
        }
        if (recording.NonBlankPct <= 0.0 && winner.NonBlankPct > 0.0)
        {
            LogWarning("[BrioVfx] 正常速度重录没有内容（特效可能已经播完）→ 保留加速片段 (" + CurrentPath + ")");
            DisposeRecordingFrames(recording);
            return winner;
        }
        bool flag = winner.NonBlankPct > 0.0 && recording.NonBlankPct > winner.NonBlankPct * 1.6;
        Log($"[BrioVfx] 加速校验：比较片段({winner.SpeedUpFactor:F1}×) 非黑占比={winner.NonBlankPct:F3}% 实体={winner.SolidShare * 100.0:F2}% ｜ 定稿(正常速度) 非黑占比={recording.NonBlankPct:F3}% 实体={recording.SolidShare * 100.0:F2}%" + (flag ? " → ⚠ 比较片段明显更弱：可能是引擎没真正加速（只录到特效前一小段），也可能这段特效的高峰本来就在后半段" : " → 两者相当，加速应已生效"));
        DisposeRecordingFrames(winner);
        Log($"[BrioVfx] 定稿完成：正常速度 {recording.Frames.Count} 帧、实体占画面 {recording.SolidShare * 100.0:F2}%、用时 {recording.RecordMs}ms" + (recording.TruncatedByCap ? $"（已按 {MaxLifeCapSeconds} 秒上限截断）" : string.Empty) + " (" + CurrentPath + ")");
        return recording;
    }

    private async Task<(Recording? Best, float Score)> SearchVariantRecordingsAsync(IWorldObject obj, bool useActor, System.Numerics.Vector2 winningAngle, Bitmap? reference, Recording current, float currentScore, CancellationToken token)
    {
        float bestScale = 1f;
        float bestPanFactor = 1f;
        bool improved = false;
        if (!useActor && MaxScaleVariants > 0 && (_liveVfx ?? obj) is StaticVfxObject)
        {
            float limit = Math.Max(1f, VariantScaleTotalLimit);
            float applied = 1f;
            for (int i = 0; i < Math.Clamp(MaxScaleVariants, 0, 4); i++)
            {
                token.ThrowIfCancellationRequested();
                float factor = ((i % 2 == 0) ? (1f / Math.Max(1.01f, VariantScaleStep)) : Math.Max(1.01f, VariantScaleStep));
                if (applied * factor > limit || applied * factor < 1f / limit)
                {
                    Log($"[BrioVfx] 缩放变体已达累计上限（{applied:F2}×），停止继续缩放");
                    break;
                }
                if (!((_liveVfx ?? obj) is StaticVfxObject staticVfx))
                {
                    LogWarning("[BrioVfx] 重新生成后拿不到静态特效对象，停止缩放变体");
                    break;
                }
                float num = applied;
                applied = num * await MultiplyVfxScaleAsync(staticVfx, factor);
                await WaitFrames(2, token);
                await SetWinningAngleAsync();
                float num2 = await ScoreVariantAsync($"缩放{((factor < 1f) ? "缩小" : "放大")}{i + 1}({applied:F2}×)");
                if (num2 > currentScore)
                {
                    currentScore = num2;
                    bestScale = applied;
                    bestPanFactor = 1f;
                    improved = true;
                }
            }
            if (MathF.Abs(applied - 1f) > 0.001f && (_liveVfx ?? obj) is StaticVfxObject staticVfx2)
            {
                await MultiplyVfxScaleAsync(staticVfx2, 1f / applied);
                await WaitFrames(2, token);
            }
        }
        if (MaxPanVariants > 0 && _cameraPanOffset.LengthSquared() <= 0.0001f)
        {
            Log("[BrioVfx] 相机位置变体跳过：本路径没有为取景平移过相机（没有可比的第二个位置）");
        }
        if (MaxPanVariants > 0 && _cameraPanOffset.LengthSquared() > 0.0001f)
        {
            System.Numerics.Vector3 centred = _cameraPanOffset;
            (string Label, float Factor)[] positions = new (string, float)[2]
            {
                ("相机原始位置", 0f),
                ("越过中心", 2f)
            };
            int i = Math.Clamp(MaxPanVariants, 0, positions.Length);
            for (int j = 0; j < i; j++)
            {
                token.ThrowIfCancellationRequested();
                var (label, applied) = positions[j];
                await PanCameraByWorldYAsync(applied * centred.Y - _cameraPanOffset.Y);
                await SetWinningAngleAsync();
                float num3 = await ScoreVariantAsync(label);
                if (num3 > currentScore)
                {
                    currentScore = num3;
                    bestPanFactor = applied;
                    bestScale = 1f;
                    improved = true;
                }
            }
            await PanCameraByWorldYAsync(centred.Y - _cameraPanOffset.Y);
        }
        if (!improved)
        {
            return (Best: (await FinalizeWinnerAtNormalSpeedAsync(obj, reference, current, token)) ?? current, Score: currentScore);
        }
        Log($"[BrioVfx] 变体定稿：重新应用获胜配置（大小 {bestScale:F2}×、相机位置 {bestPanFactor:F1}×居中量）后按正常速度重录 ({CurrentPath})");
        if ((_liveVfx ?? obj) is StaticVfxObject staticVfx3 && MathF.Abs(bestScale - 1f) > 0.001f)
        {
            await MultiplyVfxScaleAsync(staticVfx3, bestScale);
            await WaitFrames(2, token);
        }
        if (_cameraPanOffset.LengthSquared() > 0.0001f && MathF.Abs(bestPanFactor - 1f) > 0.001f)
        {
            System.Numerics.Vector3 cameraPanOffset = _cameraPanOffset;
            await PanCameraByWorldYAsync(bestPanFactor * cameraPanOffset.Y - _cameraPanOffset.Y);
            await WaitFrames(2, token);
        }
        await SetWinningAngleAsync();
        Recording? recording = await RecordNormalSpeedClipAsync(reference, token);
        if (recording == null || recording.Frames.Count == 0)
        {
            LogWarning("[BrioVfx] 定稿重录失败 → 退回基线那一段 (" + CurrentPath + ")");
            return (Best: (await FinalizeWinnerAtNormalSpeedAsync(obj, reference, current, token)) ?? current, Score: currentScore);
        }
        float value = FinalScoreOf(recording);
        Log($"[BrioVfx] 定稿完成：正常速度 {recording.Frames.Count} 帧、实体占画面 {recording.SolidShare * 100.0:F2}%、评分 {value:F4}（比较阶段最高 {currentScore:F4}） ({CurrentPath})");
        return (Best: recording, Score: currentScore);
        async Task<float> ScoreVariantAsync(string value2)
        {
            Recording? recording2 = await RecordComparisonClipAsync(obj, reference, token);
            if (recording2 == null || recording2.Frames.Count == 0)
            {
                Log($"[BrioVfx] 变体[{value2}] 没有录到任何帧，跳过 ({CurrentPath})");
                return float.MinValue;
            }
            float num4 = FinalScoreOf(recording2);
            string value3 = (recording2.IsComparisonClip ? $"{recording2.SpeedUpFactor:F1}×加速" : "正常速度");
            Log($"[BrioVfx] 变体[{value2}] {value3} 帧数={recording2.Frames.Count} 用时={recording2.RecordMs}ms 实体占画面={recording2.SolidShare * 100.0:F2}% 集中度={recording2.SolidFillRatio * 100.0:F1}% 内容占画面={ContentShareOf(recording2) * 100f:F1}% 评分={num4:F4}（当前最高 {currentScore:F4}） ({CurrentPath})");
            DisposeRecordingFrames(recording2);
            return num4;
        }
        async Task SetWinningAngleAsync()
        {
            await SetCameraAngleAsync(winningAngle, token);
        }
    }

    private async Task<bool> CenterContentByCameraPanAsync(Bitmap? reference, CancellationToken token)
    {
        if (!CenterByCameraPan || reference == null)
        {
            return false;
        }
        if (!ReferenceIsBlank)
        {
            if (!_cameraPanSkippedWarned)
            {
                _cameraPanSkippedWarned = true;
                LogWarning("[BrioVfx] 对照组不是黑底：本轮跳过“相机平移居中”（平移会让参考帧失效，量出来的包围盒不可信）");
            }
            return false;
        }
        float moved = 0f;
        float? gain = null;
        for (int step = 0; step < Math.Clamp(MaxCameraPanSteps, 1, 6); step++)
        {
            token.ThrowIfCancellationRequested();
            ContentMeasurement contentMeasurement = MeasureContent(reference);
            if (!contentMeasurement.Found)
            {
                return moved != 0f;
            }
            float dyPixels = (float)contentMeasurement.Bbox.Top + (float)contentMeasurement.Bbox.Height * 0.5f - (float)contentMeasurement.FrameHeight * 0.5f;
            if (MathF.Abs(dyPixels) <= CameraPanTolerancePixels)
            {
                if (moved != 0f)
                {
                    Log($"[BrioVfx] 相机平移居中: 已居中（残留 {dyPixels:F0}px，累计平移 {moved:F2}）");
                }
                return moved != 0f;
            }
            if (!gain.HasValue)
            {
                float probe = ((_hasBaselineZoom && _baselineZoom > 0.01f) ? (_baselineZoom * 0.05f) : 0.5f);
                await PanCameraByWorldYAsync(probe);
                moved += probe;
                await WaitFrames(2, token);
                ContentMeasurement contentMeasurement2 = MeasureContent(reference);
                if (!contentMeasurement2.Found)
                {
                    return moved != 0f;
                }
                float num = (float)contentMeasurement2.Bbox.Top + (float)contentMeasurement2.Bbox.Height * 0.5f - (float)contentMeasurement2.FrameHeight * 0.5f;
                float num2 = (num - dyPixels) / probe;
                if (MathF.Abs(num2) < 0.01f)
                {
                    Log("[BrioVfx] 相机平移居中: 试探平移没能让内容在画面上移动（增益≈0），放弃平移并回退");
                    await PanCameraByWorldYAsync(0f - probe);
                    return false;
                }
                gain = num2;
                Log($"[BrioVfx] 相机平移居中: 自校准 gain={num2:F1} 像素/单位（内容中心偏移 {dyPixels:F0}px）");
                float correction = (0f - num) / num2;
                await PanCameraByWorldYAsync(correction);
                moved += correction;
                await WaitFrames(2, token);
            }
            else
            {
                float correction = (0f - dyPixels) / gain.Value;
                await PanCameraByWorldYAsync(correction);
                moved += correction;
                await WaitFrames(2, token);
            }
        }
        ContentMeasurement contentMeasurement3 = MeasureContent(reference);
        if (contentMeasurement3.Found)
        {
            float value = (float)contentMeasurement3.Bbox.Top + (float)contentMeasurement3.Bbox.Height * 0.5f - (float)contentMeasurement3.FrameHeight * 0.5f;
            Log($"[BrioVfx] 相机平移居中: 迭代结束，残留 {value:F0}px（累计平移 {moved:F2}）");
        }
        return moved != 0f;
    }

    private async Task PanCameraByWorldYAsync(float worldY)
    {
        if (MathF.Abs(worldY) < 0.0001f)
        {
            return;
        }
        _cameraPanOffset += new System.Numerics.Vector3(0f, worldY, 0f);
        System.Numerics.Vector3 pan = _cameraPanOffset;
        await _framework.RunOnFrameworkThread(() =>
        {
            VirtualCamera? currentCamera = _cameraManager.CurrentCamera;
            if (currentCamera != null && currentCamera.IsActiveCamera && !currentCamera.IsFreeCamera)
            {
                currentCamera.TargetOffset = _savedTargetOffset + pan;
            }
        });
        _cameraPannedForPath = true;
    }

    private static void DisposeRecordingFrames(Recording? recording)
    {
        if (recording == null)
        {
            return;
        }
        foreach (Bitmap frame in recording.Frames)
        {
            frame.Dispose();
        }
        recording.Frames.Clear();
    }

    private bool SaveAndDumpRecording(string path, Recording recording, bool useActor, int angleIndex, bool fitted, float score)
    {
        Bitmap? bitmap = null;
        string note = string.Empty;
        if (_debugSuccessDumpCount < MaxDebugDumpsForSuccess)
        {
            bitmap = CloneFrame(recording.Frames[PickDumpFrameIndex(recording)]);
            note = $"角度={angleIndex} 帧数={recording.Frames.Count} 整帧覆盖率={recording.MaxCoverage:F5} 区域覆盖率={recording.MaxRoiCoverage:F4} 区域={recording.LoopRegion} 非黑占比={recording.NonBlankPct:F3}% 内容占画面={ContentShareOf(recording) * 100f:F1}% 构图评分={score:F2} 取景={(fitted ? "成功" : "失败")} 对照组={(ReferenceIsBlank ? "纯黑" : "正常")}";
        }
        if (SaveRecording(path, recording, useActor, angleIndex))
        {
            DumpDebugFrame(path, bitmap, note, success: true);
            bitmap?.Dispose();
            return true;
        }
        bitmap?.Dispose();
        DisposeRecordingFrames(recording);
        return false;
    }

    private async Task<Recording?> TryReframeCompositionAsync(IWorldObject obj, bool useActor, float currentShare, CancellationToken token)
    {
        if (currentShare <= 0.0001f || !UseDiffBoundsFallback)
        {
            return null;
        }
        float target = Math.Clamp(CompositionTargetShare, 0.05f, 1f);
        float factor = Math.Clamp(target / currentShare, 0.1f, 10f);
        factor = ((factor > 1f) ? MathF.Min(factor, MaxScaleStepUp) : MathF.Max(factor, MaxScaleStepDown));
        try
        {
            if (useActor || obj is ActorVfxObject)
            {
                if (!AllowCameraDistanceChange)
                {
                    Log("[BrioVfx] 构图重缩放：角色特效且不允许改相机距离，跳过");
                    return null;
                }
                if (!(await _framework.RunOnFrameworkThread(() =>
                {
                    VirtualCamera? currentCamera = _cameraManager.CurrentCamera;
                    if (currentCamera == null || !currentCamera.IsActiveCamera || currentCamera.IsFreeCamera)
                    {
                        return false;
                    }
                    currentCamera.Zoom = Math.Clamp(currentCamera.Zoom / MathF.Max(0.05f, factor), ResolveActorMinCameraDistance(), ResolveActorMaxCameraDistance());
                    return true;
                })))
                {
                    return null;
                }
                _zoomChangedForPath = true;
                float previousZoom = await _framework.RunOnFrameworkThread(() => _cameraManager.CurrentCamera?.Zoom ?? 0f);
                Log($"[BrioVfx] 构图重缩放(角色特效): 相机距离 ×{1f / MathF.Max(0.05f, factor):F2}（内容占画面目标 {target * 100f:F0}%）");
                await WaitFrames(3, token);
                Recording? againActor = await RecordSingleLoopAsync(obj, null, token);
                if (againActor == null || againActor.Frames.Count == 0)
                {
                    float restore = previousZoom;
                    await _framework.RunOnFrameworkThread(() =>
                    {
                        VirtualCamera? currentCamera = _cameraManager.CurrentCamera;
                        if (currentCamera != null && currentCamera.IsActiveCamera && !currentCamera.IsFreeCamera && restore > 0.01f)
                        {
                            currentCamera.Zoom = restore;
                        }
                    });
                    await WaitFrames(2, token);
                    Log($"[BrioVfx] 构图重缩放(角色特效): 重录没有产出，已把相机距离改回 {restore:F2}");
                    return null;
                }
                if (SlowMotionWhenFewFrames && againActor.Frames.Count < MinDesiredFrames && (againActor.LoopDetected || againActor.EndedByEmptiness))
                {
                    await TryReshootWithSlowMotionAsync(obj, null, againActor, token);
                }
                return againActor;
            }
            StaticVfxObject? staticVfx = obj as StaticVfxObject;
            if (staticVfx != null)
            {
                Transform previous = await _framework.RunOnFrameworkThread(() => staticVfx.GetTransform());
                float value = await _framework.RunOnFrameworkThread(() =>
                {
                    Transform transform = staticVfx.GetTransform();
                    float num = transform.Scale.Length();
                    float num2 = ((num > 0.0001f) ? (num / MathF.Sqrt(3f)) : 1f);
                    if (!float.IsFinite(num2) || num2 <= 0.0001f)
                    {
                        num2 = 1f;
                    }
                    float num3 = Math.Clamp(num2 * factor, 0.005f, 500f);
                    transform.Scale = new System.Numerics.Vector3(num3, num3, num3);
                    staticVfx.SetTransform(transform);
                    return num3;
                });
                Log($"[BrioVfx] 构图重缩放: 缩放 ×{factor:F2} → {value:F3}（内容占画面目标 {target * 100f:F0}%）");
                await WaitFrames(3, token);
                Bitmap? referenceAfter = PathPrimaryReference();
                Recording? againActor = await RecordSingleLoopAsync(staticVfx, referenceAfter, token);
                if (againActor == null || againActor.Frames.Count == 0)
                {
                    await _framework.RunOnFrameworkThread(() =>
                    {
                        staticVfx.SetTransform(previous);
                    });
                    await WaitFrames(2, token);
                    Log($"[BrioVfx] 构图重缩放: 重录没有产出，已把缩放改回 {previous.Scale.Length() / MathF.Sqrt(3f):F3}");
                    return null;
                }
                if (SlowMotionWhenFewFrames && againActor.Frames.Count < MinDesiredFrames && (againActor.LoopDetected || againActor.EndedByEmptiness))
                {
                    await TryReshootWithSlowMotionAsync(staticVfx, referenceAfter, againActor, token);
                }
                return againActor;
            }
            LogWarning("[BrioVfx] 构图重缩放: 不支持的对象类型 " + obj.GetType().Name + "，跳过");
            return null;
        }
        catch (Exception exception)
        {
            Brio.Log.Error(exception, "构图重缩放失败");
            return null;
        }
    }

    private bool IsRecordingVisible(Recording recording)
    {
        if (recording.NonBlankPct <= 0.0)
        {
            return false;
        }
        if (recording.MaxCoverage >= (double)MinCoverage)
        {
            return true;
        }
        if (recording.RoiAreaPx >= MinRoiAreaPx && recording.MaxRoiCoverage >= (double)MinRoiCoverage)
        {
            return true;
        }
        if (ReferenceIsBlank)
        {
            return recording.NonBlankPct >= (double)MinPresencePct * 100.0;
        }
        return false;
    }

    private int PickDumpFrameIndex(Recording recording)
    {
        return Math.Clamp(ReferenceIsBlank ? recording.BestContentFrameIndex : recording.BestFrameIndex, 0, Math.Max(0, recording.Frames.Count - 1));
    }

    private static Bitmap? CloneFrame(Bitmap? frame)
    {
        if (frame == null)
        {
            return null;
        }
        try
        {
            return frame.Clone(new System.Drawing.Rectangle(0, 0, frame.Width, frame.Height), PixelFormat.Format32bppArgb);
        }
        catch
        {
            return null;
        }
    }

    private void DumpDebugFrame(string path, Bitmap? frame, string note, bool success)
    {
        if (frame == null || string.IsNullOrWhiteSpace(OutputDirectory))
        {
            return;
        }
        if (success)
        {
            if (_debugSuccessDumpCount >= MaxDebugDumpsForSuccess)
            {
                return;
            }
            _debugSuccessDumpCount++;
        }
        else
        {
            if (_debugDumpCount >= MaxDebugDumps)
            {
                return;
            }
            _debugDumpCount++;
        }
        try
        {
            string text = Path.Combine(OutputDirectory, "vfx_debug");
            Directory.CreateDirectory(text);
            string text2 = OutputNameFor(path);
            string text3 = (success ? "ok" : "fail");
            string text4 = text2 + "__" + text3 + ".png";
            string filename = Path.Combine(text, text4);
            frame.Save(filename, ImageFormat.Png);
            _debugLog.Add($"{DateTime.Now:HH:mm:ss.fff} [截图] {text4} ← {path} | {(success ? "成功样本" : "失败样本")} | {note}");
        }
        catch (Exception exception)
        {
            Brio.Log.Error(exception, "导出调试截图失败: " + path);
        }
    }

    private void AddMetric(string path, bool useActor, int angleIndex, Recording recording, string output, string encoder = "")
    {
        AddMetricRow(string.Join(',', new string[25]
        {
            path,
            useActor ? "actor" : "static",
            angleIndex.ToString(CultureInfo.InvariantCulture),
            (recording.HasReference ? recording.MaxCoverage : (-1.0)).ToString("F5", CultureInfo.InvariantCulture),
            (recording.HasReference ? recording.MeanEnergy : (-1.0)).ToString("F2", CultureInfo.InvariantCulture),
            output,
            recording.HasReference ? "1" : "0",
            recording.LoopDetected ? "1" : "0",
            recording.EndedByEmptiness ? "1" : "0",
            recording.TruncatedByCap ? "1" : "0",
            recording.Frames.Count.ToString(CultureInfo.InvariantCulture),
            recording.LoopDurationMs.ToString(CultureInfo.InvariantCulture),
            recording.SlowMotionFactor.ToString(CultureInfo.InvariantCulture),
            recording.LoopRegion,
            recording.PeakDistance.ToString("F3", CultureInfo.InvariantCulture),
            (recording.HasReference ? recording.MaxRoiCoverage : (-1.0)).ToString("F4", CultureInfo.InvariantCulture),
            recording.RoiAreaPx.ToString(CultureInfo.InvariantCulture),
            recording.NonBlankPct.ToString("F3", CultureInfo.InvariantCulture),
            ReferenceIsBlank ? "1" : "0",
            recording.RecordMs.ToString(CultureInfo.InvariantCulture),
            recording.EncodeMs.ToString(CultureInfo.InvariantCulture),
            recording.LifeMs.ToString(CultureInfo.InvariantCulture),
            CurrentCapMs().ToString(CultureInfo.InvariantCulture),
            recording.SpeedUpFactor.ToString("F2", CultureInfo.InvariantCulture),
            encoder
        }));
    }

    private Bitmap? PathPrimaryReference()
    {
        if (!PathReferenceAllowed || !HasReferenceImages || _referenceImages.Count == 0)
        {
            return null;
        }
        int index = Math.Clamp(_pathReferenceIndex, 0, _referenceImages.Count - 1);
        return _referenceImages[index];
    }

    private ReferenceSet SelectReferenceSetForPath(bool useActor, string path)
    {
        if (!useActor)
        {
            _pathReferenceName = (_refNoChar.Has ? _refNoChar.Label : "无");
            if (!_refNoChar.Has)
            {
                LogWarning("[BrioVfx] 参考帧选择: 类型=static 使用=无（无人物参考帧未采集）→ 跳过可见性判定（不失败）path=" + path);
            }
            return _refNoChar;
        }
        if (_refWithChar.Has)
        {
            _pathReferenceName = _refWithChar.Label;
            return _refWithChar;
        }
        if (_refNoChar.Has)
        {
            _pathReferenceName = _refNoChar.Label;
            LogWarning("[BrioVfx] 参考帧选择: 类型=actor 但「有人物参考帧」未采集 → 降级用无人物参考帧（建议先点「采集参考帧（有人物）」）path=" + path);
            return _refNoChar;
        }
        _pathReferenceName = "无";
        LogWarning("[BrioVfx] 参考帧选择: 类型=actor 使用=无（两套参考帧都没有）→ 跳过可见性判定（不失败）path=" + path);
        return _refNoChar;
    }

    private static string DescribeReferenceFrame(ReferenceSet set, int index)
    {
        if (set.Tag == "char")
        {
            float num = ((index >= 0 && index < set.Distances.Count) ? set.Distances[index] : 0f);
            return $"reference_char_d{index:D2}_{num.ToString("F2", CultureInfo.InvariantCulture)}.png";
        }
        return $"angle_{index:D2}.png";
    }

    private async Task<(int Index, bool DistanceMatched, float Zoom, float Band)> ResolveActorReferenceIndexAsync(string path)
    {
        float num = await _framework.RunOnFrameworkThread(() => _cameraManager.CurrentCamera?.Zoom ?? 0f);
        ReferenceSet refSet = _refSet;
        if (!refSet.Has || refSet.Images.Count <= 0)
        {
            return (Index: 0, DistanceMatched: false, Zoom: num, Band: 0f);
        }
        bool flag = TryMatchReferenceBand(refSet, num, out var index, out var band, out var delta);
        if (band > 0.0001f && !flag)
        {
            float num2 = Math.Clamp(ActorReferenceDistanceTolerance, 0.01f, 2f);
            Log($"[BrioVfx] actor 参考帧: 最近的距离档 {band:F2} 与实际相机距离 {num:F2} 相差 {delta / num * 100f:F1}%（允许 {num2 * 100f:F0}%）→ 本路径不拿参考帧做判定 path={path}");
        }
        return (Index: index, DistanceMatched: flag, Zoom: num, Band: band);
    }

    private bool TryMatchReferenceBand(ReferenceSet set, float zoom, out int index, out float band, out float delta)
    {
        index = 0;
        band = 0f;
        delta = float.MaxValue;
        float num = float.MaxValue;
        int count = set.Images.Count;
        for (int i = 0; i < count; i++)
        {
            float num2 = ((i < set.Distances.Count) ? set.Distances[i] : 0f);
            if (num2 > 0.0001f && zoom > 0.0001f)
            {
                float num3 = MathF.Abs(num2 - zoom);
                if (num3 < num)
                {
                    num = num3;
                    index = i;
                    band = num2;
                }
            }
        }
        delta = num;
        if (!(band > 0.0001f) || !(zoom > 0.0001f))
        {
            return false;
        }
        float num4 = Math.Clamp(ActorReferenceDistanceTolerance, 0.01f, 2f);
        return num / zoom <= num4;
    }

    private async Task TryMarkActorReferenceDistanceMatchedAsync(string path)
    {
        if (_pathReferenceDistanceMatched)
        {
            return;
        }
        ReferenceSet set = _refSet;
        if (!set.Has || set.Images.Count <= 0 || set.Distances.Count <= 0)
        {
            return;
        }
        try
        {
            float num = await _framework.RunOnFrameworkThread(() => _cameraManager.CurrentCamera?.Zoom ?? 0f);
            if (num > 0.0001f)
            {
                bool flag = TryMatchReferenceBand(set, num, out var index, out var band, out var delta);
                float num2 = Math.Clamp(ActorReferenceDistanceTolerance, 0.01f, 2f);
                Log($"[BrioVfx] actor 参考帧(等待出现之前): 相机距离={num:F2} 最近档=#{index}({band:F2}) 相差={delta:F2}（{delta / num * 100f:F1}%，允许 {num2 * 100f:F0}%）→ 距离吻合={(flag ? "是（这一档可以拿去做等待判定）" : "否")} path={path}");
                if (flag)
                {
                    _pathReferenceIndex = index;
                    _pathReferenceDistanceMatched = true;
                }
            }
        }
        catch (Exception exception)
        {
            Brio.Log.Error(exception, "actor 参考帧: 等待出现之前的距离档预判失败（忽略）");
        }
    }

    private static bool IsDistanceAlreadyCaptured(List<float> usedDistances, float distance)
    {
        foreach (float usedDistance in usedDistances)
        {
            if (MathF.Abs(usedDistance - distance) < 0.05f)
            {
                return true;
            }
        }
        return false;
    }

    public async Task CaptureReferenceImagesAsync()
    {
        if (!_worldObjectService.CanCapture || IsDistanceScanning || FreezeTestRunning || IsCapturingReference || IsGenerating)
        {
            return;
        }
        IsCapturingReference = true;
        _refSet = _refNoChar;
        UIManager.Instance.TemporarilyHideAllOpenWindows();
        try
        {
            await Task.Delay(1000);
            foreach (Bitmap? referenceImage in _referenceImages)
            {
                referenceImage?.Dispose();
            }
            _referenceImages.Clear();
            for (int i = 0; i < CameraAngles.Count; i++)
            {
                int index = i;
                await _framework.RunOnFrameworkThread(() =>
                {
                    VirtualCamera? currentCamera = _cameraManager.CurrentCamera;
                    if (currentCamera != null && currentCamera.IsActiveCamera && !currentCamera.IsFreeCamera)
                    {
                        currentCamera.Angle = CameraAngles[index];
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
                        bitmap.Save(Path.Combine(text, $"angle_{i:D2}.png"), ImageFormat.Png);
                        File.WriteAllText(Path.Combine(text, "camera_angles.txt"), BuildCameraAnglesStamp(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                    }
                    catch (Exception exception)
                    {
                        Brio.Log.Error(exception, $"保存参考帧失败: {i}");
                    }
                }
            }
            HasReferenceImages = _referenceImages.Count > 0 && _referenceImages[0] != null;
            AnalyzeReferences("采集");
        }
        catch (Exception exception2)
        {
            Brio.Log.Error(exception2, "采集参考帧失败");
        }
        finally
        {
            IsCapturingReference = false;
            UIManager.Instance.ReopenAllTemporarilyHiddenWindows();
        }
    }

    public async Task CaptureActorReferenceImagesAsync()
    {
        if (!_worldObjectService.CanCapture || IsDistanceScanning || FreezeTestRunning || IsCapturingReference || IsGenerating)
        {
            return;
        }
        IsCapturingReference = true;
        UIManager.Instance.TemporarilyHideAllOpenWindows();
        bool savedCamera = false;
        float savedZoom = 0f;
        System.Numerics.Vector2 savedAngle = default;
        try
        {
            try
            {
                await Task.Delay(1000);
                _refSet = _refWithChar;
                _refWithChar.DisposeAll();
                _refWithChar.Distances.Clear();
                _refWithChar.Report.Clear();
                _refWithChar.Has = false;
                var (flag, text, num) = await _framework.RunOnFrameworkThread(() => ((bool, string, int))DescribeLocalPlayerForReference());
                if (!flag)
                {
                    LogWarning("[BrioVfx] 采集参考帧（有人物）: 角色不在场 → 放弃本次采集（已有的参考帧不会被改动）" + text);
                    return;
                }
                Log("[BrioVfx] 采集参考帧（有人物）: 只读体检" + text + "（BrioVfx 不会改动可见性/选中，人物显示与否由你自己掌握）");
                if (num > 1)
                {
                    LogWarning($"[BrioVfx] 采集参考帧（有人物）: 画面里可能有 {num} 个可见角色（例如本地玩家 + GPose 演员）。 本轮**不会**替你改动任何可见性，建议你自行隐藏多余角色后重新采集。");
                }
                System.Numerics.Vector2 fixedAngle;
                (savedCamera, savedZoom, savedAngle, fixedAngle) = await _framework.RunOnFrameworkThread(() =>
                {
                    VirtualCamera? currentCamera = _cameraManager.CurrentCamera;
                    if (currentCamera == null || !currentCamera.IsActiveCamera || currentCamera.IsFreeCamera)
                    {
                        return ((bool, float, System.Numerics.Vector2, System.Numerics.Vector2))(false, 0f, default, default);
                    }
                    float zoom = currentCamera.Zoom;
                    System.Numerics.Vector2 angle = currentCamera.Angle;
                    return (true, zoom, angle, currentCamera.Angle);
                });
                if (!savedCamera)
                {
                    LogWarning("[BrioVfx] 采集参考帧（有人物）: 当前没有可用的游戏相机（未激活/自由相机）→ 放弃本次采集");
                    return;
                }
                ActorVfxCapturedAngle = fixedAngle;
                Log($"[BrioVfx] 参考帧角度: 记录当前相机角度={DescribeCameraAngle(fixedAngle)} 来源=采集时相机 弧度=({fixedAngle.X:F4}, {fixedAngle.Y:F4}) path=(采集参考帧)");
                PersistActorReferenceCamera();
                await WaitFrames(3);
                List<float> ladder = BuildActorReferenceDistanceLadder();
                Log($"[BrioVfx] 采集参考帧（有人物）: 采集时角度={DescribeCameraAngle(fixedAngle)} **只遍历相机距离** 档位=[{DescribeDistanceLadder(ladder)}] 共 {ladder.Count} 档（固定 6 档，一份用户决定）= 落盘 reference_char/{_refWithChar.FilePrefix}_d00..d{ladder.Count - 1:D2}_*.png 判定阈值={ActorReferenceMinNonBlankPct:F1}% 每档只拍 1 次（不做缩短重试）");
                LogPivotVersusActorLog();
                double bestPct = 0.0;
                List<float> usedDistances = new List<float>();
                for (int i = 0; i < ladder.Count; i++)
                {
                    int index = i;
                    float band = ladder[i];
                    float num2 = band;
                    Bitmap? bitmap = null;
                    float acceptedDistance = band;
                    double acceptedPct = 0.0;
                    int maxAttempts = 1;
                    for (int attempt = 0; attempt < maxAttempts; attempt++)
                    {
                        float applyDistance = num2;
                        await _framework.RunOnFrameworkThread(() =>
                        {
                            VirtualCamera? currentCamera = _cameraManager.CurrentCamera;
                            if (currentCamera != null && currentCamera.IsActiveCamera && !currentCamera.IsFreeCamera)
                            {
                                currentCamera.Angle = fixedAngle;
                                currentCamera.Zoom = applyDistance;
                            }
                        });
                        await WaitFrames(Math.Max(1, ActorReferenceSettleFrames));
                        Bitmap? bitmap2 = CaptureToMemory();
                        if (bitmap2 == null)
                        {
                            LogWarning($"[BrioVfx] 采集参考帧（有人物）: 第 {index} 档（距离 {applyDistance:F2}）截图失败 → 该档留空");
                            break;
                        }
                        double num3 = MeasureActorReferenceNonBlankPct(bitmap2);
                        bool flag2 = num3 >= ActorReferenceMinNonBlankPct;
                        float num4 = Math.Clamp(applyDistance * Math.Clamp(ActorReferenceShrinkFactor, 0.2f, 0.95f), ResolveActorMinCameraDistance(), ResolveActorMaxCameraDistance());
                        bool flag3 = num4 < applyDistance - 0.005f;
                        bool flag4 = IsDistanceAlreadyCaptured(usedDistances, num4);
                        string value = "不重试（固定 6 档：一档一张）";
                        Log($"[BrioVfx] 采集参考帧（有人物）: 第{index}档 档位表值={band:F2} 实际下发距离={applyDistance:F2}（下限 {ResolveActorMinCameraDistance():F2}/上限 {ResolveActorMaxCameraDistance():F2}） nonBlankPct={num3:F3}% 判定={(flag2 ? "合格" : "太小")}{((attempt > 0) ? $"（第{attempt}次缩短重试，档位原距离={band:F2}）" : string.Empty)} {value} 已拍档位=[{string.Join("/", usedDistances.Select((float d) => d.ToString("F2", CultureInfo.InvariantCulture)))}]");
                        if ((flag2 || attempt + 1 >= maxAttempts || !flag3) | flag4)
                        {
                            bitmap = bitmap2;
                            acceptedDistance = applyDistance;
                            acceptedPct = num3;
                            if (!flag2)
                            {
                                string value2 = "固定 6 档：不做缩短重试（缩短后的距离不在那 6 档里，会破坏参考帧档位与拍摄档位的一一对应）";
                                LogWarning($"[BrioVfx] 采集参考帧（有人物）: 第 {index} 档 距离={applyDistance:F2} nonBlankPct={num3:F3}% 未达到 {ActorReferenceMinNonBlankPct:F1}% → 保留这张（{value2}）");
                            }
                            break;
                        }
                        bitmap2.Dispose();
                        num2 = num4;
                    }
                    if (IsDistanceAlreadyCaptured(usedDistances, acceptedDistance))
                    {
                        bitmap?.Dispose();
                        LogWarning($"[BrioVfx] 采集参考帧（有人物）: 第 {index} 档 档位表值={band:F2} 最终距离={acceptedDistance:F2} 与已拍档位重复 → **放弃该档**（不产生重复距离档，已拍 {usedDistances.Count} 档）");
                    }
                    else
                    {
                        if (bitmap == null)
                        {
                            continue;
                        }
                        usedDistances.Add(acceptedDistance);
                        _refWithChar.Images.Add(bitmap);
                        _refWithChar.Distances.Add(acceptedDistance);
                        bestPct = Math.Max(bestPct, acceptedPct);
                        int num5 = _refWithChar.Images.Count - 1;
                        string text2 = DescribeReferenceFrame(_refWithChar, num5);
                        Log($"[BrioVfx] 采集参考帧（有人物）: 第 {index} 档（列表下标 {num5}）相机距离={acceptedDistance:F2} → {text2} {bitmap.Width}x{bitmap.Height} nonBlankPct={acceptedPct:F3}%");
                        if (!string.IsNullOrWhiteSpace(OutputDirectory))
                        {
                            try
                            {
                                string text3 = Path.Combine(OutputDirectory, _refWithChar.Folder);
                                Directory.CreateDirectory(text3);
                                bitmap.Save(Path.Combine(text3, text2), ImageFormat.Png);
                                File.WriteAllText(Path.Combine(text3, _refWithChar.StampFile), BuildActorReferenceStamp(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                            }
                            catch (Exception exception)
                            {
                                Brio.Log.Error(exception, $"保存有人物参考帧失败: {index}");
                            }
                        }
                    }
                }
                if (bestPct < ActorReferenceMinNonBlankPct)
                {
                    LogWarning($"[BrioVfx] 采集参考帧（有人物）: 全部档位的 nonBlankPct 都 < {ActorReferenceMinNonBlankPct:F1}%（最高 {bestPct:F3}%）→ 角色可能没渲染 / 不在相机取景里；这批参考帧不建议用于判定（请确认相机对着角色后重新采集）");
                }
                else
                {
                    Log($"[BrioVfx] 采集参考帧（有人物）: 取景体检通过，最高 nonBlankPct={bestPct:F3}%（阈值 {ActorReferenceMinNonBlankPct:F1}%）");
                }
                SaveActorDistanceTable("采集参考帧(有人物)");
                _refWithChar.Has = _refWithChar.Images.Count > 0 && _refWithChar.Images[0] != null;
                AnalyzeReferences("采集(有人物)");
                Log($"[BrioVfx] 采集参考帧（有人物）: 完成，共 {_refWithChar.Images.Count} 档（{(_refWithChar.Has ? "已就绪" : "未就绪/全部失败")}），距离表 actor_distances.txt 共 {_actorDistances.Count} 条");
            }
            catch (Exception exception2)
            {
                Brio.Log.Error(exception2, "采集有人物参考帧失败");
            }
        }
        finally
        {
            if (savedCamera)
            {
                try
                {
                    float restoreZoom = savedZoom;
                    System.Numerics.Vector2 restoreAngle = savedAngle;
                    await _framework.RunOnFrameworkThread(() =>
                    {
                        VirtualCamera? currentCamera = _cameraManager.CurrentCamera;
                        if (currentCamera != null && currentCamera.IsActiveCamera && !currentCamera.IsFreeCamera)
                        {
                            currentCamera.Angle = restoreAngle;
                            currentCamera.Zoom = restoreZoom;
                        }
                    });
                }
                catch (Exception exception3)
                {
                    Brio.Log.Error(exception3, "恢复相机（有人物参考帧采集结束）失败");
                }
            }
            _refSet = _refNoChar;
            IsCapturingReference = false;
            UIManager.Instance.ReopenAllTemporarilyHiddenWindows();
        }
    }

    private unsafe (bool Ok, string Note, int VisibleActors) DescribeLocalPlayerForReference()
    {
        IPlayerCharacter? localPlayer = _objectTable.LocalPlayer;
        if (localPlayer == null)
        {
            return (Ok: false, Note: " 备注=本地角色不存在（未登录 / 正在切换场景）", VisibleActors: -1);
        }
        nint address = localPlayer.Address;
        if (!NativeMemoryGuard.IsSafeReadableRange(address, sizeof(GameObject)))
        {
            return (Ok: false, Note: $" 备注=角色地址不可读 0x{address:X}", VisibleActors: -1);
        }
        int num = CountVisibleActorsForLog();
        return (Ok: true, Note: $" 目标=0x{address:X} {DescribeLocalPlayerDrawState()} 画面可见角色数={num}", VisibleActors: num);
    }

    private unsafe string DescribeLocalPlayerDrawState()
    {
        IPlayerCharacter? localPlayer = _objectTable.LocalPlayer;
        if (localPlayer == null)
        {
            return "DrawState=角色不存在";
        }
        GameObject* ptr = (GameObject*)localPlayer.Native();
        if (ptr == null)
        {
            return "DrawState=对象指针为空";
        }
        DrawObject* drawObject = ptr->DrawObject;
        if (drawObject == null)
        {
            return "DrawState=DrawObject=null（角色还没加载完 / 已被隐藏）";
        }
        if (!NativeMemoryGuard.IsSafeReadableRange((nint)drawObject, sizeof(DrawObject)))
        {
            return "DrawState=DrawObject 不可读";
        }
        return $"DrawState IsVisible={(drawObject->IsVisible ? "true" : "false")} RenderFlags=0x{(uint)ptr->RenderFlags:X}";
    }

    private unsafe int CountVisibleActorsForLog()
    {
        try
        {
            int num = 0;
            foreach (IGameObject item in Entity.EntityManager.TryGetAllActorsAsGameObject())
            {
                if (item == null || item.Address == IntPtr.Zero || !item.IsValid())
                {
                    continue;
                }
                GameObject* ptr = item.Native();
                if (ptr != null && NativeMemoryGuard.IsSafeReadableRange((nint)ptr, sizeof(GameObject)))
                {
                    DrawObject* drawObject = ptr->DrawObject;
                    if (drawObject != null && NativeMemoryGuard.IsSafeReadableRange((nint)drawObject, sizeof(DrawObject)) && drawObject->IsVisible)
                    {
                        num++;
                    }
                }
            }
            return num;
        }
        catch
        {
            return -1;
        }
    }

    private List<float> BuildActorReferenceDistanceLadder()
    {
        List<float> list = ResolveActorFramingDistances();
        Log($"[BrioVfx] 参考帧采集距离档: 固定 {list.Count} 档 [{DescribeDistanceLadder(list)}] 来源=ActorVfxFramingDistances（不再读包围盒距离 / 扫描表；clamp 到 [{ResolveActorMinCameraDistance():F2},{ResolveActorMaxCameraDistance():F2}]）");
        return list;
    }

    private void AddDistanceToLadder(List<float> ladder, float distance)
    {
        if (!float.IsFinite(distance))
        {
            return;
        }
        float num = ResolveActorMinCameraDistance();
        float num2 = ResolveActorMaxCameraDistance();
        float num3 = MathF.Round(Math.Clamp(distance, num, num2), 2);
        bool flag = MathF.Abs(num3 - distance) > 0.0001f;
        float? num4 = null;
        foreach (float item in ladder)
        {
            if (MathF.Abs(item - num3) < 0.05f)
            {
                num4 = item;
                break;
            }
        }
        if (num4.HasValue)
        {
            Log($"[BrioVfx] 参考帧采集距离档: 档位原值 {distance:F2}{(flag ? $" 超出 [{num:F2},{num2:F2}] → clamp 到 {num3:F2}" : string.Empty)} 与已有档位 {num4.GetValueOrDefault():F2} 等值 → **合并等值档位**（不新增一档，当前共 {ladder.Count} 档）");
            return;
        }
        if (flag)
        {
            Log($"[BrioVfx] 参考帧采集距离档: 档位原值 {distance:F2} 超出 [{num:F2},{num2:F2}] → clamp 到 {num3:F2}（用户要求「最近的相机距离必须只能有 {num:F2}」，所以实际下发的档位不会低于 {num:F2}）");
        }
        ladder.Add(num3);
    }

    private async Task<List<float>> MeasureLiveActorVfxDistancesAsync(string reason)
    {
        List<float> distances = new List<float>();
        try
        {
            await EnsureReferenceVfxObjectVTableAsync(CancellationToken.None);
            List<ActorVfxObject> list = new List<ActorVfxObject>();
            if (_liveVfx is ActorVfxObject { IsValid: not false } actorVfxObject)
            {
                list.Add(actorVfxObject);
            }
            foreach (IWorldObject item in _spawnedForCapture)
            {
                if (item is ActorVfxObject { IsValid: not false } actorVfxObject2 && !list.Contains(actorVfxObject2))
                {
                    list.Add(actorVfxObject2);
                }
            }
            try
            {
                foreach (WorldObjectEntity spawnedEntity in _worldObjectService.SpawnedEntities)
                {
                    if (spawnedEntity.GameBgObject is ActorVfxObject { IsValid: not false } actorVfxObject3 && !list.Contains(actorVfxObject3))
                    {
                        list.Add(actorVfxObject3);
                    }
                }
            }
            catch (Exception exception)
            {
                Brio.Log.Error(exception, "枚举 Brio 世界物体里的 actor 特效失败（只用本轮生成的那些）");
            }
            if (list.Count == 0)
            {
                Log("[BrioVfx] 距离表: 现场没有 actor 特效（" + reason + "）→ 本次只采人物参考帧本身，距离表留空（正式拍摄时会自动补上）");
                return distances;
            }
            foreach (ActorVfxObject item2 in list)
            {
                ActorVfxObject probe = item2;
                ActorEngineBoundsResult? actorEngineBoundsResult = await _framework.RunOnFrameworkThread(() => TryGetActorEngineBounds(probe));
                if (!actorEngineBoundsResult.HasValue)
                {
                    LogWarning("[BrioVfx] 距离表: 读不到引擎包围盒，跳过这条 path=" + probe.Path);
                    continue;
                }
                ActorEngineBoundsResult valueOrDefault = actorEngineBoundsResult.GetValueOrDefault();
                VfxBounds bounds = valueOrDefault.Bounds;
                float value = bounds.Diagonal / (2f * MathF.Max(0.05f, FillRatio));
                float num = Math.Clamp(value, ResolveActorMinCameraDistance(), ResolveActorMaxCameraDistance());
                RecordActorVfxDistance(probe.Path, bounds.Diagonal, num, reason);
                distances.Add(num);
                Log($"[BrioVfx] 距离表: path={probe.Path} 对角={bounds.Diagonal:F4}（并集: 命中实例数={valueOrDefault.HitInstanceCount} 各实例对角=({valueOrDefault.InstanceDiagonals}) 单个最大对角={valueOrDefault.MaxSingleDiagonal:F4}）计算距离={value:F4} 实际档位={num:F4}（clamp [{ResolveActorMinCameraDistance():F2},{ResolveActorMaxCameraDistance():F2}]，= 对角/(2×FillRatio {FillRatio:F2}) 来源={reason}）");
            }
        }
        catch (Exception exception2)
        {
            Brio.Log.Error(exception2, "按包围盒算 actor 特效距离失败（距离表本次跳过）");
        }
        return distances;
    }

    private void RecordActorVfxDistance(string path, float diagonal, float distance, string source)
    {
        if (!string.IsNullOrWhiteSpace(path))
        {
            _actorDistances[path] = (diagonal, distance, source);
        }
    }

    private void SaveActorDistanceTable(string reason)
    {
        if (string.IsNullOrWhiteSpace(OutputDirectory))
        {
            return;
        }
        try
        {
            Directory.CreateDirectory(OutputDirectory);
            LoadActorDistanceTableFromDisk();
            List<string> list = new List<string>
            {
                "# actor-bound（角色 / 状态 / 目标）特效的相机距离表",
                "# 公式: 距离 = 包围盒对角 / (2 × FillRatio)（与取景代码 FitActorVfxAsync 完全一致）",
                $"# 生成时间: {DateTime.Now:yyyy-MM-dd HH:mm:ss}  来源: {reason}",
                $"# FillRatio={FillRatio.ToString("F4", CultureInfo.InvariantCulture)}  记录数={_actorDistances.Count}",
                "# 格式: path=<特效路径> 对角=<包围盒对角> 距离=<相机距离> 来源=<采集/拍摄/读表>"
            };
            if (_actorDistances.Count == 0)
            {
                list.Add("# （空：采集/拍摄时现场没有 actor 特效在场，正式拍摄时会自动补上）");
            }
            foreach (KeyValuePair<string, (float, float, string)> item in _actorDistances.OrderBy((KeyValuePair<string, (float Diagonal, float Distance, string Source)> kv) => kv.Key, StringComparer.OrdinalIgnoreCase))
            {
                list.Add($"path={item.Key} 对角={item.Value.Item1.ToString("F4", CultureInfo.InvariantCulture)} 距离={item.Value.Item2.ToString("F4", CultureInfo.InvariantCulture)} 来源={item.Value.Item3}");
            }
            File.WriteAllLines(Path.Combine(OutputDirectory, "actor_distances.txt"), list, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
        catch (Exception exception)
        {
            Brio.Log.Error(exception, "写 actor_distances.txt 失败");
        }
    }

    private void LoadActorDistanceTableFromDisk()
    {
        if (string.IsNullOrWhiteSpace(OutputDirectory))
        {
            return;
        }
        try
        {
            string path = Path.Combine(OutputDirectory, "actor_distances.txt");
            if (!File.Exists(path))
            {
                return;
            }
            int num = 0;
            string[] array = File.ReadAllLines(path);
            for (int i = 0; i < array.Length; i++)
            {
                string text = array[i].Trim();
                if (text.Length == 0 || text.StartsWith('#') || !text.StartsWith("path="))
                {
                    continue;
                }
                string? text2 = null;
                float result = 0f;
                float result2 = 0f;
                string[] array2 = text.Split(' ');
                foreach (string text3 in array2)
                {
                    int num2 = text3.IndexOf('=');
                    if (num2 > 0 && num2 < text3.Length - 1)
                    {
                        string text4 = text3.Substring(0, num2);
                        string text5 = text3.Substring(num2 + 1);
                        switch (text4)
                        {
                        case "path":
                            text2 = text5;
                            break;
                        case "对角":
                            float.TryParse(text5, NumberStyles.Float, CultureInfo.InvariantCulture, out result);
                            break;
                        case "距离":
                            float.TryParse(text5, NumberStyles.Float, CultureInfo.InvariantCulture, out result2);
                            break;
                        }
                    }
                }
                if (!string.IsNullOrWhiteSpace(text2) && !_actorDistances.ContainsKey(text2))
                {
                    _actorDistances[text2] = (result, result2, "读表(历史)");
                    num++;
                }
            }
            if (num > 0)
            {
                Log($"[BrioVfx] 距离表: 从 actor_distances.txt 读入 {num} 条历史记录（内存共 {_actorDistances.Count} 条）");
            }
        }
        catch (Exception exception)
        {
            Brio.Log.Error(exception, "读 actor_distances.txt 失败");
        }
    }

    private float? TryGetKnownActorDistance(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }
        if (!_actorDistances.ContainsKey(path))
        {
            LoadActorDistanceTableFromDisk();
        }
        if (_actorDistances.TryGetValue(path, out (float, float, string) value) && value.Item2 > 0.0001f)
        {
            return value.Item2;
        }
        return null;
    }

    private void PersistActorReferenceCamera()
    {
        if (string.IsNullOrWhiteSpace(OutputDirectory))
        {
            return;
        }
        try
        {
            string text = Path.Combine(OutputDirectory, _refWithChar.Folder);
            Directory.CreateDirectory(text);
            File.WriteAllText(Path.Combine(text, _refWithChar.StampFile), BuildActorReferenceStamp(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            Log("[BrioVfx] 参考帧角度: 已落盘 文件=" + Path.Combine(_refWithChar.Folder, _refWithChar.StampFile) + " 角度=" + DescribeCameraAngle(ActorVfxCapturedAngle.GetValueOrDefault()));
        }
        catch (Exception exception)
        {
            Brio.Log.Error(exception, "写参考帧相机角度文件失败");
        }
    }

    private void LogPivotVersusActorLog()
    {
        try
        {
            System.Numerics.Vector3? cameraPivotWorldPosition = GetCameraPivotWorldPosition();
            IPlayerCharacter? localPlayer = _objectTable.LocalPlayer;
            string value = ((localPlayer == null) ? "(本地角色不存在)" : FormatVector(localPlayer.Position));
            string value2 = (cameraPivotWorldPosition.HasValue ? FormatVector(cameraPivotWorldPosition.GetValueOrDefault()) : "(读不到角色渲染位置)");
            string value3 = ((cameraPivotWorldPosition.HasValue && localPlayer != null) ? FormatVector(localPlayer.Position - cameraPivotWorldPosition.GetValueOrDefault()) : "(未知)");
            Log($"[BrioVfx] 采集参考帧（有人物）: pivot 核对 pivot={value2} 角色={value} 角色-pivot={value3} 角度={DescribeCameraAngle(ActorVfxCapturedAngle.GetValueOrDefault())}（pivot 由引擎按被追踪角色决定，这里只核对不修改）");
        }
        catch (Exception exception)
        {
            Brio.Log.Debug(exception, "[BrioVfx] 采集参考帧 pivot 核对日志失败（已忽略）");
        }
    }

    private static double MeasureActorReferenceNonBlankPct(Bitmap bitmap)
    {
        try
        {
            return VfxFrameAnalysis.NonBlankFraction(bitmap, 8, 2) * 100.0;
        }
        catch
        {
            return 0.0;
        }
    }

    private string BuildActorReferenceStamp()
    {
        StringBuilder stringBuilder = new StringBuilder();
        System.Numerics.Vector2 vector = ResolveActorCameraAngle(out string source);
        System.Numerics.Vector2 vector2 = vector * (180f / (float)Math.PI);
        stringBuilder.AppendLine("# 有人物参考帧的取景标记（同一角度 + 距离档；角度或档位变了就要重新采集）");
        StringBuilder stringBuilder2 = stringBuilder;
        StringBuilder stringBuilder3 = stringBuilder2;
        StringBuilder.AppendInterpolatedStringHandler handler = new StringBuilder.AppendInterpolatedStringHandler(8, 1, stringBuilder2);
        handler.AppendLiteral("# 生成时间: ");
        handler.AppendFormatted(DateTime.Now, "yyyy-MM-dd HH:mm:ss");
        stringBuilder3.AppendLine(ref handler);
        stringBuilder2 = stringBuilder;
        StringBuilder stringBuilder4 = stringBuilder2;
        handler = new StringBuilder.AppendInterpolatedStringHandler(16, 2, stringBuilder2);
        handler.AppendLiteral("# 采集时相机角度(度): ");
        handler.AppendFormatted(vector2.X.ToString("F2", CultureInfo.InvariantCulture));
        handler.AppendLiteral(", ");
        handler.AppendFormatted(vector2.Y.ToString("F2", CultureInfo.InvariantCulture));
        stringBuilder4.AppendLine(ref handler);
        stringBuilder2 = stringBuilder;
        StringBuilder stringBuilder5 = stringBuilder2;
        handler = new StringBuilder.AppendInterpolatedStringHandler(17, 2, stringBuilder2);
        handler.AppendLiteral("# 采集时相机角度(弧度): ");
        handler.AppendFormatted(vector.X.ToString("F5", CultureInfo.InvariantCulture));
        handler.AppendLiteral(", ");
        handler.AppendFormatted(vector.Y.ToString("F5", CultureInfo.InvariantCulture));
        stringBuilder5.AppendLine(ref handler);
        stringBuilder2 = stringBuilder;
        StringBuilder stringBuilder6 = stringBuilder2;
        handler = new StringBuilder.AppendInterpolatedStringHandler(8, 1, stringBuilder2);
        handler.AppendLiteral("# 角度来源: ");
        handler.AppendFormatted(source);
        stringBuilder6.AppendLine(ref handler);
        stringBuilder2 = stringBuilder;
        StringBuilder stringBuilder7 = stringBuilder2;
        handler = new StringBuilder.AppendInterpolatedStringHandler(13, 2, stringBuilder2);
        handler.AppendLiteral("# 固定角度(度): ");
        handler.AppendFormatted(vector2.X.ToString("F2", CultureInfo.InvariantCulture));
        handler.AppendLiteral(", ");
        handler.AppendFormatted(vector2.Y.ToString("F2", CultureInfo.InvariantCulture));
        stringBuilder7.AppendLine(ref handler);
        stringBuilder2 = stringBuilder;
        StringBuilder stringBuilder8 = stringBuilder2;
        handler = new StringBuilder.AppendInterpolatedStringHandler(14, 2, stringBuilder2);
        handler.AppendLiteral("# 固定角度(弧度): ");
        handler.AppendFormatted(vector.X.ToString("F5", CultureInfo.InvariantCulture));
        handler.AppendLiteral(", ");
        handler.AppendFormatted(vector.Y.ToString("F5", CultureInfo.InvariantCulture));
        stringBuilder8.AppendLine(ref handler);
        stringBuilder2 = stringBuilder;
        StringBuilder stringBuilder9 = stringBuilder2;
        handler = new StringBuilder.AppendInterpolatedStringHandler(16, 2, stringBuilder2);
        handler.AppendLiteral("# FillRatio=");
        handler.AppendFormatted(FillRatio.ToString("F4", CultureInfo.InvariantCulture));
        handler.AppendLiteral(" 档数=");
        handler.AppendFormatted(_refWithChar.Distances.Count);
        stringBuilder9.AppendLine(ref handler);
        stringBuilder.AppendLine("# 格式: d<下标>,<拍摄距离>,<文件名>");
        for (int i = 0; i < _refWithChar.Distances.Count; i++)
        {
            stringBuilder.Append('d').Append(i.ToString("D2", CultureInfo.InvariantCulture)).Append(',')
                .Append(_refWithChar.Distances[i].ToString("F2", CultureInfo.InvariantCulture))
                .Append(',')
                .AppendLine(DescribeReferenceFrame(_refWithChar, i));
        }
        return stringBuilder.ToString();
    }

    public void LoadActorReferenceImagesFromDisk()
    {
        if (string.IsNullOrWhiteSpace(OutputDirectory))
        {
            return;
        }
        ReferenceSet refWithChar = _refWithChar;
        string text = Path.Combine(OutputDirectory, refWithChar.Folder);
        if (!Directory.Exists(text))
        {
            return;
        }
        string path = Path.Combine(text, refWithChar.StampFile);
        if (!File.Exists(path))
        {
            LogWarning("[BrioVfx] 有人物参考帧目录里没有取景标记（" + refWithChar.StampFile + "），无法确认固定角度/距离档 → 已跳过加载；请重新点「采集参考帧（有人物）」");
            return;
        }
        List<string> list = (from f in Directory.GetFiles(text, refWithChar.FilePrefix + "_*.png")
            orderby f
            select f).ToList();
        if (list.Count == 0)
        {
            return;
        }
        System.Numerics.Vector2? vector = null;
        System.Numerics.Vector2? vector2 = null;
        List<float> list2 = new List<float>();
        List<string> list3 = new List<string>();
        try
        {
            string[] array = File.ReadAllLines(path);
            for (int num = 0; num < array.Length; num++)
            {
                string text2 = array[num].Trim();
                if (text2.StartsWith("# 采集时相机角度(弧度):"))
                {
                    string[] array2 = text2.Substring("# 采集时相机角度(弧度):".Length).Trim().Split(',');
                    if (array2.Length == 2 && float.TryParse(array2[0].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var result) && float.TryParse(array2[1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var result2))
                    {
                        vector2 = new System.Numerics.Vector2(result, result2);
                    }
                }
                else if (text2.StartsWith("# 固定角度(度):"))
                {
                    string[] array3 = text2.Substring("# 固定角度(度):".Length).Trim().Split(',');
                    if (array3.Length == 2 && float.TryParse(array3[0].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var result3) && float.TryParse(array3[1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var result4))
                    {
                        vector = new System.Numerics.Vector2(result3, result4);
                    }
                }
                else
                {
                    if (!text2.StartsWith("d") || text2.StartsWith("#"))
                    {
                        continue;
                    }
                    string[] array4 = text2.Split(',');
                    if (array4.Length >= 2 && float.TryParse(array4[1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var result5))
                    {
                        list2.Add(result5);
                        if (array4.Length >= 3 && !string.IsNullOrWhiteSpace(array4[2]))
                        {
                            list3.Add(array4[2].Trim());
                        }
                    }
                }
            }
        }
        catch (Exception exception)
        {
            Brio.Log.Error(exception, "解析有人物参考帧的取景标记失败");
            return;
        }
        if (list3.Count == list2.Count && list2.Count > 0)
        {
            List<string> list4 = new List<string>(list3.Count);
            bool flag = true;
            foreach (string item in list3)
            {
                string text3 = Path.Combine(text, item);
                if (!File.Exists(text3))
                {
                    flag = false;
                    break;
                }
                list4.Add(text3);
            }
            if (flag)
            {
                list = list4;
            }
            else
            {
                Log($"[BrioVfx] 有人物参考帧: 标记文件里列出的文件名不全在磁盘上 → 退回按目录扫描（目录里 {list.Count} 张、标记 {list2.Count} 档）");
            }
        }
        if (vector2.HasValue)
        {
            ActorVfxCapturedAngle = vector2.Value;
            Log($"[BrioVfx] 参考帧角度: 从标记文件恢复 采集时相机角度={DescribeCameraAngle(vector2.Value)} 来源=采集时相机 弧度=({vector2.Value.X:F4}, {vector2.Value.Y:F4}) path={Path.Combine(refWithChar.Folder, refWithChar.StampFile)}");
        }
        else
        {
            System.Numerics.Vector2 actorVfxFixedAngleDegrees = ActorVfxFixedAngleDegrees;
            if (vector.HasValue && (MathF.Abs(vector.Value.X - actorVfxFixedAngleDegrees.X) > 0.05f || MathF.Abs(vector.Value.Y - actorVfxFixedAngleDegrees.Y) > 0.05f))
            {
                LogWarning($"[BrioVfx] 有人物参考帧的固定角度（{vector.Value.X:F2}°, {vector.Value.Y:F2}°）与当前设置（{actorVfxFixedAngleDegrees.X:F2}°, {actorVfxFixedAngleDegrees.Y:F2}°）不一致 → 已跳过加载；请重新采集");
                return;
            }
            Log("[BrioVfx] 参考帧角度: 标记文件里没有「采集时相机角度」（旧版本采集）→ 继续使用属性角度=" + DescribeCameraAngle(new System.Numerics.Vector2(ActorVfxYawRadians, ActorVfxPitchRadians)) + " 来源=属性(ActorVfxYawRadians/PitchRadians) path=" + Path.Combine(refWithChar.Folder, refWithChar.StampFile));
        }
        if (list2.Count != list.Count)
        {
            LogWarning($"[BrioVfx] 有人物参考帧数量({list.Count})与距离档数({list2.Count})不一致 → 已跳过加载；请重新采集");
            return;
        }
        refWithChar.DisposeAll();
        refWithChar.Distances.Clear();
        refWithChar.Report.Clear();
        refWithChar.Has = false;
        foreach (string item2 in list)
        {
            try
            {
                refWithChar.Images.Add(new Bitmap(item2));
            }
            catch (Exception exception2)
            {
                Brio.Log.Error(exception2, "加载有人物参考帧失败: " + item2);
                refWithChar.Images.Add(null);
            }
        }
        foreach (float item3 in list2)
        {
            refWithChar.Distances.Add(item3);
        }
        refWithChar.Has = refWithChar.Images.Count > 0 && refWithChar.Images[0] != null;
        ReferenceSet refSet = _refSet;
        _refSet = refWithChar;
        AnalyzeReferences("读取(有人物)");
        _refSet = refSet;
        LoadActorDistanceTableFromDisk();
        Log($"[BrioVfx] 有人物参考帧: 已从磁盘载入 {refWithChar.Images.Count} 档（距离 [{string.Join("/", refWithChar.Distances.Select((float d) => d.ToString("F2", CultureInfo.InvariantCulture)))}]）");
    }

    public void LoadReferenceImagesFromDisk()
    {
        if (string.IsNullOrWhiteSpace(OutputDirectory))
        {
            return;
        }
        _refSet = _refNoChar;
        string text = Path.Combine(OutputDirectory, "reference");
        if (!Directory.Exists(text))
        {
            return;
        }
        List<string> list = (from f in Directory.GetFiles(text, "angle_*.png")
            orderby f
            select f).ToList();
        if (list.Count != CameraAngles.Count)
        {
            LogWarning($"参考帧数量({list.Count})与相机角度数({CameraAngles.Count})不一致，已跳过加载");
            return;
        }
        string path = Path.Combine(text, "camera_angles.txt");
        if (File.Exists(path))
        {
            try
            {
                if (!string.Equals(File.ReadAllText(path).Trim(), BuildCameraAnglesStamp(), StringComparison.Ordinal))
                {
                    LogWarning("参考帧文件夹里的角度表与当前角度表不一致（角度表已更新），已跳过加载；请重新点「采集参考帧」");
                    return;
                }
            }
            catch (Exception exception)
            {
                Brio.Log.Error(exception, "校验参考帧角度表失败");
            }
        }
        else
        {
            LogWarning("参考帧文件夹里没有角度表标记（旧版本采集的），无法确认角度是否匹配；建议重新点「采集参考帧」");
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
            catch (Exception exception2)
            {
                Brio.Log.Error(exception2, "加载参考帧失败: " + item);
                _referenceImages.Add(null);
            }
        }
        HasReferenceImages = _referenceImages.Count > 0 && _referenceImages[0] != null;
        AnalyzeReferences("读取");
    }

    private void AnalyzeReferences(string source)
    {
        _referenceReport.Clear();
        ReferenceIsBlank = false;
        ReferenceNonBlankPct = 0.0;
        if (_referenceImages.Count == 0)
        {
            return;
        }
        _referenceReport.Add("# 对照组参考帧体检（" + source + "）");
        _referenceReport.Add($"# 生成时间: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        if (_refSet.Tag == "char")
        {
            System.Numerics.Vector2 cameraAngle = ResolveActorCameraAngle(out string source2);
            _referenceReport.Add($"# 拍摄角度: {DescribeCameraAngle(cameraAngle)}（来源={source2}）  每档距离见下表");
            _referenceReport.Add($"# 判定阈值: nonBlankPct ≥ {ActorReferenceMinNonBlankPct:F1}%（低于它的档位会缩短距离重试）");
        }
        _referenceReport.Add("# nonBlankPct = 画面里有内容的像素占比(%)；正常场景应远大于 0，纯黑(未渲染)则≈0");
        _referenceReport.Add("index,file,width,height,nonBlankPct,meanNote");
        double num = 0.0;
        int num2 = 0;
        int num3 = 0;
        _ = string.Empty;
        for (int i = 0; i < _referenceImages.Count; i++)
        {
            Bitmap? bitmap = _referenceImages[i];
            if (bitmap == null)
            {
                _referenceReport.Add($"{i},(缺失),0,0,0,加载失败");
                continue;
            }
            double num4;
            int val;
            int val2;
            try
            {
                num4 = VfxFrameAnalysis.NonBlankFraction(bitmap, 8, 2) * 100.0;
                val = VfxFrameAnalysis.PeakChannel(bitmap, 2);
                val2 = VfxFrameAnalysis.BackgroundLevel(bitmap);
            }
            catch
            {
                num4 = 0.0;
                val = 0;
                val2 = 0;
            }
            num = Math.Max(num, num4);
            num2 = Math.Max(num2, val);
            num3 = Math.Max(num3, val2);
            _referenceReport.Add($"{i},{DescribeReferenceFrame(_refSet, i)},{bitmap.Width},{bitmap.Height},{num4:F3},{((num4 <= 0.01) ? "纯黑：该角度没有采到画面内容" : "有内容")}");
        }
        ReferenceNonBlankPct = num;
        ReferenceNoiseLevel = num2;
        ReferenceBackgroundLevel = num3;
        ReferenceIsBlank = num3 <= 3;
        if (ReferenceIsBlank)
        {
            _referenceReport.Add(string.Empty);
            _referenceReport.Add($"# 背景亮度(P90)={ReferenceBackgroundLevel}、最亮像素={ReferenceNoiseLevel} → 判定为「底子是黑的」。");
            _referenceReport.Add("# 后果：覆盖率 = 特效占画面的比例（而不是相对场景的变化比例），");
            _referenceReport.Add("#       用常规阈值会把本来就稀疏的特效（雨滴落地、地面水花）全部误杀。");
            _referenceReport.Add($"# 处理：本轮已自动改用「存在性」判据（画面内容占比 ≥ {(double)MinPresencePct * 100.0:F3}%）。");
            LogWarning($"[BrioVfx] 对照组底子是黑的（背景亮度 P90={ReferenceBackgroundLevel}，内容占比最大 {num:F3}%）：已改用存在性判据 MinPresencePct={(double)MinPresencePct * 100.0:F3}%");
        }
        else
        {
            Log($"[BrioVfx] 对照组底子不是黑的（背景亮度 P90={ReferenceBackgroundLevel}，内容占比最大 {num:F3}%）：按相对场景变化判定");
            if (num > 0.01 && num < 3.0)
            {
                _referenceReport.Add(string.Empty);
                _referenceReport.Add($"# 【注意】参考帧里只有很少一点内容（{num:F3}%），但背景也不是纯黑。");
                _referenceReport.Add("# 这种「画面里只有一小块东西」的情况多半是别的窗口/UI 压在游戏窗口上，");
                _referenceReport.Add("# 或者游戏窗口有一部分在屏幕外。请确认截图来源是游戏后备缓冲（本轮默认已是）。");
            }
        }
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
        if (UseGameBackbufferCapture && !_backbufferCaptureDisabled)
        {
            Bitmap? bitmap = GameFrameCapture.TryCapture();
            if (bitmap != null)
            {
                _backbufferCaptureFailures = 0;
                return bitmap;
            }
            _backbufferCaptureFailures++;
            if (_backbufferCaptureFailures <= 3)
            {
                LogWarning("[BrioVfx] 后备缓冲截图不可用（" + GameFrameCapture.LastError + "），本帧回退为抓窗口");
            }
            else if (_backbufferCaptureFailures == 20)
            {
                _backbufferCaptureDisabled = true;
                LogWarning("[BrioVfx] 后备缓冲截图连续失败 20 次，本轮改用抓窗口（下轮重新尝试）");
            }
        }
        return CaptureWindowToMemory();
    }

    public string TestCaptureSource()
    {
        Stopwatch stopwatch = Stopwatch.StartNew();
        try
        {
            Bitmap? bitmap = GameFrameCapture.TryCapture();
            stopwatch.Stop();
            if (bitmap != null)
            {
                string value = $"{bitmap.Width}x{bitmap.Height}";
                uint lastFormat = GameFrameCapture.LastFormat;
                bitmap.Dispose();
                return $"后备缓冲抓帧成功（{stopwatch.ElapsedMilliseconds} ms）：{value} DXGI_FORMAT={lastFormat}";
            }
            return $"后备缓冲抓帧失败（{stopwatch.ElapsedMilliseconds} ms）：{GameFrameCapture.LastError}；拍摄时会回退为抓窗口";
        }
        catch (Exception ex)
        {
            return "后备缓冲抓帧异常：" + ex.GetType().Name + ": " + ex.Message;
        }
    }

    private Bitmap? CaptureWindowToMemory()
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
            Brio.Log.Error(exception, "截图失败");
            return null;
        }
    }

    private void ExportReports()
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(OutputDirectory))
            {
                Directory.CreateDirectory(OutputDirectory);
                WriteList("vfx_errors.txt", "# 生成过程中异常失败的路径", _failedPaths);
                WriteList("vfx_no_bounds.txt", "# 静态特效未取到引擎包围盒、且兜底取景也失败的路径", _noBoundsPaths);
                WriteList("vfx_invisible.txt", "# 所有角度都拍不到内容（过淡/不可见）的路径", _invisiblePaths);
                WriteList("vfx_early_ended.txt", "# 特效在准备阶段就结束、未能拍摄（一次性动作特效常见）的路径", _earlyEndedPaths);
                WriteList("vfx_encoder_failed.txt", "# 编码器缺失或编码失败（已降级为 PNG 帧序列）的路径", _encoderFailPaths);
                WriteList("vfx_renders_nothing.txt", "# 【整个录制画面全黑】资源加载正常、引擎也给了包围盒，但一个像素都没渲染的路径（不是阈值问题）", _rendersNothingPaths);
                WriteList("vfx_reference_report.txt", "# 对照组参考帧体检（参考帧是不是纯黑直接决定覆盖率怎么读）", _referenceReport, keepHeader: true);
                WriteList("vfx_reference_char_report.txt", "# 有人物参考帧体检（actor-bound 特效的对照组：采集时角度 + 距离档）", _refWithChar.Report, keepHeader: true);
                ExportOutputNameMap();
                ExportSameContentReport();
                SaveActorDistanceTable("本轮结束");
                List<string> list = new List<string>
                {
                    "# 本轮拍摄全过程日志（同一份内容也在 Dalamud 日志里）",
                    $"# 生成时间: {DateTime.Now:yyyy-MM-dd HH:mm:ss}",
                    $"# 路径数: {Paths.Count}  静态成功: {StaticSuccessCount}  角色模式成功: {ActorSuccessCount}  失败: {FailCount}",
                    $"# 阈值: 整帧覆盖率>={MinCoverage:F5}  区域覆盖率>={MinRoiCoverage:F4}(区域>={MinRoiAreaPx}px)  存在性>={(double)MinPresencePct * 100.0:F3}%  差值容差={ActiveTolerance}(纯黑对照组 {BlankReferenceTolerance})",
                    $"# 输出: 边长={OutputSize}px 质量={WebpQuality:F0} 编码档位(-m)={WebpMethod} 无损={WebpLossless} 构图归一化={(NormalizeOutputComposition ? $"开(目标占比 {CompositionTargetShare * 100f:F0}%, 最小裁切 {MinCompositionCropSize}px)" : "关")}",
                    "# 对照组: " + (HasReferenceImages ? $"已采 {_referenceImages.Count} 张，内容占比最大 {ReferenceNonBlankPct:F3}%、背景亮度 P90={ReferenceBackgroundLevel}" : "无") + (ReferenceIsBlank ? "（底子是黑的，已切换存在性判据）" : string.Empty),
                    $"# 截图来源: {(UseGameBackbufferCapture ? "游戏交换链后备缓冲" : "抓窗口")}  成功={GameFrameCapture.SuccessCount} 失败={GameFrameCapture.FailureCount}{((GameFrameCapture.FailureCount > 0) ? ("（最后原因: " + GameFrameCapture.LastError + "）") : string.Empty)}"
                };
                string[] collection;
                string[] array;
                using (_sharedListLock.EnterScope())
                {
                    collection = _debugLog.ToArray();
                    array = _metrics.ToArray();
                }
                list.AddRange(collection);
                File.WriteAllLines(Path.Combine(OutputDirectory, "vfx_debug_log.txt"), list, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                if (array.Length != 0)
                {
                    List<string> list2 = new List<string> { "path,mode,angleIndex,maxCoverage,meanEnergy,outputBytes,referenceUsed,loopDetected,endedByEmptiness,truncated,frames,loopDurationMs,slowMotionFactor,loopRegion,peakDistance,roiCoverage,roiAreaPx,nonBlankPct,blankReference,recordMs,encodeMs,lifeMs,capMs,speedUp,encoder" };
                    list2.AddRange(array);
                    File.WriteAllLines(Path.Combine(OutputDirectory, "vfx_metrics.csv"), list2, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                }
            }
        }
        catch (Exception exception)
        {
            Brio.Log.Error(exception, "导出 VFX 报告失败");
        }
    }

    private void WriteList(string fileName, string title, List<string> entries, bool keepHeader = false)
    {
        if (entries.Count != 0)
        {
            List<string> list = new List<string>();
            if (!keepHeader)
            {
                list.Add(title);
                list.Add($"# 生成时间: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
                list.Add($"# 数量: {entries.Count}");
                list.Add(string.Empty);
            }
            list.AddRange(entries);
            File.WriteAllLines(Path.Combine(OutputDirectory, fileName), list, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
    }

    private void FlushDebugLog()
    {
        if (string.IsNullOrWhiteSpace(OutputDirectory) || _debugLog.Count == 0)
        {
            return;
        }
        try
        {
            Directory.CreateDirectory(OutputDirectory);
            string[] contents;
            using (_sharedListLock.EnterScope())
            {
                contents = _debugLog.ToArray();
            }
            File.WriteAllLines(Path.Combine(OutputDirectory, "vfx_debug_log.txt"), contents, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
        catch (Exception exception)
        {
            Brio.Log.Error(exception, "写入调试日志失败");
        }
    }

    public override void Dispose()
    {
        _scanCts?.Cancel();
        FlushPendingEncode(200);
        _refNoChar.DisposeAll();
        _refWithChar.DisposeAll();
        _refWithChar.Distances.Clear();
        _cts?.Cancel();
        _cts?.Dispose();
        base.Dispose();
    }
}
