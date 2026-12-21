using System;
using System.IO;
using System.Numerics;
using Brio.Core;
using Brio.Game.Core;
using Brio.Resources;
using Brio.Resources.Extra;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Graphics;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine.Group;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine.Node;
using FFXIVClientStructs.FFXIV.Common.Math;
using FFXIVClientStructs.Interop;
using FFXIVClientStructs.STD;

namespace Brio.Game.WorldObjects.Objects;

public class FurnitureObject : WorldObject
{
    public enum BoundsStatus
    {
        Ok,
        Unavailable,
        NotReady,
        Degenerate
    }

    public readonly record struct BoundsProbe(BoundsStatus Status, System.Numerics.Vector3 Size, System.Numerics.Vector3 Center, int ChildInstances, int ChildrenValid, int ChildrenWithGraphics, int ChildrenInvalidPointers, int ChildrenDegenerate, int ChildrenSkipped, int ChildrenNotReadyModel, bool Truncated, bool DepthLimited)
    {
        public string Describe()
        {
            string text = string.Empty;
            if (Truncated)
            {
                text += $" 已达子实例上限({512})";
            }
            if (DepthLimited)
            {
                text += $" 已达递归深度上限({8})";
            }
            return Status switch
            {
                BoundsStatus.Ok => $"读到有效包围盒（子实例={ChildInstances} 有效={ChildrenValid} 有graphics={ChildrenWithGraphics} 无效={ChildrenInvalidPointers} 未加载={ChildrenNotReadyModel} 跳过={ChildrenSkipped}）{text}",
                BoundsStatus.Unavailable => "读不到指针（不是 FurnitureObject 或 SGL=null）",
                BoundsStatus.Degenerate => $"尺寸为0(退化)（子实例={ChildInstances} 有效={ChildrenValid} 有graphics={ChildrenWithGraphics} 无效={ChildrenInvalidPointers} 未加载={ChildrenNotReadyModel} 退化={ChildrenDegenerate}）{text}",
                _ => $"未就绪(子实例={ChildInstances} 有效={ChildrenValid} 无效={ChildrenInvalidPointers} 未加载={ChildrenNotReadyModel} 有graphics={ChildrenWithGraphics} 跳过={ChildrenSkipped}){text}",
            };
        }
    }

    private struct ChildBoundsScan
    {
        public System.Numerics.Vector3 Min;

        public System.Numerics.Vector3 Max;

        public bool Found;

        public int Visited;

        public int Valid;

        public int WithGraphics;

        public int InvalidPointers;

        public int Degenerate;

        public int Skipped;

        public int NotReadyModel;

        public bool Truncated;

        public bool DepthLimited;
    }

    private enum ChildReadResult
    {
        Ok,
        Degenerate,
        Skipped,
        InvalidPointer,
        NotReady
    }

    private enum GraphicsAppearanceStatus
    {
        Ready,
        NotReady,
        Invalid
    }

    private struct AppearanceApplyStats
    {
        public int Children;

        public int InvalidInstance;

        public int MissingGraphics;

        public int GraphicsNotReady;

        public int GraphicsInvalid;

        public int TransparencyApplied;

        public int StainApplied;

        public int StainSkipped;

        public int ContainerInvalid;

        public int StainInfoInvalid;

        public bool DepthLimited;

        public bool HasProblems
        {
            get
            {
                if (InvalidInstance <= 0 && MissingGraphics <= 0 && GraphicsNotReady <= 0 && GraphicsInvalid <= 0 && StainSkipped <= 0 && ContainerInvalid <= 0 && StainInfoInvalid <= 0)
                {
                    return DepthLimited;
                }
                return true;
            }
        }

