using System.Linq;
using Brio.Resources;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Numerics;
using Brio.Capabilities.World;
using Brio.Entities;
using Brio.Entities.Core;
using Brio.UI.Controls.Stateless;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;

namespace Brio.UI.Windows.Specialized;

public class BulkVfxCaptureWindow : Window, IDisposable
{
    private readonly EntityManager _entityManager;

    private string _manualPath = string.Empty;

    private string _txtFilePath = string.Empty;

    private string _captureTestResult = string.Empty;

    private static readonly string[] SpawnModeLabels = ["静态优先（未拍到时尝试角色特效）", "角色特效", "状态特效", "目标特效"];

    public BulkVfxCaptureWindow(EntityManager entityManager)
        : base("Brio 奶龙版 - VFX 批量拍摄")
    {
        Namespace = "brio_bulk_vfx_capture_namespace";
        _entityManager = entityManager;
        Size = new Vector2(900f, 700f);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(480f, 360f),
            MaximumSize = new Vector2(float.MaxValue, float.MaxValue)
        };
        AllowBackgroundBlur = false;
    }

    private BulkVfxCaptureCapability? ResolveCapability()
    {
        Entity? rootEntity = _entityManager.RootEntity;
        if (rootEntity is null)
        {
            return null;
        }
        foreach (Entity child in rootEntity.Children)
        {
            if (child.TryGetCapability<BulkVfxCaptureCapability>(out var capability))
            {
                return capability;
            }
        }
        return null;
    }

    internal bool Busy => ResolveCapability() is { } cap &&
        (cap.IsGenerating || cap.IsCapturingReference || cap.IsDistanceScanning || cap.FreezeTestRunning);

    internal void StopCapture()
    {
        IsOpen = false;
        var cap = ResolveCapability();
        if (cap?.IsGenerating == true) cap.Cancel();
        if (cap?.IsDistanceScanning == true) cap.CancelDistanceScan();
    }

    public override void Draw()
    {
        ImBrio.BlurWindow();
        BulkVfxCaptureCapability? bulkVfxCaptureCapability = ResolveCapability();
        if (bulkVfxCaptureCapability == null)
        {
            ImGui.TextDisabled("批量 VFX 拍摄尚未就绪（实体还未建立）。");
            return;
        }
        if (UIManager.Instance.ThumbnailCaptureBusy)
        {
            ImGui.TextWrapped("另一个拍摄任务正在使用相机，请等它结束后再开始。");
            return;
        }
        using (ImRaii.Disabled(bulkVfxCaptureCapability.IsGenerating || bulkVfxCaptureCapability.IsCapturingReference))
        {
            if (ImGui.BeginTabBar("##vfx_capture_tabs"))
            {
                DrawInputOutputTab(bulkVfxCaptureCapability);
                DrawFramingTab(bulkVfxCaptureCapability);
                DrawRecordingTab(bulkVfxCaptureCapability);
                DrawVariantSearchTab(bulkVfxCaptureCapability);
                DrawEncodingTab(bulkVfxCaptureCapability);
                DrawDistanceScanTab(bulkVfxCaptureCapability);
                DrawAdvancedTab(bulkVfxCaptureCapability);
                ImGui.EndTabBar();
            }
        }
        DrawRunSection(bulkVfxCaptureCapability);
    }

    private void DrawInputOutputTab(BulkVfxCaptureCapability cap)
    {
        if (!ImGui.BeginTabItem("输入输出"))
        {
            return;
        }
        ImBrio.SeparatorText("路径输入");
        ImGui.Text("手动输入路径：");
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X - 75f);
        ImGui.InputText("##vfx_manual_path", ref _manualPath);
        ImGui.SameLine();
        if (ImGui.Button("添加##vfx_add"))
        {
            cap.AddManualPath(_manualPath);
            _manualPath = string.Empty;
        }
        ImGui.Spacing();
        ImGui.Text("从文件导入清单（.txt）：");
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X - 145f);
        ImGui.InputText("##vfx_txt_path", ref _txtFilePath);
        ImGui.SameLine();
        if (ImGui.Button("浏览##vfx_browse_txt"))
        {
            UIManager.Instance.FileDialogManager.OpenFileDialog("选择路径清单", "文本文件 (*.txt){.txt}", (bool success, List<string> paths) =>
            {
                if (success && paths.Count == 1)
                {
                    _txtFilePath = paths[0];
                }
            }, 1);
        }
        ImGui.SameLine();
        using (ImRaii.Disabled(string.IsNullOrWhiteSpace(_txtFilePath) || !File.Exists(_txtFilePath)))
        {
            if (ImGui.Button("导入##vfx_import_txt"))
            {
                cap.LoadPathsFromFile(_txtFilePath);
            }
        }
        ImGui.Spacing();
        using (ImRaii.Disabled(cap.IsGenerating || cap.IsCapturingReference))
        {
            if (ImGui.Button("从游戏目录导入全部特效路径"))
                cap.AddPaths(GameDataProvider.Instance.PathDatabase.Vfx.Paths.Select(item => item.Path));
            if (ImGui.Button("导入待补图的特效"))
                cap.AddPaths(GameDataProvider.Instance.PathDatabase.MissingPreviewPaths);
            ImBrio.AttachToolTip("来自 XIV-preview 2026-11-06 的缺图清单。仅追加到清单，尚未开始拍摄。");
            CapturePathList.Draw(cap.Paths, cap.RemovePath);
        }
        if (ImGui.Button("清空清单##vfx_clear"))
        {
            cap.ClearPaths();
        }
        ImGui.Spacing();
        ImBrio.SeparatorText("输出文件夹");
        string buf = cap.OutputDirectory;
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X - 75f);
        if (ImGui.InputText("##vfx_output_dir", ref buf))
        {
            cap.OutputDirectory = buf;
        }
        ImGui.SameLine();
        if (ImGui.Button("浏览##vfx_browse_out"))
        {
            UIManager.Instance.FileDialogManager.OpenFolderDialog("选择输出文件夹", (bool success, string path) =>
            {
                if (success)
                {
                    cap.OutputDirectory = path;
                }
            }, null);
        }
        ImGui.Spacing();
        ImBrio.SeparatorText("输出文件名");
        string buf2 = cap.OutputNameListFile;
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X - 75f);
        if (ImGui.InputText("##vfx_name_list", ref buf2))
        {
            cap.OutputNameListFile = buf2;
        }
        ImGui.SameLine();
        if (ImGui.Button("浏览##vfx_browse_names"))
        {
            UIManager.Instance.FileDialogManager.OpenFileDialog("选择命名基准清单（avfx 全量清单）", "文本文件 (*.txt){.txt}", (bool success, List<string> paths) =>
            {
                if (success && paths.Count == 1)
                {
                    cap.OutputNameListFile = paths[0];
                }
            }, 1);
        }
        ImBrio.AttachToolTip("重名判定按这张全量清单算，不是按本批加载的路径：\n52,961 条要分十几批跑，按子集算的话同一个 vw0002 在不同批次会拿到不同名字，两批之间照样互相覆盖。\n文件不存在时退回本批路径，并在日志里警告。");
        ImGui.TextDisabled("重名时：基础名 → 区分段（w0101_b0019_vw0002）→ 哈希；对照表写 vfx_names.txt");
        BulkVfxCaptureCapability.VfxOutputNameMode outputNameMode = cap.OutputNameMode;
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X);
        if (ImGui.BeginCombo("##vfx_name_mode", BulkVfxCaptureCapability.DescribeNameMode(outputNameMode)))
        {
            BulkVfxCaptureCapability.VfxOutputNameMode[] array = new BulkVfxCaptureCapability.VfxOutputNameMode[3]
            {
                BulkVfxCaptureCapability.VfxOutputNameMode.ShortestUnique,
                BulkVfxCaptureCapability.VfxOutputNameMode.FullPathWhenDuplicate,
                BulkVfxCaptureCapability.VfxOutputNameMode.FullPathAlways
            };
            foreach (BulkVfxCaptureCapability.VfxOutputNameMode vfxOutputNameMode in array)
            {
                if (ImGui.Selectable(BulkVfxCaptureCapability.DescribeNameMode(vfxOutputNameMode) + "##vfx_name_mode_item", vfxOutputNameMode == outputNameMode))
                {
                    cap.OutputNameMode = vfxOutputNameMode;
                }
            }
            ImGui.EndCombo();
        }
        ImBrio.AttachToolTip("最短唯一（默认）：不重名用基础名，重名用区分段\n    vw0002 → w0101_b0019_vw0002\n重名时用完整路径：不重名的还是基础名，重名的用整条路径（段间用 ~ 分隔）\n    vw0002 → chara~weapon~w0101~obj~body~b0019~vfx~eff~vw0002\n全部用完整路径：每个文件的名字就是它的完整路径（看名字不用查表）\n分隔符用 ~：实测在 296,133 个路径段里出现 0 次，所以文件名能唯一还原成原路径\n（用下划线不行 —— 段自己就带 _，如 01_roc_r2，展平后分不清哪里是目录边界）\n实测展开后最长 69 字符（中位 40），离 Windows 260 上限很远。\n三种模式都保证一条路径一个唯一文件名。");
        ImGui.Spacing();
        ImBrio.SeparatorText("输出尺寸");
        int data = cap.OutputSize;
        ImGui.SetNextItemWidth(120f);
        if (ImGui.InputInt("输出边长(px)##vfx_outsize", ref data))
        {
            cap.OutputSize = Math.Clamp(data, 0, 2048);
        }
        ImBrio.AttachToolTip("0 = 原尺寸；缩图可显著减小体积");
        ImGui.Spacing();
        ImBrio.SeparatorText("生成选项");
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X * 0.45f);
        int currentItem = (int)cap.SpawnMode;
        if (ImGui.Combo("生成模式##vfx_spawn_mode", ref currentItem, SpawnModeLabels, SpawnModeLabels.Length))
        {
            cap.SpawnMode = (BulkVfxSpawnMode)Math.Clamp(currentItem, 0, SpawnModeLabels.Length - 1);
        }
        ImBrio.AttachToolTip("静态优先 = 改动前的既有行为；角色特效 / 状态特效会直接挂到目标角色身上拍，\n取景、角度、录制、编码全部沿用同一套流程。");
        BulkVfxSpawnMode spawnMode = cap.SpawnMode;
        if (spawnMode != BulkVfxSpawnMode.StaticThenActorFallback)
        {
            ImGui.SameLine();
            ImU8String text3 = new ImU8String(5, 1);
            text3.AppendLiteral("目标角色：");
            text3.AppendFormatted(cap.ActorVfxTargetName);
            ImGui.TextDisabled(text3);
            ImBrio.AttachToolTip("角色特效 / 状态特效必须绑定一个真实角色；默认使用本地玩家。");
        }
        bool v = cap.HideBrioOnGenerate;
        if (ImGui.Checkbox("生成时隐藏 Brio 界面##vfx_hide_brio", ref v))
        {
            cap.HideBrioOnGenerate = v;
        }
        using (ImRaii.Disabled(cap.SpawnMode != BulkVfxSpawnMode.StaticThenActorFallback))
        {
            bool v2 = cap.AllowActorFallback;
            if (ImGui.Checkbox("静态拍不到时回退为角色特效##vfx_actor_fallback", ref v2))
            {
                cap.AllowActorFallback = v2;
            }
            ImBrio.AttachToolTip("需要角色的特效会自动改挂到本地角色身上再拍一次");
        }
        bool v3 = cap.UseDiffBoundsFallback;
        if (ImGui.Checkbox("包围盒缺失时用画面差值兜底取景##vfx_diff_fallback", ref v3))
        {
            cap.UseDiffBoundsFallback = v3;
        }
        ImGui.Spacing();
        ImBrio.SeparatorText("对照组（不含特效的参考帧）");
        ImGui.TextColored(cap.HasReferenceImages ? new Vector4(0.5f, 1f, 0.5f, 1f) : new Vector4(1f, 0.5f, 0.5f, 1f), cap.HasReferenceImages ? $"无人物参考帧：已就绪（静态特效用，{cap.CameraAngles.Count} 个角度）" : "无人物参考帧：尚未采集（静态特效的可见性判定将被跳过）");
        ImGui.TextColored(cap.HasReferenceImagesWithActor ? new Vector4(0.5f, 1f, 0.5f, 1f) : new Vector4(1f, 0.5f, 0.5f, 1f), cap.HasReferenceImagesWithActor ? $"有人物参考帧：已就绪（角色特效用，{cap.ActorReferenceFrameCount} 档距离 {FormatDistances(cap.ActorReferenceDistances)}）" : $"有人物参考帧：尚未采集（角色特效将与「固定 {cap.ActorVfxFramingDistances.Length} 档距离」逐档对照，缺档时退化为抓帧弱判据）");
        ImBrio.AttachToolTip($"绑定角色（角色 / 状态 / 目标）特效的对照组：采集时角度固定、只遍历固定 {cap.ActorVfxFramingDistances.Length} 档距离（{FormatDistances(cap.ActorVfxFramingDistances)} 米）");
        Vector2? actorVfxCapturedAngle = cap.ActorVfxCapturedAngle;
        if (actorVfxCapturedAngle.HasValue)
        {
            Vector2 valueOrDefault = actorVfxCapturedAngle.GetValueOrDefault();
            Vector4 col = new Vector4(0.6f, 0.9f, 1f, 1f);
            ImU8String text4 = new ImU8String(26, 2);
            text4.AppendLiteral("角色特效拍摄角度：");
            text4.AppendFormatted(valueOrDefault.X * (180f / (float)Math.PI), "F2");
            text4.AppendLiteral("° / ");
            text4.AppendFormatted(valueOrDefault.Y * (180f / (float)Math.PI), "F2");
            text4.AppendLiteral("°（来源=参考帧采集）");
            ImGui.TextColored(in col, text4);
        }
        else
        {
            ImGui.TextColored(new Vector4(1f, 0.8f, 0.5f, 1f), "角色特效拍摄角度：尚未采集（使用属性角度 ActorVfxYaw/PitchRadians）");
        }
        ImBrio.AttachToolTip("任务B：优先用「采集参考帧（有人物）」时读到的当前相机角度；\n没有采集过才退回属性里的弧度角度。");
        using (ImRaii.Disabled(cap.IsGenerating || cap.IsCapturingReference))
        {
            float x = (ImGui.GetContentRegionAvail().X - ImGui.GetStyle().ItemSpacing.X) * 0.5f;
            if (ImGui.Button("采集参考帧##vfx_ref", new Vector2(x, 0f)))
            {
                _ = cap.CaptureReferenceImagesAsync();
            }
            ImBrio.AttachToolTip("无人物那套：按角度表逐个角度拍空白场景（静态特效用）");
            ImGui.SameLine();
            using (ImRaii.Disabled(string.IsNullOrWhiteSpace(cap.OutputDirectory)))
            {
                if (ImGui.Button("从磁盘载入##vfx_load_ref", new Vector2(x, 0f)))
                {
                    cap.LoadReferenceImagesFromDisk();
                    cap.LoadActorReferenceImagesFromDisk();
                }
            }
            if (ImGui.Button("采集参考帧（有人物）##vfx_ref_char", new Vector2(ImGui.GetContentRegionAvail().X, 0f)))
            {
                _ = cap.CaptureActorReferenceImagesAsync();
            }
            ImBrio.AttachToolTip("有人物那套：先确保角色可见，再把相机角度固定为「采集开始时读到的当前相机角度」，" + $"只遍历固定 {cap.ActorVfxFramingDistances.Length} 档距离（{FormatDistances(cap.ActorVfxFramingDistances)} 米，不换角度）。\n" + "每一档拍 1 张、不做缩短重试 → 一共 6 张 reference_char_dXX_*.png。\n正式拍摄 角色特效时也遍历同样这几档：每档各录一段 → 用现有评分取最高分那段定稿。");
        }
        if (cap.IsCapturingReference)
        {
            ImGui.TextUnformatted("正在采集参考帧，请稍候……");
        }
        ImGui.EndTabItem();
    }

    private static string FormatDistances(IReadOnlyList<float> distances)
    {
        if (distances == null || distances.Count == 0)
        {
            return "(无)";
        }
        List<string> list = new List<string>(distances.Count);
        for (int i = 0; i < distances.Count; i++)
        {
            list.Add(distances[i].ToString("F1", CultureInfo.InvariantCulture));
        }
        return string.Join("/", list);
    }

    private void DrawFramingTab(BulkVfxCaptureCapability cap)
    {
        if (ImGui.BeginTabItem("取景与构图"))
        {
            ImBrio.SeparatorText("取景参数");
            float v = cap.FillRatio * 100f;
            ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X - 130f);
            if (ImGui.SliderFloat("包围盒起始比例##vfx_fill", ref v, 0f, 100f, "%.0f%%"))
            {
                cap.FillRatio = v / 100f;
            }
            ImBrio.AttachToolTip("引擎包围盒的起始猜测（0.35 是实测好看的档）；真正的构图由同页「内容占输出比例」按实际画面收敛");
            bool v2 = cap.AllowCameraDistanceChange;
            if (ImGui.Checkbox("允许修改相机距离##vfx_allowzoom", ref v2))
            {
                cap.AllowCameraDistanceChange = v2;
            }
            ImBrio.AttachToolTip("开启会改变特效外观！仅角色特效取景需要（它们不能缩放）\n关闭时：只平移相机 / 换角度 / 缩放特效本体，距离保持你设定的值");
            if (v2)
            {
                ImGui.TextColored(new Vector4(1f, 0.6f, 0.2f, 1f), "会改变特效外观！仅角色特效取景需要（它们不能缩放）");
            }
            Vector3 value = cap.CenterOffset;
            if (ImBrio.DragFloat3("中心偏移##vfx_center_offset", ref value, 0.01f).didChange)
            {
                cap.CenterOffset = value;
            }
            ImGui.Spacing();
            ImBrio.SeparatorText("角度探测");
            bool v3 = cap.AutoProbeAngles;
            if (ImGui.Checkbox("自动探测最佳角度##vfx_autoprobe", ref v3))
            {
                cap.AutoProbeAngles = v3;
            }
            ImBrio.AttachToolTip("先快速试拍几个方向，选“实体面积最大”的那个（正对镜头=面积最大）");
            int data = cap.MaxAngleProbes;
            ImGui.SetNextItemWidth(120f);
            if (ImGui.InputInt("最多试拍角度数##vfx_maxprobes", ref data))
            {
                cap.MaxAngleProbes = Math.Clamp(data, 0, 12);
            }
            ImBrio.AttachToolTip("每个试拍只读一两帧，很便宜；够清楚会提前停");
            int data2 = cap.MaxCompositionRetryAngles;
            ImGui.SetNextItemWidth(120f);
            if (ImGui.InputInt("构图换角度次数##vfx_compangles", ref data2))
            {
                cap.MaxCompositionRetryAngles = Math.Clamp(data2, 0, 18);
            }
            ImBrio.AttachToolTip("重缩放后构图仍不理想时，最多再换几个角度重拍");
            ImGui.Spacing();
            ImBrio.SeparatorText("输出构图归一化");
            bool v4 = cap.NormalizeOutputComposition;
            if (ImGui.Checkbox("内容居中并统一占比##vfx_normalizecomp", ref v4))
            {
                cap.NormalizeOutputComposition = v4;
            }
            ImBrio.AttachToolTip("按录到的内容裁切：太小的放大、太大的缩小，一律摆正中间");
            float v5 = cap.CompositionTargetShare * 100f;
            ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X - 150f);
            if (ImGui.SliderFloat("内容占输出比例##vfx_compshare", ref v5, 20f, 100f, "%.0f%%"))
            {
                cap.CompositionTargetShare = v5 / 100f;
            }
            ImBrio.AttachToolTip("70% 左右比较好看");
            int data3 = cap.MinCompositionCropSize;
            ImGui.SetNextItemWidth(120f);
            if (ImGui.InputInt("最小裁切边长##vfx_mincrop", ref data3))
            {
                cap.MinCompositionCropSize = Math.Clamp(data3, 16, 2048);
            }
            ImBrio.AttachToolTip("再小就会把源像素放大到糊；输出裁切只放大不缩小、绝不补黑边");
            ImGui.Spacing();
            ImBrio.SeparatorText("构图重缩放（动特效，不动画面）");
            float v6 = cap.CompositionReframeLargeFactor;
            ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X - 150f);
            if (ImGui.SliderFloat("过大倍数（相对目标）##vfx_reframemax", ref v6, 1f, 2.5f, "×%.2f"))
            {
                cap.CompositionReframeLargeFactor = v6;
            }
            ImBrio.AttachToolTip($"超过就缩小特效后重录（目标内容占画面 {cap.ContentTarget * 100f:F0}%）");
            float v7 = cap.CompositionReframeSmallFactor;
            ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X - 150f);
            if (ImGui.SliderFloat("过小倍数（相对目标）##vfx_reframemin", ref v7, 0.2f, 1f, "×%.2f"))
            {
                cap.CompositionReframeSmallFactor = v7;
            }
            ImBrio.AttachToolTip("低于就放大特效后重录（放大能增加源像素＝更清晰）");
            float v8 = (float)cap.SolidThresholdBias;
            ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X - 150f);
            if (ImGui.SliderFloat("实体判定偏置##vfx_solidbias", ref v8, -0.5f, 1.5f, "%.2f"))
            {
                cap.SolidThresholdBias = v8;
            }
            ImBrio.AttachToolTip("负数=把更多像素算作实体；雾气被误当实体时调小");
            ImGui.EndTabItem();
        }
    }

    private void DrawRecordingTab(BulkVfxCaptureCapability cap)
    {
        if (!ImGui.BeginTabItem("录制"))
        {
            return;
        }
        ImBrio.SeparatorText("动态预览（动画 WebP）");
        int data = cap.TargetFps;
        ImGui.SetNextItemWidth(120f);
        if (ImGui.InputInt("目标帧率##vfx_fps", ref data))
        {
            cap.TargetFps = Math.Clamp(data, 5, 60);
        }
        ImBrio.AttachToolTip("实际帧率受截图耗时限制");
        int data2 = cap.MaxLoopSeconds;
        ImGui.SetNextItemWidth(120f);
        if (ImGui.InputInt("最长录制(秒)##vfx_maxsec", ref data2))
        {
            cap.MaxLoopSeconds = Math.Clamp(data2, 1, 30);
        }
        ImBrio.AttachToolTip("只在「不知道时长」时用；知道时长就按真实寿命录");
        ImGui.Spacing();
        ImBrio.SeparatorText("时长表");
        if (cap.KnownDurationCount > 0)
        {
            ImGui.TextColored(new Vector4(0.4f, 0.9f, 0.4f, 1f), cap.DurationTableIsExternalFile ? $"时长表：使用外部文件 {cap.KnownDurationCount} 条" : $"时长表：已内嵌 {cap.KnownDurationCount} 条");
        }
        else
        {
            ImGui.TextDisabled("时长表：未载入（点击开始拍摄时读取）");
        }
        if (cap.KnownDurationCount > 0 && cap.TimelineEstimateCount > 0)
            ImGui.TextDisabled($"另有 {cap.TimelineEstimateCount:N0} 条国服时间轴估算，仅用于预计耗时，不限制录制长度。");
        if (ImGui.TreeNode("使用外部时长表"))
        {
            string buf = cap.VfxDurationTablePath;
            ImGui.SetNextItemWidth(320f);
            if (ImGui.InputTextWithHint("##vfx_durtable", "外部 AVFX 时长表 csv（留空=使用内嵌表）", ref buf))
            {
                cap.VfxDurationTablePath = buf;
            }
            ImGui.SameLine();
            if (ImGui.Button("选择##vfx_durtable_pick"))
            {
                UIManager.Instance.FileDialogManager.OpenFileDialog("选择 AVFX 时长表", "CSV 文件 (*.csv){.csv}", (bool success, List<string> paths) =>
                {
                    if (success && paths.Count == 1)
                    {
                        cap.VfxDurationTablePath = paths[0];
                    }
                }, 1);
            }
            ImGui.TextDisabled("留空 = 使用内嵌时长表；填了则在开始拍摄时优先读这个文件");
            ImGui.TreePop();
        }
        ImGui.Spacing();
        if (ImGui.CollapsingHeader("时长与录制上限##vfx_lifecap"))
        {
            float v = cap.LifeCapMarginRatio;
            ImGui.SetNextItemWidth(120f);
            if (ImGui.SliderFloat("寿命余量倍数##vfx_lifemargin", ref v, 1f, 3f, "%.2fx"))
            {
                cap.LifeCapMarginRatio = v;
            }
            ImBrio.AttachToolTip("录制上限 = 真实寿命 × 该倍数 + 固定余量，保证首尾都录全");
            int v2 = cap.LifeCapPadMs;
            ImGui.SetNextItemWidth(120f);
            if (ImGui.SliderInt("固定余量(毫秒)##vfx_lifepad", ref v2, 0, 2000))
            {
                cap.LifeCapPadMs = v2;
            }
            int v3 = cap.MaxLifeCapSeconds;
            ImGui.SetNextItemWidth(120f);
            if (ImGui.SliderInt("最长录制上限(秒)##vfx_lifemax", ref v3, 2, 40))
            {
                cap.MaxLifeCapSeconds = v3;
            }
            ImBrio.AttachToolTip("超过它的长特效只录前一段（默认 2 秒 = 比较片段的上限）");
            int v4 = cap.FinalRecordSeconds;
            ImGui.SetNextItemWidth(120f);
            if (ImGui.SliderInt("定稿录制上限(秒)##vfx_finalsec", ref v4, 1, 30))
            {
                cap.FinalRecordSeconds = v4;
            }
            ImBrio.AttachToolTip("最终成片按正常速度录，超过它直接截断（默认 3 秒；0 = 跟随上面的上限）");
            int v5 = cap.MaxLifeRecordFrames;
            ImGui.SetNextItemWidth(120f);
            if (ImGui.SliderInt("长特效最大帧数##vfx_longframes", ref v5, 60, 600))
            {
                cap.MaxLifeRecordFrames = v5;
            }
            float num = MathF.Min(cap.TargetFps, (float)cap.MaxLifeRecordFrames * 1f / MathF.Max(1f, cap.MaxLifeCapSeconds));
            ImBrio.AttachToolTip($"长特效约按 {num:F1} 帧/秒采样：{cap.MaxLifeRecordFrames} 帧 ÷ {num:F1} ≈ {(float)cap.MaxLifeRecordFrames / MathF.Max(0.1f, num):F0} 秒，要盖住上限就得够多帧");
        }
        int v6 = cap.ShortLifeRestartMs;
        ImGui.SetNextItemWidth(120f);
        if (ImGui.SliderInt("寿命未知时重生成阈值(ms)##vfx_shortlife", ref v6, 0, 8000))
        {
            cap.ShortLifeRestartMs = v6;
        }
        ImBrio.AttachToolTip("时长表里查不到寿命的路径，实例跑过这么久就先重新生成一次");
        ImGui.Spacing();
        bool v7 = cap.RestartBeforeEachRecording;
        if (ImGui.Checkbox("每段录制前重新生成特效##vfx_restarteach", ref v7))
        {
            cap.RestartBeforeEachRecording = v7;
        }
        if (v7)
        {
            ImGui.SameLine();
            float v8 = cap.RestartLifeFraction;
            ImGui.SetNextItemWidth(120f);
            if (ImGui.SliderFloat("跑过多少寿命就重来##vfx_restartfrac", ref v8, 0f, 1f, (v8 <= 0.001f) ? "每次" : "%.2f"))
            {
                cap.RestartLifeFraction = v8;
            }
            ImBrio.AttachToolTip("0=每次录制前都重新生成（换角度/位置/距离/大小都算）；代价约 0.45 秒/次");
        }
        int data3 = cap.MaxRecordFrames;
        ImGui.SetNextItemWidth(120f);
        if (ImGui.InputInt("单条帧数上限##vfx_maxframes", ref data3))
        {
            cap.MaxRecordFrames = Math.Clamp(data3, 8, 600);
        }
        ImBrio.AttachToolTip("防止循环判不出来时录出 200+ 帧、耗时成倍");
        ImGui.Spacing();
        ImBrio.SeparatorText("冻结时间轴采样（实验）");
        bool v9 = cap.FreezeTimelineSampling;
        if (ImGui.Checkbox("冻结时间轴采样（实验）##vfx_freezeseek", ref v9))
        {
            cap.FreezeTimelineSampling = v9;
        }
        ImBrio.AttachToolTip("默认关闭。开启后先试「把时间轴冻结到指定帧再逐帧抓图」；任何一步失败会自动回退为实时录制（每条路径只警告一次）");
        ImGui.BeginDisabled(cap.FreezeTestRunning || cap.IsGenerating);
        if (ImGui.Button("测试冻结抓帧##vfx_freezetest"))
        {
            cap.StartFreezeTest();
        }
        ImBrio.AttachToolTip($"把当前路径的特效冻结到第 {cap.FreezeTestFrame} 帧抓一张，存到「输出目录/vfx_debug/freeze_test.png」（不接入正式拍摄流程）");
        ImGui.EndDisabled();
        if (string.IsNullOrEmpty(cap.FreezeTestResult))
        {
            ImGui.TextDisabled("冻结测试：尚未测试");
        }
        else
        {
            bool flag = cap.FreezeTestResult.StartsWith("成功", StringComparison.Ordinal);
            using (ImRaii.PushColor(ImGuiCol.Text, flag ? new Vector4(0.4f, 0.9f, 0.4f, 1f) : new Vector4(1f, 0.6f, 0.2f, 1f)))
            {
                ImU8String text = new ImU8String(5, 1);
                text.AppendLiteral("冻结测试：");
                text.AppendFormatted(cap.FreezeTestResult);
                ImGui.TextWrapped(text);
            }
        }
        ImGui.EndTabItem();
    }

    private void DrawVariantSearchTab(BulkVfxCaptureCapability cap)
    {
        if (!ImGui.BeginTabItem("变体搜索"))
        {
            return;
        }
        ImBrio.SeparatorText("变体录制");
        bool v = cap.RecordEveryVariant;
        if (ImGui.Checkbox("每个变体都完整录制并评分，取最高分##vfx_everyvariant", ref v))
        {
            cap.RecordEveryVariant = v;
        }
        if (v)
        {
            bool v2 = cap.StopWhenScoreGoodEnough;
            ImGui.SameLine();
            if (ImGui.Checkbox("分数够好就提前结束##vfx_stopearly", ref v2))
            {
                cap.StopWhenScoreGoodEnough = v2;
            }
        }
        int data = cap.MaxAngleAttempts;
        ImGui.SetNextItemWidth(120f);
        if (ImGui.InputInt("完整录制的角度数##vfx_maxangles", ref data))
        {
            cap.MaxAngleAttempts = Math.Clamp(data, 1, 20);
        }
        ImBrio.AttachToolTip("每个角度都完整录一段再比分数；20 个角度单条会录 20 段（很慢）");
        if (v && ImGui.TreeNode("变体搜索范围##vfx_varianttree"))
        {
            int v3 = cap.MaxScaleVariants;
            ImGui.SetNextItemWidth(120f);
            if (ImGui.SliderInt("缩放变体数##vfx_scalevariants", ref v3, 0, 4))
            {
                cap.MaxScaleVariants = v3;
            }
            ImBrio.AttachToolTip("在最高分的角度上再试几次缩小/放大（角色特效不能缩放，会自动跳过）");
            int v4 = cap.MaxPanVariants;
            ImGui.SetNextItemWidth(120f);
            if (ImGui.SliderInt("相机位置变体数##vfx_panvariants", ref v4, 0, 2))
            {
                cap.MaxPanVariants = v4;
            }
            ImBrio.AttachToolTip("0=不试；2=相机原始位置与越过中心各录一段");
            float v5 = cap.VariantScaleStep;
            ImGui.SetNextItemWidth(120f);
            if (ImGui.SliderFloat("缩放步长##vfx_scalestep", ref v5, 1.1f, 2.5f, "%.2fx"))
            {
                cap.VariantScaleStep = v5;
            }
            int num = cap.MaxAngleAttempts + cap.MaxScaleVariants + cap.MaxPanVariants;
            Vector4 col = new Vector4(1f, 0.75f, 0.3f, 1f);
            ImU8String text = new ImU8String(40, 5);
            text.AppendLiteral("每条路径最多录 ");
            text.AppendFormatted(num);
            text.AppendLiteral(" 段（");
            text.AppendFormatted(cap.MaxAngleAttempts);
            text.AppendLiteral(" 角度 + ");
            text.AppendFormatted(cap.MaxScaleVariants);
            text.AppendLiteral(" 缩放 + ");
            text.AppendFormatted(cap.MaxPanVariants);
            text.AppendLiteral(" 位置），录制时间约为现在的 ");
            text.AppendFormatted((float)num / 2f, "F1");
            text.AppendLiteral(" 倍");
            ImGui.TextColored(in col, text);
            ImGui.TreePop();
        }
        ImGui.Spacing();
        ImBrio.SeparatorText("加速比较");
        bool v6 = cap.FastCompareRecordings;
        if (ImGui.Checkbox("比较阶段把特效加速（快很多）##vfx_fastcompare", ref v6))
        {
            cap.FastCompareRecordings = v6;
        }
        ImBrio.AttachToolTip("只影响打分用的比较片段；最终成片始终按正常速度重录");
        if (v6)
        {
            int v7 = cap.FastCompareFrames;
            ImGui.SetNextItemWidth(120f);
            if (ImGui.SliderInt("比较片段帧数##vfx_fastframes", ref v7, 8, 120))
            {
                cap.FastCompareFrames = v7;
            }
            double value = (double)cap.FastCompareFrames / Math.Max(1.0, cap.EstimatedCaptureFps);
            ImBrio.AttachToolTip($"约 {value:F2} 秒墙钟；帧数越少越快、打分采样越粗（1 秒特效只能靠这个变快）");
            int v8 = cap.FastSearchMinLifeMs;
            ImGui.SetNextItemWidth(120f);
            if (ImGui.SliderInt("加速门槛(ms)##vfx_fastminlife", ref v8, 0, 10000))
            {
                cap.FastSearchMinLifeMs = v8;
            }
            ImBrio.AttachToolTip("寿命短于它就不加速（本来就只占十几帧，加速没意义）");
        }
        ImGui.EndTabItem();
    }

    private void DrawEncodingTab(BulkVfxCaptureCapability cap)
    {
        if (!ImGui.BeginTabItem("编码"))
        {
            return;
        }
        ImBrio.SeparatorText("WebP 编码");
        float v = cap.WebpQuality;
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X - 120f);
        if (ImGui.SliderFloat("WebP 质量##vfx_quality", ref v, 0f, 100f, "%.0f"))
        {
            cap.WebpQuality = v;
        }
        int data = cap.WebpMethod;
        ImGui.SetNextItemWidth(120f);
        if (ImGui.InputInt("编码档位(-m)##vfx_webpmethod", ref data))
        {
            cap.WebpMethod = Math.Clamp(data, 0, 6);
        }
        ImBrio.AttachToolTip("0~6；越大越小越慢。默认 6（实测 -m 4 慢一倍但只省 1~2% 体积）");
        bool v2 = cap.WebpLossless;
        if (ImGui.Checkbox("无损模式##vfx_lossless", ref v2))
        {
            cap.WebpLossless = v2;
        }
        ImBrio.AttachToolTip("无损体积约为有损的 2 倍");
        int data2 = cap.MaxConcurrentEncodes;
        ImGui.SetNextItemWidth(120f);
        if (ImGui.InputInt("并行编码条数##vfx_parallelencode", ref data2))
        {
            cap.MaxConcurrentEncodes = Math.Clamp(data2, 1, 6);
        }
        ImBrio.AttachToolTip("img2webp 是单线程：同时开 2~3 条能直接缩短等待（已是低优先级，不抢游戏）");
        ImGui.Spacing();
        ImBrio.SeparatorText("MP4 / NVENC");
        bool v3 = cap.UseMp4Output;
        if (ImGui.Checkbox("输出 MP4（GPU/NVENC，快几十倍）##vfx_usemp4", ref v3))
        {
            cap.UseMp4Output = v3;
        }
        if (v3)
        {
            ImGui.SameLine();
            if (cap.ResolveFfmpegPath() != null)
            {
                Vector4 col = new Vector4(0.4f, 0.9f, 0.4f, 1f);
                ImU8String text = new ImU8String(10, 1);
                text.AppendLiteral("ffmpeg ✓  ");
                text.AppendFormatted(Path.GetFileName(Path.GetDirectoryName(cap.ResolveFfmpegPath())));
                ImGui.TextColored(in col, text);
            }
            else
            {
                Vector4 col = new Vector4(1f, 0.45f, 0.45f, 1f);
                ImU8String text2 = new ImU8String(11, 1);
                text2.AppendLiteral("找不到 ffmpeg：");
                text2.AppendFormatted(cap.FfmpegPath);
                ImGui.TextColored(in col, text2);
            }
            int v4 = cap.Mp4Quality;
            ImGui.SetNextItemWidth(120f);
            if (ImGui.SliderInt("MP4 质量(-cq)##vfx_mp4cq", ref v4, 12, 35))
            {
                cap.Mp4Quality = v4;
            }
            ImBrio.AttachToolTip("越小画质越好（默认 19 ≈ 视觉无损）；NVENC 失败会自动退回 CPU x264");
        }
        ImGui.Spacing();
        ImBrio.SeparatorText("编码器");
        string buf = cap.EncoderPath;
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X - 90f);
        if (ImGui.InputTextWithHint("##vfx_encoder", "留空自动探测 img2webp", ref buf))
        {
            cap.EncoderPath = buf;
        }
        ImGui.SameLine();
        if (ImGui.Button("选择##vfx_pick_encoder"))
        {
            UIManager.Instance.FileDialogManager.OpenFileDialog("选择 img2webp.exe", "可执行文件 (*.exe){.exe}", (bool success, List<string> paths) =>
            {
                if (success && paths.Count == 1)
                {
                    cap.EncoderPath = paths[0];
                }
            }, 1);
        }
        ImGui.TextDisabled(cap.EncoderAvailable ? ("编码器：" + cap.ResolvedEncoderPath) : "编码器：未找到 img2webp（将降级为 PNG 帧序列输出）");
        ImGui.EndTabItem();
    }

    private void DrawAdvancedTab(BulkVfxCaptureCapability cap)
    {
        if (!ImGui.BeginTabItem("高级"))
        {
            return;
        }
        ImBrio.SeparatorText("环境守护");
        bool v = cap.KeepEnvironmentLocked;
        if (ImGui.Checkbox("拍摄期间锁定环境（天空/粒子/时间/天气）##vfx_keep_env", ref v))
        {
            cap.KeepEnvironmentLocked = v;
        }
        ImBrio.AttachToolTip("开启后：开跑时记录一次天空/粒子/时间/天气，之后每条路径开始前比对，一旦被游戏重置就立刻写回。\n解决什么问题：批量跑几百上千条时，游戏会在中途把环境整体恢复成默认，\n后面的图背景就全变了（例如黑底变蓝天），而且中途没法手动改回来。\n关闭时：与旧版行为完全一致（不记录、不比对、不写回）。");
        ImGui.Spacing();
        ImBrio.SeparatorText("截图来源");
        bool v2 = cap.UseGameBackbufferCapture;
        if (ImGui.Checkbox("只截游戏画面（读交换链后备缓冲）##vfx_backbuffer", ref v2))
        {
            cap.UseGameBackbufferCapture = v2;
        }
        ImBrio.AttachToolTip("默认关闭。开启前后果自负：可能让游戏无响应（需重启游戏）");
        if (v2)
        {
            ImGui.TextColored(new Vector4(1f, 0.6f, 0.2f, 1f), "实验特性：D3D 上下文属于渲染线程，可能让游戏无响应");
        }
        ImGui.BeginDisabled(!v2);
        if (ImGui.Button("测试一帧##vfx_testbackend"))
        {
            _captureTestResult = cap.TestCaptureSource();
        }
        ImBrio.AttachToolTip("开启后点「测试一帧」可先确认可用性（开启前按钮不可点）");
        ImGui.EndDisabled();
        if (!string.IsNullOrEmpty(_captureTestResult))
        {
            ImGui.TextWrapped(_captureTestResult);
        }
        ImGui.Spacing();
        ImBrio.SeparatorText("可见性 / 透明度判定（采样法）");
        float v3 = cap.MinCoverage * 100f;
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X - 150f);
        if (ImGui.SliderFloat("最小变化覆盖率##vfx_mincov", ref v3, 0f, 5f, "%.3f%%"))
        {
            cap.MinCoverage = v3 / 100f;
        }
        ImBrio.AttachToolTip("整帧变化低于该值时，再看特效区域内的变化密度");
        float v4 = cap.MinRoiCoverage * 100f;
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X - 150f);
        if (ImGui.SliderFloat("区域内变化覆盖率##vfx_minroicov", ref v4, 0f, 100f, "%.1f%%"))
        {
            cap.MinRoiCoverage = v4 / 100f;
        }
        ImBrio.AttachToolTip("雨滴落地这类画面占比极小的特效靠这一列救回来");
        float v5 = cap.MinPresencePct * 100f;
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X - 150f);
        if (ImGui.SliderFloat("纯黑对照组·存在性阈值##vfx_minpresence", ref v5, 0f, 0.2f, "%.3f%%"))
        {
            cap.MinPresencePct = v5 / 100f;
        }
        string? text;
        if (cap.HasReferenceImages)
        {
            text = (cap.ReferenceIsBlank ? $"纯黑（用本阈值，容差 {cap.BlankReferenceTolerance}，底噪 {cap.ReferenceNoiseLevel}）" : $"正常（内容 {cap.ReferenceNonBlankPct:F2}%）");
        }
        else
        {
            text = "未采集";
        }
        ImBrio.AttachToolTip("当前对照组：" + text);
        ImGui.Spacing();
        ImBrio.SeparatorText("取景收敛（按看得见的内容）");
        int data = cap.MaxFramingCorrections;
        ImGui.SetNextItemWidth(120f);
        if (ImGui.InputInt("取景修正次数##vfx_framecorr", ref data))
        {
            cap.MaxFramingCorrections = Math.Clamp(data, 0, 8);
        }
        ImBrio.AttachToolTip("每次修正后复测，变差就回退");
        float data2 = cap.MaxTotalScaleFactor;
        ImGui.SetNextItemWidth(120f);
        if (ImGui.InputFloat("最大放大倍数##vfx_maxtotalscale", ref data2, 1f, 4f, "%.0f"))
        {
            cap.MaxTotalScaleFactor = Math.Clamp(data2, 1f, 64f);
        }
        ImBrio.AttachToolTip("相对引擎包围盒取景的放大上限（雨雪类稀疏特效会放大）");
        ImGui.TextDisabled("垂直居中已改为「相机平移居中」（自带实测校准，见「取景与构图」页签的输出构图一节）");
        float v6 = (float)(cap.MinVisibleCoverage * 100.0);
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X - 150f);
        if (ImGui.SliderFloat("密度模式目标占比##vfx_targetcov", ref v6, 0.05f, 20f, "%.2f%%"))
        {
            cap.MinVisibleCoverage = v6 / 100f;
        }
        ImBrio.AttachToolTip("内容铺满画面但太稀疏时，按这个目标放大");
        int data3 = cap.SampleStride;
        ImGui.SetNextItemWidth(120f);
        if (ImGui.InputInt("采样步长##vfx_stride", ref data3))
        {
            cap.SampleStride = Math.Clamp(data3, 1, 30);
        }
        ImBrio.AttachToolTip("每 N 帧统计一次差值");
        int data4 = cap.DiffSampleSize;
        ImGui.SetNextItemWidth(120f);
        if (ImGui.InputInt("比对分辨率##vfx_samplesize", ref data4))
        {
            cap.DiffSampleSize = Math.Clamp(data4, 64, 1024);
        }
        ImBrio.AttachToolTip("降采样后再比对，成本极低");
        int data5 = cap.DiffTolerance;
        ImGui.SetNextItemWidth(120f);
        if (ImGui.InputInt("差值容差##vfx_tolerance", ref data5))
        {
            cap.DiffTolerance = Math.Clamp(data5, 1, 128);
        }
        ImBrio.AttachToolTip("低于容差视为背景噪声");
        int data6 = cap.MinLoopFrames;
        ImGui.SetNextItemWidth(120f);
        if (ImGui.InputInt("最少循环帧数##vfx_minloopframes", ref data6))
        {
            cap.MinLoopFrames = Math.Clamp(data6, 2, 30);
        }
        ImBrio.AttachToolTip("越小越能捕捉极短循环");
        bool v7 = cap.SlowMotionWhenFewFrames;
        if (ImGui.Checkbox("帧数不足时放慢特效重录##vfx_slowmo", ref v7))
        {
            cap.SlowMotionWhenFewFrames = v7;
        }
        if (cap.SlowMotionWhenFewFrames)
        {
            int data7 = cap.MinDesiredFrames;
            ImGui.SetNextItemWidth(120f);
            if (ImGui.InputInt("期望最少帧数##vfx_desiredframes", ref data7))
            {
                cap.MinDesiredFrames = Math.Clamp(data7, 4, 120);
            }
            ImGui.SameLine();
            int data8 = cap.MaxSlowMotionFactor;
            ImGui.SetNextItemWidth(120f);
            if (ImGui.InputInt("最大放慢倍数##vfx_maxslow", ref data8))
            {
                cap.MaxSlowMotionFactor = Math.Clamp(data8, 2, 16);
            }
            ImBrio.AttachToolTip("放慢只提高录制密度；编码时按倍数压回帧时长，播放速度不变");
        }
        float v8 = cap.LoopSimilarity;
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X - 220f);
        if (ImGui.SliderFloat("循环判定相似度##vfx_loopsim", ref v8, 0.5f, 1f, "%.3f"))
        {
            cap.LoopSimilarity = v8;
        }
        ImBrio.AttachToolTip("与首帧哈希相似度达标即闭合循环");
        ImGui.EndTabItem();
    }

    private void DrawDistanceScanTab(BulkVfxCaptureCapability cap)
    {
        if (!ImGui.BeginTabItem("距离扫描"))
        {
            return;
        }
        ImGui.TextWrapped("一次性扫描所有目标特效的包围盒 → 相机距离，结果写进 CSV（供后续打包进插件）。生成链与正式拍摄完全同一条，每条扫完立刻销毁。");
        ImGui.TextColored(new Vector4(1f, 0.8f, 0.5f, 1f), "（已确认 角色特效无引擎包围盒；该扫描仅用于排查，不影响取景）");
        ImU8String text = new ImU8String(44, 2);
        text.AppendLiteral("角色特效取景已改为「固定 ");
        text.AppendFormatted(cap.ActorVfxFramingDistances.Length);
        text.AppendLiteral(" 档距离遍历 + 打分选最高」：");
        text.AppendFormatted(FormatDistances(cap.ActorVfxFramingDistances));
        text.AppendLiteral(" 米；参考帧也只拍这几档。");
        ImGui.TextDisabled(text);
        string value = (string.IsNullOrWhiteSpace(cap.ScanPathListFile) ? "(未设置)" : cap.ScanPathListFile);
        ImU8String text2 = new ImU8String(39, 1);
        text2.AppendLiteral("路径来源：");
        text2.AppendFormatted(value);
        text2.AppendLiteral("（只取 vfx/ 开头的行；文件不存在则用「输入输出」页签里的清单）");
        ImGui.TextDisabled(text2);
        string distanceScanOutputPath = cap.DistanceScanOutputPath;
        ImU8String text3 = new ImU8String(5, 1);
        text3.AppendLiteral("输出文件：");
        text3.AppendFormatted(string.IsNullOrWhiteSpace(distanceScanOutputPath) ? "(先设置输出目录)" : distanceScanOutputPath);
        ImGui.TextDisabled(text3);
        ImGui.TextDisabled("断点续扫：启动时先读已有 CSV，已记录的 path 直接跳过（可分成多次跑完）。");
        ImGui.TextDisabled("扫描期间：不录制 / 不评分 / 不编码，只读包围盒；随时可停止，已扫的行全部保留。");
        ImGui.Spacing();
        using (ImRaii.Disabled(cap.IsDistanceScanning || cap.IsGenerating || string.IsNullOrWhiteSpace(cap.OutputDirectory)))
        {
            if (ImGui.Button("扫描目标特效距离（一次性）##vfx_scan_dist", new Vector2(ImGui.GetContentRegionAvail().X - 110f, 0f)))
            {
                cap.StartDistanceScan();
            }
        }
        ImGui.SameLine();
        using (ImRaii.Disabled(!cap.IsDistanceScanning))
        {
            if (ImGui.Button("停止扫描##vfx_scan_stop", new Vector2(100f, 0f)))
            {
                cap.CancelDistanceScan();
            }
        }
        if (cap.TotalCount > 0 && !cap.IsGenerating && string.IsNullOrWhiteSpace(cap.OutputDirectory))
        {
            ImGui.TextDisabled("提示：输出目录为空，扫描需要它来写 CSV。");
        }
        ImGui.Spacing();
        if (cap.IsDistanceScanning || cap.ScanTotalCount > 0)
        {
            float fraction = ((cap.ScanTotalCount > 0) ? Math.Clamp((float)(cap.ScanSkippedCount + cap.ScanProcessedCount) / (float)cap.ScanTotalCount, 0f, 1f) : 0f);
            Vector2 sizeArg = new Vector2(ImGui.GetContentRegionAvail().X, 0f);
            ImU8String overlay = new ImU8String(1, 2);
            overlay.AppendFormatted(cap.ScanSkippedCount + cap.ScanProcessedCount);
            overlay.AppendLiteral("/");
            overlay.AppendFormatted(cap.ScanTotalCount);
            ImGui.ProgressBar(fraction, sizeArg, overlay);
            string value2 = ((cap.ScanRemainingSeconds > 0.0) ? TimeSpan.FromSeconds(cap.ScanRemainingSeconds).ToString("hh\\:mm\\:ss") : "(估算中)");
            ImU8String text4 = new ImU8String(23, 5);
            text4.AppendLiteral("已扫 ");
            text4.AppendFormatted(cap.ScanProcessedCount);
            text4.AppendLiteral(" / 总数 ");
            text4.AppendFormatted(cap.ScanTotalCount);
            text4.AppendLiteral("，命中 ");
            text4.AppendFormatted(cap.ScanHitCount);
            text4.AppendLiteral("，失败 ");
            text4.AppendFormatted(cap.ScanFailCount);
            text4.AppendLiteral("，预计剩余 ");
            text4.AppendFormatted(value2);
            ImGui.TextUnformatted(text4);
            ImU8String text5 = new ImU8String(18, 1);
            text5.AppendLiteral("断点续扫跳过（CSV 里已有）：");
            text5.AppendFormatted(cap.ScanSkippedCount);
            text5.AppendLiteral(" 条");
            ImGui.TextDisabled(text5);
            if (cap.IsDistanceScanning && !string.IsNullOrEmpty(cap.ScanCurrentPath))
            {
                ImU8String text6 = new ImU8String(3, 1);
                text6.AppendLiteral("当前：");
                text6.AppendFormatted(Path.GetFileName(cap.ScanCurrentPath));
                ImGui.TextUnformatted(text6);
            }
            if (!cap.IsDistanceScanning && !string.IsNullOrWhiteSpace(cap.LastDistanceScanSummary))
            {
                ImU8String text7 = new ImU8String(5, 1);
                text7.AppendLiteral("上次汇总：");
                text7.AppendFormatted(cap.LastDistanceScanSummary);
                ImGui.TextUnformatted(text7);
            }
        }
        ImGui.EndTabItem();
    }

    private void DrawRunSection(BulkVfxCaptureCapability cap)
    {
        ImGui.Spacing();
        ImBrio.SeparatorText("开始拍摄");
        if (!cap.IsGenerating)
        {
            using (ImRaii.Disabled(cap.Paths.Count == 0 || string.IsNullOrWhiteSpace(cap.OutputDirectory)))
            {
                if (ImGui.Button("开始生成##vfx_start", new Vector2(ImGui.GetContentRegionAvail().X, 0f)))
                {
                    cap.StartGeneration();
                }
            }
        }
        else
        {
            float fraction = ((cap.TotalCount > 0) ? ((float)cap.ProcessedCount / (float)cap.TotalCount) : 0f);
            Vector2 sizeArg = new Vector2(ImGui.GetContentRegionAvail().X - 80f, 0f);
            ImU8String overlay = new ImU8String(1, 2);
            overlay.AppendFormatted(cap.ProcessedCount);
            overlay.AppendLiteral("/");
            overlay.AppendFormatted(cap.TotalCount);
            ImGui.ProgressBar(fraction, sizeArg, overlay);
            ImGui.SameLine();
            if (ImGui.Button("取消##vfx_cancel", new Vector2(75f, 0f)))
            {
                cap.Cancel();
            }
            if (!string.IsNullOrEmpty(cap.CurrentPath))
            {
                ImU8String text = new ImU8String(3, 1);
                text.AppendLiteral("当前：");
                text.AppendFormatted(Path.GetFileName(cap.CurrentPath));
                ImGui.TextUnformatted(text);
            }
            TimeSpan value = TimeSpan.FromSeconds(cap.ElapsedSeconds);
            if (cap.EstimatedRemainingSeconds > 0.0)
            {
                TimeSpan value2 = TimeSpan.FromSeconds(cap.EstimatedRemainingSeconds);
                ImU8String text2 = new ImU8String(20, 2);
                text2.AppendLiteral("已用 ");
                text2.AppendFormatted(value, "hh\\:mm\\:ss");
                text2.AppendLiteral("    预计剩余 ");
                text2.AppendFormatted(value2, "hh\\:mm\\:ss");
                text2.AppendLiteral("（按时长表估算）");
                ImGui.TextDisabled(text2);
            }
            else
            {
                ImU8String text3 = new ImU8String(3, 1);
                text3.AppendLiteral("已用 ");
                text3.AppendFormatted(value, "hh\\:mm\\:ss");
                ImGui.TextDisabled(text3);
            }
        }
        if (!cap.IsGenerating && cap.TotalCount > 0)
        {
            ImGui.Spacing();
            ImU8String text4 = new ImU8String(18, 2);
            text4.AppendLiteral("成功（静态）：");
            text4.AppendFormatted(cap.StaticSuccessCount);
            text4.AppendLiteral("    成功（角色）：");
            text4.AppendFormatted(cap.ActorSuccessCount);
            ImGui.TextUnformatted(text4);
            ImU8String text5 = new ImU8String(16, 2);
            text5.AppendLiteral("调用角色模式：");
            text5.AppendFormatted(cap.ActorRetryCount);
            text5.AppendLiteral(" 次    失败：");
            text5.AppendFormatted(cap.FailCount);
            ImGui.TextUnformatted(text5);
            if (!string.IsNullOrWhiteSpace(cap.OutputDirectory))
            {
                ImU8String text6 = new ImU8String(3, 1);
                text6.AppendLiteral("报告：");
                text6.AppendFormatted(Path.Combine(cap.OutputDirectory, "vfx_metrics.csv"));
                ImGui.TextDisabled(text6);
            }
        }
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
    }
}
