using Brio.Game.Actor.Appearance;
using System;
using System.Collections.Generic;

namespace Brio.Resources.Extra;

// MDL identifies a mesh. Several items (different materials or dyes) may use it.
// Keep one representative icon per mesh and slot, never a cross-slot fallback.
internal sealed class ModelIconIndex
{
    private readonly Dictionary<string, uint> _icons = new(StringComparer.Ordinal);

    public ModelIconIndex(IEnumerable<ModelDatabase.ModelInfo> items)
    {
        (ActorEquipSlot Slot, string Suffix)[] slots = [
            (ActorEquipSlot.Head, "met"), (ActorEquipSlot.Body, "top"),
            (ActorEquipSlot.Hands, "glv"), (ActorEquipSlot.Legs, "dwn"),
            (ActorEquipSlot.Feet, "sho"), (ActorEquipSlot.Ears, "ear"),
            (ActorEquipSlot.Neck, "nek"), (ActorEquipSlot.Wrists, "wrs"),
            (ActorEquipSlot.RightRing, "rir"), (ActorEquipSlot.LeftRing, "ril")
        ];
        foreach(var item in items)
        {
            var id = item.ModelId & 0xffff;
            if(id == 0 || item.Icon == 0 || item.ItemId == 0) continue;
            if((item.Slots & ActorEquipSlot.Weapons) != 0)
            {
                _icons.TryAdd($"w{id:D4}b{(item.ModelId >> 16) & 0xffff:D4}", item.Icon);
                continue;
            }
            foreach(var (slot, suffix) in slots)
            {
                if((item.Slots & slot) == 0) continue;
                var prefix = (slot & ActorEquipSlot.Armor) != 0 ? 'e' : 'a';
                _icons.TryAdd($"{prefix}{id:D4}_{suffix}", item.Icon);
            }
        }
    }

    public uint Lookup(string path)
    {
        if(!path.StartsWith("chara/", StringComparison.Ordinal)) return 0;
        var key = PathData.FileName(path);
        if(path.StartsWith("chara/weapon/", StringComparison.Ordinal))
            return _icons.GetValueOrDefault(key);
        if(key.Length != 14 || key[0] != 'c' ||
            !(path.StartsWith("chara/equipment/", StringComparison.Ordinal) ||
              path.StartsWith("chara/accessory/", StringComparison.Ordinal))) return 0;
        return _icons.GetValueOrDefault(key[5..]);
    }
}