        public string Describe(bool ok)
        {
            string value = (DepthLimited ? $" 已达递归深度上限({8})" : string.Empty);
            if (!ok)
            {
                return $"透明度={TransparencyApplied} 染色={StainApplied}（子实例={Children} 指针无效={InvalidInstance} 无graphics={MissingGraphics} 图形未就绪={GraphicsNotReady} 图形无效={GraphicsInvalid} 染色跳过={StainSkipped} 容器无效={ContainerInvalid} 染色表无效={StainInfoInvalid}）{value}";
            }
            return $"透明度={TransparencyApplied} 染色={StainApplied}（子实例={Children} 跳过={InvalidInstance} 图形未就绪={GraphicsNotReady} 图形无效={GraphicsInvalid}）{value}";
        }
    }

    private const int IsReadyVTable = 22;

    private const byte DefaultStainID = 0;

    private readonly SGLService _sGLService;

    private unsafe delegate* unmanaged<SharedGroupLayoutInstance*, byte> _isReady;

    public unsafe SharedGroupLayoutInstance* SGL;

    public bool VsualStateDirty = true;

    private string? _lastSuppressedAppearanceLog;

    private string? _lastVisualStateLog;

    private const int MaxChildDepth = 8;

    private const int MaxChildInstances = 512;

    private const int LayoutInstanceHeaderBytes = 48;

    private const int BoundsResourceOffset = 144;

    private const int BoundsResourceAabbOffset = 352;

    private const int GraphicsProbeBytes = 152;

    private const int ModelResourceHandleOffset = 144;

    private const int ModelResourceDataOffset = 200;

    private const int ModelResourceBoundsPtrOffset = 352;

    private const int GraphicsAppearanceProbeBytes = 208;

    private const int LayoutInstanceVTableProbeBytes = 472;

    private const int DrawObjectVTableProbeBytes = 224;

    private const int SharedGroupAppearanceProbeBytes = 256;

    private const int MaxApplyChildInstances = 65536;

    public bool SuppressNativeAppearance { get; set; }

    public float Transparency { get; private set; }

    public byte StainID { get; private set; }

    public bool IsCustomColor { get; private set; }

    public System.Numerics.Vector4 CustomColor { get; private set; } = System.Numerics.Vector4.One;

    public override WorldObjectType ObjectType => WorldObjectType.Furniture;

    public override string FriendlyName { get; protected set; } = string.Empty;

    public override string FriendlyPath
    {
        get
        {
            if (string.IsNullOrEmpty(field))
            {
                FurnitureDatabase.FurnitureInfo? byPath = GameDataProvider.Instance.FurnitureDatabase.GetByPath(Path);
                if (byPath != null)
                {
                    FriendlyName = byPath.Name;
                }
                return field = System.IO.Path.GetFileNameWithoutExtension(Path);
            }
            return field;
        }
        set;
    }

    public unsafe override nint Address => (nint)SGL;

    public unsafe override bool IsVisible
    {
        get
        {
            if (IsValid)
            {
                return field;
            }
            return false;
        }
        set
        {
            if (IsValid)
            {
                SGL->SetActive(field = value);
            }
            IsDirty = true;
        }
    } = true;

    public FurnitureObject(string path, SGLService sGLService, global::Brio.Core.Transform transform, bool suppressNativeAppearance = false)
    {
        Path = path;
        _sGLService = sGLService;
        SuppressNativeAppearance = suppressNativeAppearance;
        Transform = transform;
        OriginalTransform = Transform;
        Create();
    }

    private unsafe void Create()
    {
        FFXIVClientStructs.FFXIV.Client.LayoutEngine.Transform transform = ToLayoutTransform(Transform);
        SGL = _sGLService.CreateSGL(Path, transform);
        if (IsValid)
        {
            IsDirty = true;
            IPluginLog log = Brio.Log;
            nint sGL = (nint)SGL;
            log.Debug("Created SGL at address: " + ((IntPtr)sGL).ToString("X"));
            nint* sGL2 = *(nint**)SGL;
            if (sGL2 != null)
            {
                _isReady = (delegate* unmanaged<SharedGroupLayoutInstance*, byte>)sGL2[22];
            }
            if (SuppressNativeAppearance)
            {
                LogSuppressedAppearance("Create:SetupStains");
            }
            else
            {
                _sGLService.SetupStains(SGL, 0);
            }
            SGL->SetTransformImpl(&transform);
            if (SuppressNativeAppearance)
            {
                VsualStateDirty = false;
                LogSuppressedAppearance("Create:VisualState");
            }
            else
            {
                VsualStateDirty = true;
                ClearColor();
            }
        }
    }

