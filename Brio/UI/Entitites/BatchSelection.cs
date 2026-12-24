using System;
using System.Collections.Generic;
using System.Linq;

namespace Brio.UI.Entitites;

// Entity IDs can be reused after a despawn. Keep only the exact instances the user saw.
internal sealed class BatchSelection<T> where T : class
{
    private readonly HashSet<T> selected = new(ReferenceEqualityComparer.Instance);
    public T? Anchor { get; private set; }
    public int Count => selected.Count;
    public bool Contains(T item) => selected.Contains(item);

    public void Clear()
    {
        selected.Clear();
        Anchor = null;
    }

    public void Retain(IEnumerable<T> visible)
    {
        var current = new HashSet<T>(visible, ReferenceEqualityComparer.Instance);
        selected.IntersectWith(current);
        if (Anchor != null && !current.Contains(Anchor)) Anchor = null;
    }

    public void Add(IEnumerable<T> items)
    {
        foreach (var item in items)
        {
            selected.Add(item);
            Anchor ??= item;
        }
    }

    public void SameName(IEnumerable<T> visible, Func<T, string> name)
    {
        if (Anchor is not { } anchor) return;
        var value = name(anchor);
        if (string.IsNullOrWhiteSpace(value)) return;
        selected.Clear();
        Add(visible.Where(item => item.GetType() == anchor.GetType() && name(item) == value));
    }

    public void Click(List<T> visible, T item, bool shift, bool additive)
    {
        if (shift && Range(visible, Anchor, item) is { } range)
        {
            if (!additive) selected.Clear();
            Add(range);
            return;
        }
        if (!selected.Add(item)) selected.Remove(item);
        Anchor = item;
    }

    public static List<T>? Range(List<T> visible, T? anchor, T end)
    {
        if (anchor == null) return null;
        var a = visible.FindIndex(item => ReferenceEquals(item, anchor));
        var b = visible.FindIndex(item => ReferenceEquals(item, end));
        if (a < 0 || b < 0) return null;
        return visible.GetRange(Math.Min(a, b), Math.Abs(a - b) + 1);
    }
}
