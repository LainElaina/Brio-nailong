using System;
using Brio.Game.Actor;
using Dalamud.Game.ClientState.Objects.Types;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;

namespace Brio.Game.Core;

internal static class ActorVfxTargetGuard
{
    private const string Prefix = "[BrioVfx]";

    public unsafe static bool CheckTargetReadOnly(GameObject* target, string path)
    {
        try
        {
            if (target == null)
            {
                Brio.Log.Warning("[BrioVfx] 目标角色为空，无法确认原生可用性，已跳过该条：" + path);
                return false;
            }
            if (!NativeMemoryGuard.IsSafeReadableRange((nint)target, sizeof(GameObject)))
            {
                Brio.Log.Warning($"{"[BrioVfx]"} 目标角色地址不可读（0x{(nint)target:X}），已跳过该条：{path}");
                return false;
            }
            DrawObject* drawObject = target->DrawObject;
            if (drawObject == null)
            {
                Brio.Log.Warning($"{"[BrioVfx]"} 目标角色渲染对象未建立（DrawObject=null，角色可能还没加载完或已被隐藏），已跳过该条：{path}（目标=0x{(nint)target:X}）");
                return false;
            }
            if (!NativeMemoryGuard.IsSafeReadableRange((nint)drawObject, sizeof(DrawObject)))
            {
                Brio.Log.Warning($"{"[BrioVfx]"} 目标角色渲染对象不可读（DrawObject=0x{(nint)drawObject:X}），已跳过该条：{path}");
                return false;
            }
            Brio.Log.Info($"{"[BrioVfx]"} 目标角色绘制状态（只读，不改动）: {DescribeTarget(target)} path={path}");
            return true;
        }
        catch (Exception exception)
        {
            Brio.Log.Debug(exception, "[BrioVfx] 读取目标角色状态时抛异常（已忽略，跳过该条）：" + path);
            Brio.Log.Warning("[BrioVfx] 读取目标角色状态失败（异常，详见 Debug 日志）→ 跳过该条，不调用引擎：" + path);
            return false;
        }
    }

    public unsafe static string DescribeTarget(GameObject* target)
    {
        try
        {
            if (target == null)
            {
                return "目标=(空)";
            }
            if (NativeMemoryGuard.IsSafeReadableRange((nint)target, sizeof(GameObject)))
            {
                DrawObject* drawObject = target->DrawObject;
                if (drawObject != null)
                {
                    if (NativeMemoryGuard.IsSafeReadableRange((nint)drawObject, sizeof(DrawObject)))
                    {
                        return $"目标=0x{(nint)target:X} IsVisible={(drawObject->IsVisible ? "True" : "False")} RenderFlags=0x{(uint)target->RenderFlags:X}";
                    }
                    return $"目标=0x{(nint)target:X} DrawObject=0x{(nint)drawObject:X}（不可读）";
                }
                return $"目标=0x{(nint)target:X} DrawObject=null";
            }
            return $"目标=0x{(nint)target:X}（地址不可读）";
        }
        catch
        {
            return "目标=（读取状态抛异常）";
        }
    }

    public unsafe static ActorVfxTargetVisibilityLease ShowIfHidden(IGameObject? target, string? targetName, ActorRedrawService? redraw, string path, Action<string, bool>? report = null)
    {
        try
        {
            if (target == null || target.Address == IntPtr.Zero)
            {
                Emit(report, warning: true, "[BrioVfx] 目标角色显示: 拿不到本次被拍摄的目标角色（不回退到本地角色）→ 本路径不显示角色、不失败 path=" + path);
                return ActorVfxTargetVisibilityLease.None;
            }
            nint address = target.Address;
            if (!NativeMemoryGuard.IsSafeReadableRange(address, sizeof(GameObject)))
            {
                Emit(report, warning: true, $"{"[BrioVfx]"} 目标角色显示: 目标角色地址不可读（0x{address:X}）→ 本路径不显示角色、不失败 path={path}");
                return ActorVfxTargetVisibilityLease.None;
            }
            GameObject* ptr = (GameObject*)address;
            DrawObject* drawObject = ptr->DrawObject;
            if (drawObject == null)
            {
                Emit(report, warning: true, $"{"[BrioVfx]"} 目标角色显示: DrawObject=null（角色可能还没加载完）→ 本路径不显示角色、不失败 目标=0x{address:X} path={path}");
                return ActorVfxTargetVisibilityLease.None;
            }
            if (!NativeMemoryGuard.IsSafeReadableRange((nint)drawObject, sizeof(DrawObject)))
            {
                Emit(report, warning: true, $"{"[BrioVfx]"} 目标角色显示: DrawObject 不可读（0x{(nint)drawObject:X}）→ 本路径不显示角色、不失败 目标=0x{address:X} path={path}");
                return ActorVfxTargetVisibilityLease.None;
            }
            bool isVisible = drawObject->IsVisible;
            uint num = (uint)ptr->RenderFlags;
            if (isVisible)
            {
                Emit(report, warning: false, $"{"[BrioVfx]"} 目标角色显示: 目标=0x{address:X} 名称=「{targetName}」 已可见，无需显示 RenderFlags=0x{num:X} path={path}");
                return ActorVfxTargetVisibilityLease.None;
            }
            drawObject->IsVisible = true;
            bool flag = false;
            if (redraw != null)
            {
                try
                {
                    redraw.EnableDraw(target);
                    flag = true;
                }
                catch (Exception exception)
                {
                    Brio.Log.Debug(exception, "[BrioVfx] 目标角色显示: 下发 EnableDraw 抛异常（已忽略，继续拍摄）path=" + path);
                }
            }
            else
            {
                Brio.Log.Debug("[BrioVfx] 目标角色显示: 没有可用的 ActorRedrawService → 只写 IsVisible，不下发 EnableDraw path=" + path);
            }
            bool isVisible2 = drawObject->IsVisible;
            uint num2 = (uint)ptr->RenderFlags;
            Emit(report, warning: false, $"{"[BrioVfx]"} 目标角色显示: 目标=0x{address:X} 名称=「{targetName}」 原IsVisible={(isVisible ? "True" : "False")} → 设置后={(isVisible2 ? "True" : "False")} EnableDraw={(flag ? "成功" : "失败")} RenderFlags=0x{num:X}→0x{num2:X} path={path}");
            if (!isVisible2)
            {
                Emit(report, warning: true, $"{"[BrioVfx]"} 目标角色显示: 写入 IsVisible 后读回仍为不可见（设置失败）→ 本路径不恢复、不失败 目标=0x{address:X} path={path}");
            }
            return new ActorVfxTargetVisibilityLease
            {
                Target = target,
                Address = address,
                Name = targetName,
                WroteIsVisible = isVisible2,
                CalledEnableDraw = (flag && num2 != num),
                OriginalIsVisible = isVisible
            };
        }
        catch (Exception exception2)
        {
            Brio.Log.Debug(exception2, "[BrioVfx] 目标角色显示: 处理目标角色可见性时抛异常（已忽略，继续拍摄）path=" + path);
            Emit(report, warning: true, "[BrioVfx] 目标角色显示: 处理目标角色可见性失败（异常，详见 Debug 日志）→ 本路径不显示角色、不失败 path=" + path);
            return ActorVfxTargetVisibilityLease.None;
        }
    }