    public unsafe override void Recreate(string path)
    {
        Destroy();
        Path = path;
        FriendlyPath = string.Empty;
        PathMeta = null;
        SGL = null;
        Create();
    }

    public unsafe bool IsReady()
    {
        if (SGL == null)
        {
            return false;
        }
        if (_isReady != null)
        {
            return _isReady(SGL) != 0;
        }
        return false;
    }

    public (System.Numerics.Vector3 Size, System.Numerics.Vector3 Center)? TryGetEngineBounds()
    {
        BoundsProbe boundsProbe = ProbeEngineBounds();
        if (boundsProbe.Status != BoundsStatus.Ok)
        {
            return null;
        }
        return (boundsProbe.Size, boundsProbe.Center);
    }

    public unsafe BoundsProbe ProbeEngineBounds()
    {
        if (!IsValid || SGL == null)
        {
            return new BoundsProbe(BoundsStatus.Unavailable, default, default, 0, 0, 0, 0, 0, 0, 0, Truncated: false, DepthLimited: false);
        }
        ChildBoundsScan scan = new ChildBoundsScan
        {
            Min = new System.Numerics.Vector3(float.MaxValue),
            Max = new System.Numerics.Vector3(float.MinValue)
        };
        WalkChildBounds(&SGL->Instances, 0, ref scan);
        BoundsStatus status = BoundsStatus.NotReady;
        System.Numerics.Vector3 vector = default;
        System.Numerics.Vector3 vector2 = default;
        if (scan.Found)
        {
            vector = scan.Max - scan.Min;
            vector2 = (scan.Min + scan.Max) * 0.5f;
            status = ((!IsFinite(vector) || !IsFinite(vector2)) ? BoundsStatus.Degenerate : BoundsStatus.Ok);
        }
        else if (scan.Degenerate > 0)
        {
            status = BoundsStatus.Degenerate;
        }
        return new BoundsProbe(status, vector, vector2, scan.Visited, scan.Valid, scan.WithGraphics, scan.InvalidPointers, scan.Degenerate, scan.Skipped, scan.NotReadyModel, scan.Truncated, scan.DepthLimited);
    }

    private unsafe static void WalkChildBounds(ChildNodeContainer* container, int depth, ref ChildBoundsScan scan)
    {
        if (container == null)
        {
            scan.InvalidPointers++;
            return;
        }
        if (depth > 8)
        {
            scan.DepthLimited = true;
            return;
        }
        if (!IsSafeReadableRange((nint)container, sizeof(ChildNodeContainer)))
        {
            scan.InvalidPointers++;
            return;
        }
        StdVector<Pointer<ChildNodeInstance>>* num = &container->Instances;
        nint first = (nint)num->First;
        nint last = (nint)num->Last;
        if (first == 0 || last <= first)
        {
            return;
        }
        nint num2 = (last - first) / sizeof(nint);
        if (num2 <= 0 || num2 > 65536)
        {
            scan.InvalidPointers++;
            return;
        }
        for (long num3 = 0L; num3 < num2; num3++)
        {
            if (scan.Visited >= 512)
            {
                scan.Truncated = true;
                break;
            }
            if (!IsSafeReadableRange(first + (int)(num3 * sizeof(nint)), sizeof(nint)))
            {
                scan.InvalidPointers++;
                continue;
            }
            scan.Visited++;
            ChildNodeInstance* node = *(ChildNodeInstance**)(first + (nint)(num3 * sizeof(nint)));
            if (!TryValidateChildInstance(node, out var instance))
            {
                scan.InvalidPointers++;
                continue;
            }
            ReadChildBounds(instance, ref scan);
            if (instance->Id.Type == InstanceType.SharedGroup)
            {
                SharedGroupLayoutInstance* ptr = (SharedGroupLayoutInstance*)instance;
                nint num4 = (nint)(&ptr->Instances);
                if (!IsSafeReadableRange(num4, sizeof(ChildNodeContainer)))
                {
                    scan.InvalidPointers++;
                }
                else
                {
                    WalkChildBounds((ChildNodeContainer*)num4, depth + 1, ref scan);
                }
            }
        }
    }

