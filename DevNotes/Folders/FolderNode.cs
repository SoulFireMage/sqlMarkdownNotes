using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using DevNotes.Data;

namespace DevNotes.Folders;

public enum FolderNodeKind
{
    /// <summary>The root: every note, whatever its folder. Top-level folders are its children.</summary>
    All,

    /// <summary>Notes that are in no folder.</summary>
    Unfiled,

    /// <summary>A real folder in <c>Kat.Folders</c>.</summary>
    Folder
}

/// <summary>
/// One node of the folder tree in the list pane. Rebuilt from the flat folder
/// and note lists on every reload, so it holds no state of its own beyond
/// what the TreeView binds to (expanded / selected / drop highlight).
/// </summary>
public sealed class FolderNode : INotifyPropertyChanged
{
    private bool _isExpanded;
    private bool _isSelected;
    private bool _isDropTarget;

    private FolderNode(FolderNodeKind kind, int? folderId, string name, FolderNode? parent)
    {
        Kind = kind;
        FolderId = folderId;
        Name = name;
        Parent = parent;
    }

    public FolderNodeKind Kind { get; }

    /// <summary>Set only for <see cref="FolderNodeKind.Folder"/>.</summary>
    public int? FolderId { get; }

    public string Name { get; }

    public FolderNode? Parent { get; }

    public ObservableCollection<FolderNode> Children { get; } = new();

    /// <summary>Notes in this folder and every folder below it, among the notes listed (so a search narrows it).</summary>
    public int Count { get; private set; }

    public string CountText => Count > 0 ? Count.ToString() : string.Empty;

    /// <summary>Stable identity across rebuilds: remembered selection, and settings.</summary>
    public string Key => Kind switch
    {
        FolderNodeKind.All => "all",
        FolderNodeKind.Unfiled => "unfiled",
        _ => $"folder:{FolderId}"
    };

    /// <summary>"SQL / Performance" - for menus and the status bar.</summary>
    public string Path => Parent is { Kind: FolderNodeKind.Folder } p ? $"{p.Path} / {Name}" : Name;

    public bool IsExpanded
    {
        get => _isExpanded;
        set => Set(ref _isExpanded, value);
    }

    public bool IsSelected
    {
        get => _isSelected;
        set => Set(ref _isSelected, value);
    }

    /// <summary>Highlights the node while something is dragged over it.</summary>
    public bool IsDropTarget
    {
        get => _isDropTarget;
        set => Set(ref _isDropTarget, value);
    }

    public IEnumerable<FolderNode> SelfAndDescendants()
    {
        yield return this;
        foreach (var child in Children)
        foreach (var node in child.SelfAndDescendants())
            yield return node;
    }

    /// <summary>True when this node is <paramref name="other"/> or sits somewhere below it.</summary>
    public bool IsWithin(FolderNode other)
    {
        for (var node = this; node is not null; node = node.Parent)
            if (ReferenceEquals(node, other)) return true;
        return false;
    }

    /// <summary>
    /// Does this node list <paramref name="note"/>? A folder lists its own
    /// notes and those of its subfolders, so a topic includes its subtopics.
    /// </summary>
    public bool Lists(NoteSummary note, IReadOnlyDictionary<int, FolderNode> byId) => Kind switch
    {
        FolderNodeKind.All => true,
        FolderNodeKind.Unfiled => note.FolderId is not { } id || !byId.ContainsKey(id),
        _ => note.FolderId is { } id && byId.TryGetValue(id, out var home) && home.IsWithin(this)
    };

    /// <summary>
    /// Builds the tree: "All notes" (holding the top-level folders) and then
    /// "Unfiled". Folders are sorted by name, and counted from
    /// <paramref name="notes"/>. A note filed in a folder that is not in
    /// <paramref name="folders"/> (deleted meanwhile) counts as unfiled.
    /// </summary>
    public static (IReadOnlyList<FolderNode> Roots, IReadOnlyDictionary<int, FolderNode> ById) Build(
        IReadOnlyList<Folder> folders,
        IReadOnlyList<NoteSummary> notes,
        ISet<int> expandedFolderIds,
        bool allExpanded)
    {
        var all = new FolderNode(FolderNodeKind.All, null, "All notes", null) { IsExpanded = allExpanded };
        var unfiled = new FolderNode(FolderNodeKind.Unfiled, null, "Unfiled", null);

        var byId = new Dictionary<int, FolderNode>();
        var childrenOf = folders
            .GroupBy(f => f.ParentFolderId ?? 0)
            .ToDictionary(g => g.Key, g => g.OrderBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase).ToList());

        void AddChildren(FolderNode parent, int parentKey, int depth)
        {
            // Depth guard: the database refuses cycles, but a tree built from
            // bad data must still terminate.
            if (depth > 64 || !childrenOf.TryGetValue(parentKey, out var children)) return;

            foreach (var folder in children)
            {
                if (byId.ContainsKey(folder.FolderId)) continue;

                var node = new FolderNode(FolderNodeKind.Folder, folder.FolderId, folder.Name, parent)
                {
                    IsExpanded = expandedFolderIds.Contains(folder.FolderId)
                };
                byId[folder.FolderId] = node;
                parent.Children.Add(node);
                AddChildren(node, folder.FolderId, depth + 1);
            }
        }

        AddChildren(all, 0, 0);

        // Counts: each note adds one to its folder and every ancestor.
        foreach (var note in notes)
        {
            all.Count++;
            if (note.FolderId is { } id && byId.TryGetValue(id, out var home))
            {
                for (var node = home; node is { Kind: FolderNodeKind.Folder }; node = node.Parent)
                    node.Count++;
            }
            else
            {
                unfiled.Count++;
            }
        }

        return (new[] { all, unfiled }, byId);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Set(ref bool field, bool value, [CallerMemberName] string? name = null)
    {
        if (field == value) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
