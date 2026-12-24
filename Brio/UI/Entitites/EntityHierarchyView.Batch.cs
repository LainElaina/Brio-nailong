using Brio.Capabilities.Actor;
using Brio.Capabilities.Camera;
using Brio.Capabilities.Folder;
using Brio.Capabilities.ReferenceImage;
using Brio.Capabilities.World;
using Brio.Capabilities.WorldObjects;
using Brio.Entities.Core;
using Brio.UI.Controls.Stateless;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace Brio.UI.Entitites;

public partial class EntityHierarchyView
{
    private readonly BatchSelection<Entity> _batch = new();
    private readonly List<Entity> _deletable = [];
    private Entity? _rangeAnchor;
    private bool _batchActive;
    private Entity[]? _pending;
    private string? _batchMessage;

    internal void ResetSelection()
    {
        _rangeAnchor = null;
        _batchActive = false;
        _batch.Clear();
        _pending = null;
        _deletable.Clear();
        _batchMessage = null;
        entityManager.BatchDeleteRequested = false;
    }

    // Use each entity's own lifetime capability. Never resolve a capability
    // via a parent or delete all children just because a folder was selected.
    private Action? Removal(Entity entity)
    {
        if (!gPoseService.IsGPosing || entity.IsDisabled || entity.IsLocked || entity.IsLoading ||
            !entityManager.TryGetEntity(entity.Id, out var live) || !ReferenceEquals(live, entity))
            return null;
        foreach (var capability in entity.Capabilities)
        {
            switch (capability)
            {
                case WorldObjectLifetimeCapability { CanDestroy: true } world: return world.Destroy;
                case LightLifetimeCapability { CanDestroy: true } light: return light.Destroy;
                case ActorLifetimeCapability { CanDestroy: true } actor: return actor.Destroy;
                case CameraLifetimeCapability { CanDestroy: true } camera:
                    return () => camera.VirtualCameraManager.DestroyCamera(camera.CameraEntity.CameraID);
                case ReferenceImageCapability image: return image.Destroy;
                case FolderCapability folder when entity is FolderEntity { IsEditable: true, Parent: not null }:
                    return folder.DeleteFolderReturnChildren;
            }
        }
        return null;
    }

    private void PrepareBatch()
    {
        if (!gPoseService.IsGPosing) { ResetSelection(); return; }
        if (entityManager.BatchDeleteRequested)
        {
            entityManager.BatchDeleteRequested = false;
            _batchActive = true;
            _batchMessage = null;
            _batch.Clear();
            if (entityManager.SelectedEntitiesCount > 1)
                foreach (var id in entityManager.SelectedEntities)
                    if (entityManager.TryGetEntity(id, out var item)) _batch.Add([item]);
        }
        if (!_batchActive) return;
        _deletable.Clear();
        foreach (var row in _visibleItems)
            if (!row.disabled && Removal(row.entity) != null)
                _deletable.Add(row.entity);
        _batch.Retain(_deletable);
        if (_pending != null && _pending.Length != _batch.Count)
        {
            _pending = null;
            _batchMessage = "列表已变化，请重新核对勾选项。";
        }
    }

    private void DrawBatchRow(Entity entity, float offset, float height)
    {
        bool eligible = _deletable.Contains(entity);
        bool selected = _batch.Contains(entity);
        using var disabled = ImRaii.Disabled(!eligible || _pending != null);
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + offset);
        var label = !eligible ? "—" : selected ? "[x]" : "[  ]";
        if (ImGui.Selectable($"{label}  {entity.FriendlyName}###pick_{entity.Id}", selected,
            ImGuiSelectableFlags.None, new Vector2(0, height - ImGui.GetStyle().ItemSpacing.Y)))
        {
            _batch.Click(_deletable, entity, ImGui.GetIO().KeyShift, ImGui.GetIO().KeyCtrl);
            _batchMessage = null;
        }
    }

    public bool DrawBatchTools()
    {
        if (!gPoseService.IsGPosing) return false;
        if (!_batchActive)
        {
            if (ImGui.SmallButton("批量删除…"))
                entityManager.BatchDeleteRequested = true;
            ImBrio.AttachToolTip("勾选要删除的实体。支持 Shift 连选和同名全选，删除前会再次确认。");
            ImGui.SameLine();
            ImGui.TextDisabled("Ctrl 多选 · Shift 连选");
            if (_batchMessage != null) ImGui.TextWrapped(_batchMessage);
            return false;
        }

        ImGui.TextUnformatted($"批量删除 · 已选 {_batch.Count} / {_deletable.Count} 项");
        if (_batchMessage != null) ImGui.TextWrapped(_batchMessage);
        if (_pending == null)
        {
            ImGui.TextWrapped("单击勾选，Shift 连选，Ctrl + Shift 追加。折叠的子项不参与选择。");
            if (ImGui.Button("全选可删项")) _batch.Add(_deletable);
            ImGui.SameLine();
            using (ImRaii.Disabled(_batch.Anchor == null))
                if (ImGui.Button("同名全选")) _batch.SameName(_deletable, e => e.FriendlyName);
            ImBrio.AttachToolTip("只保留与上次点击的实体同类且显示名称完全相同的项目。");
            ImGui.SameLine();
            if (ImGui.Button("清空选择")) _batch.Clear();
            using (ImRaii.Disabled(_batch.Count == 0))
                if (ImGui.Button($"核对删除（{_batch.Count}）"))
                    _pending = _deletable.Where(_batch.Contains).ToArray();
            ImGui.SameLine();
            if (ImGui.Button("取消")) ResetSelection();
        }
        else
        {
            ImGui.TextWrapped("此操作无法撤销。文件夹会保留未选的子项。删除角色时，其附属对象也可能随之消失。");
            using (var list = ImRaii.Child("batch_summary", new Vector2(0, ImGui.GetTextLineHeightWithSpacing() * 4), true))
                if (list.Success)
                    foreach (var group in _pending.GroupBy(e => e.FriendlyName))
                        ImGui.TextUnformatted($"{group.Count()} × {group.Key}");
            if (ImGui.Button("返回修改")) _pending = null;
            else
            {
                ImGui.SameLine();
                if (ImGui.Button($"确认删除 {_pending.Length} 项")) ApplyBatch(_pending);
            }
        }
        return true;
    }

    private void ApplyBatch(Entity[] snapshot)
    {
        // Process children first. Deletion can detach other rows or change the active camera.
        var deleted = 0;
        foreach (var item in snapshot.Reverse())
        {
            try
            {
                if (Removal(item) is not { } remove) continue;
                entityManager.RemoveSelectedEntity(item.Id);
                remove();
                deleted++;
            }
            catch (Exception ex) { Brio.Log.Error(ex, $"无法删除实体 {item.Id}"); }
        }
        ResetSelection();
        _batchMessage = $"已请求删除 {deleted} 项，跳过 {snapshot.Length - deleted} 项。";
    }
}