    private unsafe static bool TryValidateChildInstance(ChildNodeInstance* node, out ILayoutInstance* instance)
    {
        instance = null;
        if (node == null)
        {
            return false;
        }
        if (!IsSafeReadablePtr((nint)node))
        {
            return false;
        }
        if (!IsSafeReadableRange((nint)(&node->Instance), sizeof(void*)))
        {
            return false;
        }
        ILayoutInstance* instance2 = node->Instance;
        if (instance2 == null)
        {
            return false;
        }
        if (!IsSafeReadableRange((nint)instance2, 48L))
        {
            return false;
        }
        if (!IsSafeReadableRange((nint)(&instance2->Id), 8L))
        {
            return false;
        }
        instance = instance2;
        return true;
    }

    private unsafe static ChildReadResult ReadChildBounds(ILayoutInstance* instance, ref ChildBoundsScan scan)
    {
        if (instance == null)
        {
            scan.InvalidPointers++;
            return ChildReadResult.InvalidPointer;
        }
        if (!IsGeometryInstanceType(instance->Id.Type))
        {
            scan.Skipped++;
            return ChildReadResult.Skipped;
        }
        FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Object* graphics = instance->GetGraphics();
        if (graphics == null)
        {
            scan.InvalidPointers++;
            return ChildReadResult.InvalidPointer;
        }
        scan.WithGraphics++;
        System.Numerics.Vector3 min;
        System.Numerics.Vector3 max;
        switch (TryReadBounds(graphics, out min, out max))
        {
        case ChildReadResult.Ok:
            scan.Min = System.Numerics.Vector3.Min(scan.Min, min);
            scan.Max = System.Numerics.Vector3.Max(scan.Max, max);
            scan.Found = true;
            scan.Valid++;
            return ChildReadResult.Ok;
        case ChildReadResult.Degenerate:
            scan.Degenerate++;
            return ChildReadResult.Degenerate;
        case ChildReadResult.NotReady:
            scan.NotReadyModel++;
            return ChildReadResult.NotReady;
        default:
            scan.InvalidPointers++;
            return ChildReadResult.InvalidPointer;
        }
    }

    private static bool IsGeometryInstanceType(InstanceType type)
    {
        return type == InstanceType.BgPart;
    }

    private unsafe static ChildReadResult TryReadBounds(FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Object* graphics, out System.Numerics.Vector3 min, out System.Numerics.Vector3 max)
    {
        min = default;
        max = default;
        if (graphics == null)
        {
            return ChildReadResult.InvalidPointer;
        }
        if (!IsSafeReadableRange((nint)graphics, Math.Max(sizeof(DrawObject), 152)))
        {
            return ChildReadResult.InvalidPointer;
        }
        nint num = *(nint*)((byte*)graphics + 144);
        if (num == 0)
        {
            return ChildReadResult.NotReady;
        }
        if (!IsSafeReadableRange(num, 352 + sizeof(void*)))
        {
            return ChildReadResult.InvalidPointer;
        }
        nint num2 = *(nint*)(num + 352);
        if (num2 == 0)
        {
            return ChildReadResult.NotReady;
        }
        if (!IsSafeReadableRange(num2, 48L))
        {
            return ChildReadResult.InvalidPointer;
        }
        nint* ptr = *(nint**)graphics;
        if (ptr == null || !IsSafeReadableRange((nint)ptr, sizeof(void*) * 2))
        {
            return ChildReadResult.InvalidPointer;
        }
        OrientedBounds orientedBounds = default;
        ((DrawObject*)graphics)->ComputeOrientedBounds(&orientedBounds);
        FFXIVClientStructs.FFXIV.Common.Math.Vector3 halfExtents = orientedBounds.HalfExtents;
        System.Numerics.Vector3 vector = new System.Numerics.Vector3(MathF.Abs(halfExtents.X), MathF.Abs(halfExtents.Y), MathF.Abs(halfExtents.Z));
        System.Numerics.Vector3 vector2 = new System.Numerics.Vector3(orientedBounds.Transform.M41, orientedBounds.Transform.M42, orientedBounds.Transform.M43);
        if (!IsFinite(vector) || !IsFinite(vector2))
        {
            return ChildReadResult.Degenerate;
        }
        if (vector.LengthSquared() < 1E-06f)
        {
            return ChildReadResult.Degenerate;
        }
        min = vector2 - vector;
        max = vector2 + vector;
        return ChildReadResult.Ok;
    }