    private static void Emit(Action<string, bool>? report, bool warning, string message)
    {
        try
        {
            if (warning)
            {
                Brio.Log.Warning(message);
            }
            else
            {
                Brio.Log.Info(message);
            }
        }
        catch
        {
        }
        report?.Invoke(message, warning);
    }

    public unsafe static bool RestoreTargetVisibility(in ActorVfxTargetVisibilityLease lease, ActorRedrawService? redraw, string path, Action<string, bool>? report = null)
    {
        if (!lease.AnythingChanged)
        {
            return true;
        }
        try
        {
            nint address = lease.Address;
            if (!NativeMemoryGuard.IsSafeReadableRange(address, sizeof(GameObject)))
            {
                Emit(report, warning: true, $"{"[BrioVfx]"} 目标角色显示已恢复: 否（目标地址已不可读 0x{address:X}）path={path}");
                return false;
            }
            GameObject* ptr = (GameObject*)address;
            DrawObject* drawObject = ptr->DrawObject;
            if (drawObject == null)
            {
                Emit(report, warning: true, $"{"[BrioVfx]"} 目标角色显示已恢复: 否（DrawObject=null） 目标=0x{address:X} path={path}");
                return false;
            }
            if (!NativeMemoryGuard.IsSafeReadableRange((nint)drawObject, sizeof(DrawObject)))
            {
                Emit(report, warning: true, $"{"[BrioVfx]"} 目标角色显示已恢复: 否（DrawObject 不可读 0x{(nint)drawObject:X}）目标=0x{address:X} path={path}");
                return false;
            }
            uint value = (uint)ptr->RenderFlags;
            if (lease.CalledEnableDraw)
            {
                IGameObject? target = lease.Target;
                if (redraw != null && target != null && target.Address == address)
                {
                    try
                    {
                        redraw.DisableDraw(target);
                    }
                    catch (Exception exception)
                    {
                        Brio.Log.Debug(exception, "[BrioVfx] 目标角色显示已恢复: 下发 DisableDraw 抛异常（已忽略）path=" + path);
                    }
                }
                else
                {
                    ptr->DisableDraw();
                }
            }
            if (lease.WroteIsVisible)
            {
                drawObject->IsVisible = lease.OriginalIsVisible;
            }
            bool isVisible = drawObject->IsVisible;
            uint value2 = (uint)ptr->RenderFlags;
            bool flag = isVisible == lease.OriginalIsVisible;
            Emit(report, warning: false, $"{"[BrioVfx]"} 目标角色显示已恢复: 目标=0x{address:X} 名称=「{lease.Name}」 恢复为不可见={(isVisible ? "否" : "是")} IsVisible=原{(lease.OriginalIsVisible ? "True" : "False")}→现{(isVisible ? "True" : "False")} 调过EnableDraw={(lease.CalledEnableDraw ? "是" : "否")} RenderFlags=0x{value:X}→0x{value2:X} path={path}");
            if (!flag)
            {
                Emit(report, warning: true, $"{"[BrioVfx]"} 目标角色显示已恢复: 读回与改动前不一致（原IsVisible={(lease.OriginalIsVisible ? "True" : "False")}，现={(isVisible ? "True" : "False")}）目标=0x{address:X} path={path}");
            }
            return flag;
        }
        catch (Exception exception2)
        {
            Brio.Log.Debug(exception2, "[BrioVfx] 目标角色显示已恢复: 恢复时抛异常（已忽略）path=" + path);
            Emit(report, warning: true, "[BrioVfx] 目标角色显示已恢复: 否（异常，详见 Debug 日志）path=" + path);
            return false;
        }
    }
}
