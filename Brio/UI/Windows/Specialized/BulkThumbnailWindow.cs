using System.Linq;
using Brio.Resources;
using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using Brio.Capabilities.World;
using Brio.Core;
using Brio.Entities;
using Brio.Entities.Core;
using Brio.UI.Controls.Stateless;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;

namespace Brio.UI.Windows.Specialized;

public class BulkThumbnailWindow : Window, IDisposable
{
    private readonly EntityManager _entityManager;

    private string _manualPath = string.Empty;

    private string _txtFilePath = string.Empty;

    public BulkThumbnailWindow(EntityManager entityManager)
        : base("Brio Plus - 世界物体批量生成")
    {
        Namespace = "brio_bulk_thumbnail_namespace";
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

    private BulkThumbnailCapability? ResolveCapability()
    {
        Entity? rootEntity = _entityManager.RootEntity;
        if (rootEntity is null)
        {
            return null;
        }
        foreach (Entity child in rootEntity.Children)
        {
            if (child.TryGetCapability<BulkThumbnailCapability>(out var capability))
            {
                return capability;
            }
        }
        return null;
    }

    internal bool Busy => ResolveCapability() is { } cap &&
        (cap.IsGenerating || cap.IsCapturingReference);

    internal void StopCapture()
    {
        IsOpen = false;
        var cap = ResolveCapability();
        if (cap?.IsGenerating == true) cap.Cancel();
    }

    public override void Draw()
    {
        ImBrio.BlurWindow();
        BulkThumbnailCapability? bulkThumbnailCapability = ResolveCapability();
        if (bulkThumbnailCapability == null)
        {
            ImGui.TextDisabled("世界物体批量生成尚未就绪（实体还未建立）。");
            return;
        }
        if (UIManager.Instance.VfxCaptureBusy)
        {
            ImGui.TextWrapped("另一个拍摄任务正在使用相机，请等它结束后再开始。");
            return;
        }
        using (ImRaii.Disabled(bulkThumbnailCapability.IsGenerating || bulkThumbnailCapability.IsCapturingReference))
        {
            if (ImGui.BeginTabBar("##bulk_tabs"))
            {
                DrawInputOutputTab(bulkThumbnailCapability);
                DrawFramingTab(bulkThumbnailCapability);
                DrawVisibilityTab(bulkThumbnailCapability);
                DrawOptionsTab(bulkThumbnailCapability);
                ImGui.EndTabBar();
            }
        }
        DrawRunSection(bulkThumbnailCapability);
    }

    private void DrawInputOutputTab(BulkThumbnailCapability cap)
    {
        if (!ImGui.BeginTabItem("输入输出"))
        {
            return;
        }
        ImBrio.SeparatorText("路径导入");
        ImGui.Text("手动输入路径：");
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X - 75f);
        ImGui.InputText("##bulk_manual_path", ref _manualPath);
        ImGui.SameLine();
        if (ImGui.Button("添加##bulk_add"))
        {
            cap.AddManualPath(_manualPath);
            _manualPath = string.Empty;
        }
        ImGui.Spacing();
        ImGui.Text("从路径文件导入（.txt）：");
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X - 145f);
        ImGui.InputText("##bulk_txt_path", ref _txtFilePath);
        ImGui.SameLine();
        if (ImGui.Button("浏览##bulk_browse_txt"))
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
            if (ImGui.Button("导入##bulk_import_txt"))
            {
                cap.LoadPathsFromFile(_txtFilePath);
            }
        }
        ImGui.Spacing();
        using (ImRaii.Disabled(cap.IsGenerating || cap.IsCapturingReference))
        {
            var catalog = GameDataProvider.Instance.PathDatabase;
            if (ImGui.Button("导入全部模型（MDL）"))
                cap.AddPaths(catalog.Models.Paths.Select(item => item.Path));
            ImGui.SameLine();
            if (ImGui.Button("导入全部场景组（SGB）"))
                cap.AddPaths(catalog.SharedGroups.Paths.Select(item => item.Path));
            if (ImGui.Button("导入待补图的模型和场景组"))
                cap.AddPaths(catalog.MissingPreviewPaths);
            ImBrio.AttachToolTip("来自 XIV-preview 2026-11-06 的缺图清单。仅追加到清单，尚未开始生成。");
            CapturePathList.Draw(cap.Paths, cap.RemovePath);
        }
        if (ImGui.Button("清空清单##bulk_clear"))
        {
            cap.ClearPaths();
        }
        ImGui.Spacing();
        ImBrio.SeparatorText("输出文件夹");
        string buf = cap.OutputDirectory;
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X - 75f);
        if (ImGui.InputText("##bulk_output_dir", ref buf))
        {
            cap.OutputDirectory = buf;
        }
        ImGui.SameLine();
        if (ImGui.Button("浏览##bulk_browse_out"))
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
        ImGui.TextDisabled("文件名 = 在整张清单上唯一的最短写法（不重名用基础名，重名逐级加目录，最后才加哈希）");
        ImBrio.AttachToolTip("例：r200_a0_itm14.mdl → r200_a0_itm14.png\nbg/.../dun/r2d1/bgplate/0000.mdl → r2d1~bgplate~0000.png\n重名根源：.mdl 清单 45,738 条里有 624 组同名（0000 最多 291 条），\n按老规则会互相覆盖，最后只剩两万多张里的一小部分。\n分隔符用 ~ 而不是 _：路径段自己就带 _（01_roc_r2 这种）。\n路径 → 文件名的对照表写在输出文件夹的 thumbnail_names.txt。");
        OutputNameMode outputNameMode = cap.OutputNameMode;
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X);
        if (ImGui.BeginCombo("##bulk_name_mode", OutputNaming.Describe(outputNameMode)))
        {
            OutputNameMode[] array = new OutputNameMode[3]
            {
                OutputNameMode.ShortestUnique,
                OutputNameMode.FullPathWhenDuplicate,
                OutputNameMode.FullPathAlways
            };
            foreach (OutputNameMode outputNameMode2 in array)
            {
                if (ImGui.Selectable(OutputNaming.Describe(outputNameMode2) + "##bulk_name_mode_item", outputNameMode2 == outputNameMode))
                {
                    cap.OutputNameMode = outputNameMode2;
                }
            }
            ImGui.EndCombo();
        }
        ImBrio.AttachToolTip("最短唯一（默认）：0000 → r2d1~bgplate~0000\n重名时用完整路径：不重名还是基础名，重名的用整条路径\n    bg/ex1/01_roc_r2/dun/r2d1/bgplate/0000.mdl → bg~ex1~01_roc_r2~dun~r2d1~bgplate~0000\n全部用完整路径：每个文件的名字就是它的完整路径（看名字不用查表）\n分隔符 ~ 在 296,133 个路径段里出现 0 次 → 名字可以唯一还原成原路径（跑完会自检）。");
        string buf2 = cap.OutputNameListFile;
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X - 75f);
        if (ImGui.InputText("##bulk_name_list", ref buf2))
        {
            cap.OutputNameListFile = buf2;
        }
        ImGui.SameLine();
        if (ImGui.Button("浏览##bulk_browse_names"))
        {
            UIManager.Instance.FileDialogManager.OpenFileDialog("选择命名基准清单（全量 .mdl / .sgb 清单）", "文本文件 (*.txt){.txt}", (bool success, List<string> paths) =>
            {
                if (success && paths.Count == 1)
                {
                    cap.OutputNameListFile = paths[0];
                }
            }, 1);
        }
        ImBrio.AttachToolTip("唯一性按这张全量清单算，不是按本批加载的路径：\n45,738 条要分几批跑，按子集算的话同一个 0000 在不同批次会拿到不同名字，两批之间照样互相覆盖。\n留空 = 只按本批路径算（只有一批跑完时才建议留空）。");
        ImGui.EndTabItem();
    }

    private void DrawFramingTab(BulkThumbnailCapability cap)
    {
        if (!ImGui.BeginTabItem("取景与构图"))
        {
            return;
        }
        ImBrio.SeparatorText("相机参数");
        ImU8String text = new ImU8String(37, 1);
        text.AppendLiteral("当前镜头距离（只读） ");
        text.AppendFormatted(cap.CurrentCameraDistance, "F2");
        ImGui.TextDisabled(text);
        ImBrio.AttachToolTip("在“相机”标签页中调整");
        float v = cap.FillRatio * 100f;
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X - 120f);
        if (ImGui.SliderFloat("画面占比##bulk_fill", ref v, 0f, 100f, "%.0f%%"))
        {
            cap.FillRatio = v / 100f;
        }
        ImBrio.AttachToolTip("~41% fills the screen diagonally");
        Vector3 value = cap.CenterOffset;
        if (ImBrio.DragFloat3("中心偏移##bulk_center_offset", ref value, 0.01f).didChange)
        {
            cap.CenterOffset = value;
        }
        ImGui.Spacing();
        ImBrio.SeparatorText($"相机角度（{cap.CameraAngles.Count} 组，H 水平、V 垂直，单位为度）");
        using (ImRaii.Disabled(cap.IsGenerating))
        {
            int? num = null;
            for (int i = 0; i < cap.CameraAngles.Count; i++)
            {
                Vector2 vector = cap.CameraAngles[i];
                float data = vector.X * 180f / (float)Math.PI;
                float data2 = vector.Y * 180f / (float)Math.PI;
                ImU8String text2 = new ImU8String(1, 1);
                text2.AppendLiteral("#");
                text2.AppendFormatted(i + 1);
                ImGui.Text(text2);
                ImGui.SameLine();
                ImGui.SetNextItemWidth(80f);
                ImU8String label = new ImU8String(5, 1);
                label.AppendLiteral("H##ah");
                label.AppendFormatted(i);
                if (ImGui.InputFloat(label, ref data, 0f, 0f, "%.1f"))
                {
                    cap.CameraAngles[i] = new Vector2(data * (float)Math.PI / 180f, vector.Y);
                }
                ImGui.SameLine();
                ImGui.SetNextItemWidth(80f);
                ImU8String label2 = new ImU8String(5, 1);
                label2.AppendLiteral("V##av");
                label2.AppendFormatted(i);
                if (ImGui.InputFloat(label2, ref data2, 0f, 0f, "%.1f"))
                {
                    cap.CameraAngles[i] = new Vector2(vector.X, data2 * (float)Math.PI / 180f);
                }
                ImGui.SameLine();
                using (ImRaii.Disabled(cap.CameraAngles.Count <= 1))
                {
                    ImU8String label3 = new ImU8String(7, 1);
                    label3.AppendLiteral("Del##da");
                    label3.AppendFormatted(i);
                    if (ImGui.SmallButton(label3))
                    {
                        num = i;
                    }
                }
            }
            if (num.HasValue)
            {
                cap.CameraAngles.RemoveAt(num.Value);
            }
            if (ImGui.Button("添加角度##bulk_add_angle"))
            {
                cap.CameraAngles.Add(new Vector2(0f, 0f));
            }
        }
        ImGui.EndTabItem();
    }

    private void DrawVisibilityTab(BulkThumbnailCapability cap)
    {
        if (!ImGui.BeginTabItem("可见性判定"))
        {
            return;
        }
        ImBrio.SeparatorText("对照组（不含模型时的参考帧）");
        ImGui.TextColored(cap.HasReferenceImages ? new Vector4(0.5f, 1f, 0.5f, 1f) : new Vector4(1f, 0.5f, 0.5f, 1f), cap.HasReferenceImages ? "参考帧已就绪" : "未采集参考帧，将跳过相似度检查");
        using (ImRaii.Disabled(cap.IsGenerating || cap.IsCapturingReference))
        {
            float x = (ImGui.GetContentRegionAvail().X - ImGui.GetStyle().ItemSpacing.X) * 0.5f;
            if (ImGui.Button("采集参考帧##bulk_ref", new Vector2(x, 0f)))
            {
                _ = cap.CaptureReferenceImagesAsync();
            }
            ImGui.SameLine();
            using (ImRaii.Disabled(string.IsNullOrWhiteSpace(cap.OutputDirectory)))
            {
                if (ImGui.Button("载入参考帧##bulk_load_ref", new Vector2(x, 0f)))
                {
                    cap.LoadReferenceImagesFromDisk();
                }
            }
        }
        if (cap.IsCapturingReference)
        {
            ImGui.TextUnformatted("正在采集对照组，请稍候……");
        }
        ImGui.Spacing();
        ImBrio.SeparatorText("相似度范围（模型可见性判定）");
        float v = cap.SimilarityMin;
        float v2 = cap.SimilarityMax;
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X - 120f);
        if (ImGui.SliderFloat("最小相似度##bulk_sim_min", ref v, 0f, 1f, "%.6f"))
        {
            if (v >= v2)
            {
                v = v2 - 1E-06f;
            }
            cap.SimilarityMin = v;
        }
        ImBrio.AttachToolTip("相似度落在该区间内时，视为模型可见");
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X - 120f);
        if (ImGui.SliderFloat("最大相似度##bulk_sim_max", ref v2, 0f, 1f, "%.6f"))
        {
            if (v2 <= v)
            {
                v2 = v + 1E-06f;
            }
            cap.SimilarityMax = v2;
        }
        ImBrio.AttachToolTip("相似度落在该区间内时，视为模型可见");
        if (cap.SimilarityMin >= cap.SimilarityMax)
        {
            ImGui.TextColored(new Vector4(1f, 0.3f, 0.3f, 1f), "最小相似度需要低于最大相似度。");
        }
        ImGui.EndTabItem();
    }

    private void DrawOptionsTab(BulkThumbnailCapability cap)
    {
        if (ImGui.BeginTabItem("生成选项"))
        {
            ImBrio.SeparatorText("生成选项");
            bool v = cap.HideBrioOnGenerate;
            if (ImGui.Checkbox("生成时隐藏 Brio 界面##bulk_hide_brio", ref v))
            {
                cap.HideBrioOnGenerate = v;
            }
            bool v2 = cap.SaveAllAnglesOnInvisible;
            if (ImGui.Checkbox("不可见时把所有角度截图保存到子文件夹##bulk_save_all_angles", ref v2))
            {
                cap.SaveAllAnglesOnInvisible = v2;
            }
            ImBrio.AttachToolTip("  -> 当所有角度都不可见时，以模型名创建子文件夹并保存各角度截图");
            bool v3 = cap.KeepEnvironmentLocked;
            if (ImGui.Checkbox("拍摄期间锁定环境（天空/粒子/时间/天气）##bulk_keep_env", ref v3))
            {
                cap.KeepEnvironmentLocked = v3;
            }
            ImBrio.AttachToolTip("开启后：开跑时记录一次天空/粒子/时间/天气，之后每条路径开始前比对，一旦被游戏重置就立刻写回。\n解决什么问题：批量跑几百上千条时，游戏会在中途把环境整体恢复成默认（实测第 800 多条天空与粒子全变），\n后面的图背景就全变了（例如黑底变蓝天），而且中途没法手动改回来。\n关闭时：与旧版行为完全一致（不记录、不比对、不写回）。");
            ImGui.EndTabItem();
        }
    }

    private void DrawRunSection(BulkThumbnailCapability cap)
    {
        ImGui.Spacing();
        ImBrio.SeparatorText("生成");
        if (!cap.IsGenerating)
        {
            using (ImRaii.Disabled(cap.Paths.Count == 0 || string.IsNullOrWhiteSpace(cap.OutputDirectory)))
            {
                if (ImGui.Button("开始生成##bulk_start", new Vector2(ImGui.GetContentRegionAvail().X, 0f)))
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
            if (ImGui.Button("取消##bulk_cancel", new Vector2(75f, 0f)))
            {
                cap.Cancel();
            }
            if (!string.IsNullOrEmpty(cap.CurrentPath))
            {
                ImU8String text = new ImU8String(9, 1);
                text.AppendLiteral("当前路径 ");
                text.AppendFormatted(Path.GetFileName(cap.CurrentPath));
                ImGui.TextUnformatted(text);
            }
        }
        if (cap.IsGenerating || cap.TotalCount <= 0)
        {
            return;
        }
        ImGui.Spacing();
        if (cap.FailCount > 0)
        {
            Vector4 col = new Vector4(1f, 0.5f, 0.5f, 1f);
            ImU8String text2 = new ImU8String(27, 1);
            text2.AppendLiteral("生成失败 ");
            text2.AppendFormatted(cap.FailCount);
            text2.AppendLiteral(" 项");
            ImGui.TextColored(in col, text2);
            if (!string.IsNullOrWhiteSpace(cap.OutputDirectory))
            {
                ImU8String text3 = new ImU8String(25, 1);
                text3.AppendLiteral("失败路径已导出至 ");
                text3.AppendFormatted(Path.Combine(cap.OutputDirectory, "thumbnail_errors.txt"));
                ImGui.TextUnformatted(text3);
            }
        }
        else
        {
            ImGui.TextColored(new Vector4(0.5f, 1f, 0.5f, 1f), "全部生成成功。");
        }
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
    }
}
