using System.ComponentModel;
using PCPorter.Core.Drives;
using PCPorter.Migration;
using PCPorter.Migration.Items;
using PCPorter.Migration.Settings;
using PCPorter.Migration.Restore;

namespace PCPorter.App.Move;

/// <summary>
/// One line of the review tree (plan 4.3 step 5): an item, a group (a user's folder, a settings group) or a step, with a
/// three-state tick. Ticking a parent ticks every step under it that can be ticked; a parent shows ticked, unticked or
/// partly ticked from its children. Locked steps (checklist only, blocked by Defender, another account's move) never change.
/// </summary>
public sealed class ReviewNode : INotifyPropertyChanged
{
    readonly List<ReviewNode> _children = [];
    bool? _checked;

    ReviewNode(string label, string? itemId, ReviewEntry? entry, bool locked)
    {
        Label = label;
        ItemId = itemId;
        Entry = entry;
        Locked = locked;
    }

    public string Label { get; }
    public string? ItemId { get; }
    /// <summary>The step this line stands for; null for an item or a group.</summary>
    public ReviewEntry? Entry { get; }
    public bool Locked { get; private set; }
    public bool CanTick => !Locked;
    public ReviewNode? Parent { get; private set; }
    public IReadOnlyList<ReviewNode> Children => _children;
    /// <summary>Under the label: the size, a file conflict, the reason it is ticked or not, a failed preview.</summary>
    public string? Detail { get; private set; }
    public long Bytes { get; private set; }

    /// <summary>True ticked, false not, null partly (a parent with some steps ticked).</summary>
    public bool? IsChecked
    {
        get => _checked;
        set
        {
            if (Locked) return;
            var on = value ?? true;                          // a click on a partly ticked box ticks everything under it
            if (on == _checked) return;
            SetDown(on);
            Parent?.Recount();
        }
    }

    bool _expanded;

    /// <summary>The line is open (its children shown); the backup's selection tree opens its folders at once.</summary>
    public bool IsExpanded
    {
        get => _expanded;
        set
        {
            if (value == _expanded) return;
            _expanded = value;
            PropertyChanged?.Invoke(this, new(nameof(IsExpanded)));
        }
    }

    /// <summary>The words Narrator reads for the line: label, state and detail.</summary>
    public string SpokenName => Label + (Detail is { Length: > 0 } d ? ". " + d : "");

    public event PropertyChangedEventHandler? PropertyChanged;

    void SetDown(bool on)
    {
        if (Locked) return;
        if (_children.Count == 0) Set(on);
        else
        {
            foreach (var c in _children) c.SetDown(on);
            Set(StateOf(_children));
            Resummarize();
        }
    }

    void Recount()
    {
        Set(StateOf(_children));
        Resummarize();
        Parent?.Recount();
    }

    void Resummarize()
    {
        var detail = Summary(this);
        if (detail == Detail) return;
        Detail = detail;
        PropertyChanged?.Invoke(this, new(nameof(Detail)));
        PropertyChanged?.Invoke(this, new(nameof(SpokenName)));
    }

    void Set(bool? value)
    {
        if (value == _checked) return;
        _checked = value;
        PropertyChanged?.Invoke(this, new(nameof(IsChecked)));
    }

    /// <summary>The state of a parent from its children: only the ones that can be ticked count; none: not ticked.</summary>
    public static bool? StateOf(IReadOnlyList<ReviewNode> children)
    {
        var open = children.Where(c => !c.Locked).ToList();
        if (open.Count == 0) return false;
        if (open.All(c => c._checked == true)) return true;
        if (open.All(c => c._checked == false)) return false;
        return null;
    }