    private static bool IsSafeReadablePtr(nint address)
    {
        return NativeMemoryGuard.IsSafeReadablePtr(address);
    }

    private static bool IsSafeReadableRange(nint address, long length)
    {
        return NativeMemoryGuard.IsSafeReadableRange(address, length);
    }

    private static bool IsFinite(System.Numerics.Vector3 value)
    {
        if (float.IsFinite(value.X) && float.IsFinite(value.Y))
        {
            return float.IsFinite(value.Z);
        }
        return false;
    }

    public void SetTransparency(float transparency)
    {
        if (SuppressNativeAppearance)
        {
            LogSuppressedAppearance("SetTransparency");
            return;
        }
        Transparency = Math.Clamp(transparency, 0f, 1f);
        UpdateVisualState();
    }

    public void SetStain(byte stainId)
    {
        if (SuppressNativeAppearance)
        {
            LogSuppressedAppearance("SetStain");
            return;
        }
        StainID = stainId;
        IsCustomColor = false;
        UpdateVisualState();
    }

    public void SetCustomColor(System.Numerics.Vector4 color)
    {
        if (SuppressNativeAppearance)
        {
            LogSuppressedAppearance("SetCustomColor");
            return;
        }
        CustomColor = color.ToOpaqueNormalizedColor();
        IsCustomColor = true;
        UpdateVisualState();
    }

    public void ClearColor()
    {
        if (SuppressNativeAppearance)
        {
            VsualStateDirty = false;
            LogSuppressedAppearance("ClearColor");
            return;
        }
        StainID = 0;
        IsCustomColor = false;
        CustomColor = System.Numerics.Vector4.One;
        UpdateVisualState();
    }

    public bool UpdateVisualState()
    {
        if (SuppressNativeAppearance)
        {
            VsualStateDirty = false;
            LogSuppressedAppearance("UpdateVisualState");
            return true;
        }
        VsualStateDirty = true;
        if (!IsSharedGroupUsable())
        {
            LogVisualState("SGL 未就绪", applied: false);
            return false;
        }
        AppearanceApplyStats stats = default;
        bool flag = TryApplyTransparency(ref stats);
        bool flag2 = TryApplyColor(ref stats);
        bool flag3 = flag & flag2;
        VsualStateDirty = !flag3;
        if (flag3 && !stats.HasProblems)
        {
            return true;
        }
        LogVisualState(stats.Describe(flag3), flag3);
        return flag3;
    }

    private unsafe bool IsSharedGroupUsable()
    {
        SharedGroupLayoutInstance* sGL = SGL;
        if (sGL == null)
        {
            return false;
        }
        if (!IsSafeReadableRange((nint)sGL, 256L))
        {
            return false;
        }
        if (!IsSafeVirtualTablePointer((nint)sGL, sizeof(void*) * 23))
        {
            return false;
        }
        if (_isReady != null)
        {
            return _isReady(sGL) != 0;
        }
        return false;
    }

