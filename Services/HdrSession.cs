using System;
using System.Collections.Generic;
using System.Linq;

namespace GraphiteCompanion.Services;

internal sealed class HdrSession(Func<List<HdrTarget>> read, Action<HdrTarget, bool> set,
    Func<string?> selectedKey, HashSet<string> enabledHere, Action ownershipChanged)
{
    private bool active;
    public bool HasPendingRestore => enabledHere.Any(key => !active || !IsSelected(key));
    private bool IsSelected(string key) => string.Equals(key, selectedKey(), StringComparison.OrdinalIgnoreCase);

    private HdrTarget Selected(List<HdrTarget> displays)
    {
        if (selectedKey() is not { } key) throw new InvalidOperationException("Выберите монитор в настройках HDR.");
        var matches = HdrDisplays.Selected(displays, key);
        if (matches.Count == 0) throw new InvalidOperationException("Выбранный монитор HDR отключён или недоступен.");
        return matches[0];
    }

    public void Update(bool matching)
    {
        if (active == matching && !HasPendingRestore) return;
        var displays = read();
        foreach (var key in enabledHere.ToArray())
        {
            if (matching && IsSelected(key)) continue;
            var previous = HdrDisplays.Selected(displays, key);
            if (previous.Count == 0) continue;
            if (previous[0].Enabled) set(previous[0], false);
            enabledHere.Remove(key);
            ownershipChanged();
        }
        if (matching && !active)
        {
            var target = Selected(displays);
            if (!target.Enabled)
            {
                set(target, true);
                enabledHere.Add(target.Key);
                ownershipChanged();
            }
        }
        active = matching;
    }

    public bool Toggle(bool matching)
    {
        var target = Selected(read());
        set(target, !target.Enabled);
        if (enabledHere.Remove(target.Key)) ownershipChanged();
        active = matching;
        return !target.Enabled;
    }
}