    /// <summary>The tree of a review: item &gt; group &gt; step. An item whose preview failed is a locked line with the reason.</summary>
    public static IReadOnlyList<ReviewNode> Build(RestoreReview review)
    {
        var roots = new List<ReviewNode>();
        foreach (var item in review.Items)
        {
            var node = new ReviewNode(ItemLabel(item.Id), item.Id, null, false);
            if (item.Error is { } error) { node.Locked = true; node.Detail = "Could not be read from the backup: " + error; node._checked = false; roots.Add(node); continue; }
            if (item.Groups.Count == 0) continue;
            foreach (var g in item.Groups)
            {
                var group = new ReviewNode(string.IsNullOrEmpty(g.Label) ? ItemLabel(item.Id) : g.Label, item.Id, null, false) { Parent = node };
                foreach (var e in g.Entries)
                {
                    var leaf = new ReviewNode(e.Label, item.Id, e, e.Locked) { Parent = group, _checked = e.Selected && !e.Locked, Bytes = e.Bytes ?? 0 };
                    leaf.Detail = Join(e.Bytes is { } b && b > 0 ? SaveDrive.Size(b) : null, MoveRules.ConflictText(e.Conflict), e.Reason);
                    group._children.Add(leaf);
                }
                group.Locked = group._children.All(c => c.Locked);
                group.Bytes = group._children.Sum(c => c.Bytes);
                group._checked = StateOf(group._children);
                group.Detail = Summary(group);
                node._children.Add(group);
            }
            node.Locked = node._children.All(c => c.Locked);
            node.Bytes = node._children.Sum(c => c.Bytes);
            node._checked = StateOf(node._children);
            node.Detail = Summary(node);
            roots.Add(node);
        }
        return roots;
    }

    static string? Summary(ReviewNode n)
    {
        var steps = n.Leaves().ToList();
        int ticked = steps.Count(s => s._checked == true);
        var size = n.Bytes > 0 ? SaveDrive.Size(n.Bytes) : null;
        return n.Locked ? Join(size, "Shown for your information: done by hand, or not restored.")
            : Join(size, $"{ticked} of {steps.Count(s => !s.Locked)} ticked");
    }

    IEnumerable<ReviewNode> Leaves() => _children.Count == 0 ? [this] : _children.SelectMany(c => c.Leaves());

    /// <summary>The ticked steps, as the run takes them.</summary>
    public static IReadOnlyList<RestoreAction> Selected(IEnumerable<ReviewNode> roots) =>
        roots.SelectMany(r => r.Leaves())
            .Where(l => l.Entry is not null && !l.Locked && l._checked == true)
            .Select(l => new RestoreAction(l.ItemId!, l.Entry!.Key, l.Entry.Label, l.Entry.Json))
            .ToList();

    /// <summary>Every step that can be ticked and whether it is (the backup's selection tree reads its ticks back).</summary>
    public static IReadOnlyList<(string ItemId, string Key, bool On)> Ticks(IEnumerable<ReviewNode> roots) =>
        roots.SelectMany(r => r.Leaves()).Where(l => l.Entry is not null && !l.Locked).Select(l => (l.ItemId!, l.Entry!.Key, l._checked == true)).ToList();

    /// <summary>Space on a line of the tree (the line selected with the arrow keys, not its box): its tick flips.</summary>
    public bool Toggle()
    {
        if (Locked) return false;
        IsChecked = _checked != true;
        return true;
    }

    /// <summary>The ticked steps and their size, for the line above the Restore button.</summary>
    public static (int Steps, long Bytes) Totals(IEnumerable<ReviewNode> roots)
    {
        var ticked = roots.SelectMany(r => r.Leaves()).Where(l => l.Entry is not null && !l.Locked && l._checked == true).ToList();
        return (ticked.Count, ticked.Sum(l => l.Bytes));
    }

    /// <summary>The item's name in the tree.</summary>
    public static string ItemLabel(string id) => id switch
    {
        MigrationIds.Files => "Files",
        MigrationIds.Secrets => "Secrets (Wi-Fi keys, certificates, SSH keys, vaults)",
        _ when id == AppsItem.Folder => "Apps",
        _ when id == AppDataItem.ItemId => "App data (settings of your apps)",
        _ when id == SettingsItem.ItemId => "Windows settings",
        _ when id == BrowsersItem.ItemId => "Browsers (bookmarks and passwords)",
        _ when id == ChecklistItem.ItemId => "To do by hand (checklist)",
        _ when id == DesktopPhotoItem.ItemId => "Desktop icon positions",
        _ when id == AppShortcutsItem.ItemId => "Shortcuts to apps",
        _ => id,
    };

    static string? Join(params string?[] parts)
    {
        var s = string.Join(". ", parts.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p!.TrimEnd('.')));
        return s.Length == 0 ? null : s + ".";
    }
}