    private unsafe bool TryApplyTransparency(ref AppearanceApplyStats stats)
    {
        if (SuppressNativeAppearance)
        {
            LogSuppressedAppearance("TryApplyTransparency");
            return false;
        }
        if (!TryGetChildContainer(SGL, ref stats, out var container))
        {
            return false;
        }
        ApplyToChildInstances(container, Transparency, null, ref stats, applyTransparency: true, applyStain: false, 0);
        return stats.TransparencyApplied > 0;
    }

    private unsafe bool TryApplyColor(ref AppearanceApplyStats stats)
    {
        if (SuppressNativeAppearance)
        {
            LogSuppressedAppearance("TryApplyColor");
            return false;
        }
        if (IsCustomColor)
        {
            if (!TryGetChildContainer(SGL, ref stats, out var container))
            {
                return false;
            }
            ByteColor byteColor = CustomColor.ToByteColor();
            ApplyToChildInstances(container, 0f, &byteColor, ref stats, applyTransparency: false, applyStain: true, 0);
            return stats.StainApplied > 0;
        }
        if (TryGetStainInfo(SGL, ref stats, out var stainInfo) && SGL->TryApplyStain(StainID))
        {
            return true;
        }
        if (!TryGetNativeStainColor(stainInfo, StainID, ref stats, out var stainColor))
        {
            return false;
        }
        if (!TryGetChildContainer(SGL, ref stats, out var container2))
        {
            return false;
        }
        ApplyToChildInstances(container2, 0f, &stainColor, ref stats, applyTransparency: false, applyStain: true, 0);
        return stats.StainApplied > 0;
    }

    private unsafe static bool TryGetChildContainer(SharedGroupLayoutInstance* sgl, ref AppearanceApplyStats stats, out ChildNodeContainer* container)
    {
        container = null;
        if (sgl == null)
        {
            stats.ContainerInvalid++;
            return false;
        }
        if (!IsSafeReadableRange((nint)sgl, 256L))
        {
            stats.ContainerInvalid++;
            return false;
        }
        nint num = (nint)(&sgl->Instances);
        if (!IsSafeReadableRange(num, sizeof(ChildNodeContainer)))
        {
            stats.ContainerInvalid++;
            return false;
        }
        if (!HasChildInstances((ChildNodeContainer*)num))
        {
            return false;
        }
        container = (ChildNodeContainer*)num;
        return true;
    }

    private unsafe static bool TryGetStainInfo(SharedGroupLayoutInstance* sgl, ref AppearanceApplyStats stats, out SharedGroupStainInfo* stainInfo)
    {
        stainInfo = null;
        if (sgl == null || !IsSafeReadableRange((nint)sgl, 256L))
        {
            stats.StainInfoInvalid++;
            return false;
        }
        SharedGroupStainInfo* stainInfo2 = sgl->StainInfo;
        if (stainInfo2 == null)
        {
            return false;
        }
        if (!IsSafeReadableRange((nint)stainInfo2, sizeof(SharedGroupStainInfo)))
        {
            stats.StainInfoInvalid++;
            return false;
        }
        stainInfo = stainInfo2;
        return true;
    }

    private unsafe static bool TryGetNativeStainColor(SharedGroupStainInfo* stainInfo, byte chosenStainID, ref AppearanceApplyStats stats, out ByteColor stainColor)
    {
        stainColor = default;
        if (chosenStainID == 0)
        {
            if (stainInfo == null)
            {
                return false;
            }
            if (!IsSafeReadableRange((nint)stainInfo, sizeof(SharedGroupStainInfo)))
            {
                stats.StainInfoInvalid++;
                return false;
            }
            if (stainInfo->DefaultStainIndex == 0)
            {
                return false;
            }
            chosenStainID = stainInfo->DefaultStainIndex;
        }
        ByteColor* objectStainColorByIndex = SharedGroupLayoutInstance.GetObjectStainColorByIndex(chosenStainID);
        if (objectStainColorByIndex == null)
        {
            return false;
        }
        if (!IsSafeReadableRange((nint)objectStainColorByIndex, sizeof(ByteColor)))
        {
            stats.StainInfoInvalid++;
            return false;
        }
        stainColor = *objectStainColorByIndex;
        return true;
    }

    private unsafe static void ApplyToChildInstances(ChildNodeContainer* container, float transparency, ByteColor* stainColor, ref AppearanceApplyStats stats, bool applyTransparency, bool applyStain, int depth)
    {
        if (container == null)
        {
            stats.ContainerInvalid++;
            return;
        }
        if (depth > 8)
        {
            stats.DepthLimited = true;
            return;
        }
        if (!IsSafeReadableRange((nint)container, sizeof(ChildNodeContainer)))
        {
            stats.ContainerInvalid++;
            return;
        }
        StdVector<Pointer<ChildNodeInstance>>* num = &container->Instances;
        nint first = (nint)num->First;
        nint last = (nint)num->Last;
        if (first == 0 || last <= first)
        {
            return;
        }
        nint num2 = (last - first) / sizeof(nint);
        if (num2 <= 0 || num2 > 65536)
        {
            stats.ContainerInvalid++;
            return;
        }
        for (long num3 = 0L; num3 < num2; num3++)
        {
            if (!IsSafeReadableRange(first + (int)(num3 * sizeof(nint)), sizeof(nint)))
            {
                stats.InvalidInstance++;
                continue;
            }
            ChildNodeInstance* node = *(ChildNodeInstance**)(first + (nint)(num3 * sizeof(nint)));
            if (!TryValidateChildInstance(node, out var instance))
            {
                stats.InvalidInstance++;
                continue;
            }
            stats.Children++;
            bool flag = IsSafeVirtualTablePointer((nint)instance, 472);
            if (!flag)
            {
                stats.InvalidInstance++;
            }
            if (applyTransparency && flag)
            {
                FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Object* graphics = instance->GetGraphics();
                if (graphics == null)
                {
                    stats.MissingGraphics++;
                }
                else
                {
                    ApplyTransparency(graphics, transparency, ref stats);
                    FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Object* graphics2 = instance->GetGraphics2();
                    if (graphics2 != null && graphics2 != graphics)
                    {
                        ApplyTransparency(graphics2, transparency, ref stats);
                    }
                }
            }
            if (applyStain && stainColor != null)
            {
                if (flag)
                {
                    instance->ApplyStain(stainColor);
                    stats.StainApplied++;
                }
                else
                {
                    stats.StainSkipped++;
                }
            }
            if (instance->Id.Type == InstanceType.SharedGroup)
            {
                SharedGroupLayoutInstance* ptr = (SharedGroupLayoutInstance*)instance;
                nint num4 = (nint)(&ptr->Instances);
                if (!IsSafeReadableRange(num4, sizeof(ChildNodeContainer)))
                {
                    stats.ContainerInvalid++;
                }
                else
                {
                    ApplyToChildInstances((ChildNodeContainer*)num4, transparency, stainColor, ref stats, applyTransparency, applyStain, depth + 1);
                }
            }
        }
    }

    private unsafe static void ApplyTransparency(FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Object* graphics, float transparency, ref AppearanceApplyStats stats)
    {
        switch (InspectGraphicsForAppearance(graphics))
        {
        case GraphicsAppearanceStatus.Invalid:
            stats.GraphicsInvalid++;
            return;
        case GraphicsAppearanceStatus.NotReady:
            stats.GraphicsNotReady++;
            return;
        }
        ((DrawObject*)graphics)->SetTransparency(transparency);
        ((DrawObject*)graphics)->UpdateMaterials();
        ((DrawObject*)graphics)->UpdateCulling();
        stats.TransparencyApplied++;
    }

    private unsafe static GraphicsAppearanceStatus InspectGraphicsForAppearance(FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Object* graphics)
    {
        if (graphics == null)
        {
            return GraphicsAppearanceStatus.Invalid;
        }
        if (!IsSafeReadableRange((nint)graphics, Math.Max(sizeof(DrawObject), 208)))
        {
            return GraphicsAppearanceStatus.Invalid;
        }
        if (!IsSafeVirtualTablePointer((nint)graphics, 224))
        {
            return GraphicsAppearanceStatus.Invalid;
        }
        nint num = *(nint*)((byte*)graphics + 144);
        if (num == 0)
        {
            return GraphicsAppearanceStatus.NotReady;
        }
        if (!IsSafeReadableRange(num, 352 + sizeof(void*)))
        {
            return GraphicsAppearanceStatus.Invalid;
        }
        if (*(IntPtr*)(num + 200) == (IntPtr)0)
        {
            return GraphicsAppearanceStatus.NotReady;
        }
        if (*(IntPtr*)(num + 352) == (IntPtr)0)
        {
            return GraphicsAppearanceStatus.NotReady;
        }
        return GraphicsAppearanceStatus.Ready;
    }

    private static bool IsSafeVirtualTablePointer(nint instance, int vtableProbeBytes)
    {
        return NativeMemoryGuard.IsSafeVirtualTablePointer(instance, vtableProbeBytes);
    }

    private unsafe static bool HasChildInstances(ChildNodeContainer* container)
    {
        return container->Instances.First != container->Instances.Last;
    }

    private void LogSuppressedAppearance(string caller)
    {
        if (!string.Equals(caller, _lastSuppressedAppearanceLog, StringComparison.Ordinal))
        {
            _lastSuppressedAppearanceLog = caller;
            Brio.Log.Debug($"[Furniture] 原生外观接口已抑制（{caller}）→ 不调引擎 path={Path} SuppressNativeAppearance=true");
        }
    }

    private void LogVisualState(string summary, bool applied)
    {
        if (!string.Equals(summary, _lastVisualStateLog, StringComparison.Ordinal))
        {
            _lastVisualStateLog = summary;
            if (applied)
            {
                Brio.Log.Debug("[Furniture] 外观设置已应用（" + summary + "） path=" + Path);
                return;
            }
            Brio.Log.Debug($"[Furniture] 外观设置跳过/未就绪，不调引擎（{summary}） path={Path} —— 下次会自动重试");
        }
    }

    public unsafe override global::Brio.Core.Transform GetTransform()
    {
        if (!IsValid)
        {
            return Transform;
        }
        return ToBrioTransform(*SGL->GetTransformImpl());
    }

    public unsafe override void SetTransform(global::Brio.Core.Transform transform)
    {
        Transform = transform;
        if (IsValid)
        {
            IsDirty = true;
            FFXIVClientStructs.FFXIV.Client.LayoutEngine.Transform transform2 = ToLayoutTransform(transform);
            SGL->SetTransformImpl(&transform2);
            SGL->Instances.ApplyTransforms();
        }
    }

    private static global::Brio.Core.Transform ToBrioTransform(FFXIVClientStructs.FFXIV.Client.LayoutEngine.Transform transform)
    {
        return new global::Brio.Core.Transform
        {
            Position = transform.Translation,
            Rotation = transform.Rotation,
            Scale = transform.Scale
        };
    }

    private static FFXIVClientStructs.FFXIV.Client.LayoutEngine.Transform ToLayoutTransform(global::Brio.Core.Transform transform)
    {
        return new FFXIVClientStructs.FFXIV.Client.LayoutEngine.Transform
        {
            Translation = transform.Position,
            Rotation = transform.Rotation,
            Scale = transform.Scale
        };
    }

    public unsafe override void Destroy()
    {
        SGL->Deinit();
        _sGLService.DestroySGL(SGL);
    }

    public unsafe override void Dispose()
    {
        if (IsValid)
        {
            Destroy();
        }
        SGL = null;
        GC.SuppressFinalize(this);
    }
}
