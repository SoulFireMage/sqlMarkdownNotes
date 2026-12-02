using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using DevNotes.Data;
using DevNotes.Folders;

namespace DevNotes;

/// <summary>
/// The folder tree above the note list.
///
/// Folders are a view over the same search result the flat list always used:
/// <see cref="NoteRepository.List"/> returns every matching note with its
/// <c>FolderId</c>, the tree is built and counted on the client, and picking a
/// folder narrows the list without another round trip. So search is scoped to
/// the selected folder, and the counts in the tree show where the matches are.
///
/// Filing a note never touches the note's row (the link is its own table), so
/// moving the open note - or a note open on the other machine - can never
/// cause a save conflict.
/// </summary>
public partial class MainWindow
{
    /// <summary>The last server read: every note matching the search, in any folder.</summary>
    private IReadOnlyList<NoteSummary> _searchedNotes = Array.Empty<NoteSummary>();

    private IReadOnlyList<Folder> _folders = Array.Empty<Folder>();
    private IReadOnlyList<FolderNode> _folderRoots = Array.Empty<FolderNode>();
    private IReadOnlyDictionary<int, FolderNode> _folderById = new Dictionary<int, FolderNode>();

    /// <summary>Set while the tree's ItemsSource and selection are assigned in code.</summary>
    private bool _isRebuildingFolders;

    private Point? _dragStart;
    private object? _dragCandidate;
    private FolderNode? _dropHighlight;

    private void InitialiseFolderPane()
    {
        var share = _settings.FolderPaneShare();
        FolderRow.Height = new GridLength(share, GridUnitType.Star);
        NotesRow.Height = new GridLength(1 - share, GridUnitType.Star);
    }

    private void CaptureFolderPaneSettings()
    {
        var total = FolderRow.ActualHeight + NotesRow.ActualHeight;
        if (total > 0) _settings.FolderPaneRatio = FolderRow.ActualHeight / total;

        CaptureFolderExpansion();
        _settings.SelectedFolderKey = SelectedFolderNode()?.Key ?? "all";
    }

    private void CaptureFolderExpansion()
    {
        if (_folderRoots.Count == 0) return;

        _settings.AllNotesExpanded = _folderRoots[0].IsExpanded;
        _settings.ExpandedFolderIds = _folderRoots
            .SelectMany(r => r.SelfAndDescendants())
            .Where(n => n is { Kind: FolderNodeKind.Folder, IsExpanded: true, FolderId: not null })
            .Select(n => n.FolderId!.Value)
            .ToList();
    }

    // ---------------------------------------------------------------------
    // Building the tree and filtering the list
    // ---------------------------------------------------------------------

    /// <summary>
    /// Rebuilds the tree from <see cref="_folders"/> and <see cref="_searchedNotes"/>,
    /// keeping what was expanded and selected. A selected folder that has gone
    /// (deleted on the other machine) falls back to "All notes".
    /// </summary>
    private void RebuildFolderTree()
    {
        var selectedKey = SelectedFolderNode()?.Key ?? _settings.SelectedFolderKey;
        CaptureFolderExpansion();

        var (roots, byId) = FolderNode.Build(
            _folders, _searchedNotes, _settings.ExpandedFolderIds.ToHashSet(), _settings.AllNotesExpanded);

        var selected = roots.SelectMany(r => r.SelfAndDescendants()).FirstOrDefault(n => n.Key == selectedKey)
                       ?? roots[0];

        // Make sure the selection can be seen.
        for (var node = selected.Parent; node is not null; node = node.Parent)
            node.IsExpanded = true;

        _isRebuildingFolders = true;
        try
        {
            _folderRoots = roots;
            _folderById = byId;
            FolderTree.ItemsSource = roots;
            selected.IsSelected = true;
        }
        finally
        {
            _isRebuildingFolders = false;
        }

        _settings.SelectedFolderKey = selected.Key;
        UpdateNotesHeader();
    }

    /// <summary>
    /// The selected node. Read from the view model rather than
    /// <c>FolderTree.SelectedItem</c>, which lags until the item containers exist.
    /// </summary>
    private FolderNode? SelectedFolderNode() =>
        _folderRoots.SelectMany(r => r.SelfAndDescendants()).FirstOrDefault(n => n.IsSelected);

    private IReadOnlyList<NoteSummary> NotesInSelectedFolder()
    {
        var folder = SelectedFolderNode();
        if (folder is null || folder.Kind == FolderNodeKind.All) return _searchedNotes;

        return _searchedNotes.Where(n => folder.Lists(n, _folderById)).ToList();
    }

    /// <summary>The folder a note started now will be filed in: the selected folder, if it is a real one.</summary>
    private int? FolderForNewNote() =>
        SelectedFolderNode() is { Kind: FolderNodeKind.Folder } folder ? folder.FolderId : null;

    private string? FolderPath(int? folderId) =>
        folderId is { } id && _folderById.TryGetValue(id, out var node) ? node.Path : null;

    private void UpdateNotesHeader()
    {
        var folder = SelectedFolderNode();
        NotesHeader.Text = folder is null || folder.Kind == FolderNodeKind.All
            ? "Notes"
            : $"Notes - {folder.Path}";
    }

    private void FolderTree_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (_isRebuildingFolders) return;
        if (e.NewValue is not FolderNode node) return;

        // Containers bound to IsSelected catch up after a rebuild and raise this
        // again for the node that is already selected - nothing to do then.
        if (node.Key == _settings.SelectedFolderKey) return;

        _settings.SelectedFolderKey = node.Key;
        UpdateNotesHeader();

        // Narrowing the list never closes the open note, as with search.
        ShowNotesInSelectedFolder(OpenNoteId());
    }

    // ---------------------------------------------------------------------
    // Folder commands
    // ---------------------------------------------------------------------

    private void NewFolder_Click(object sender, RoutedEventArgs e) => CreateFolder();

    private void RenameFolder_Click(object sender, RoutedEventArgs e) => RenameSelectedFolder();

    private void DeleteFolder_Click(object sender, RoutedEventArgs e) => DeleteSelectedFolder();

    private void MoveFolderToTop_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedFolderNode() is { Kind: FolderNodeKind.Folder } folder)
            MoveFolder(folder, null);
    }

    private void FolderMenu_Opened(object sender, RoutedEventArgs e)
    {
        var node = SelectedFolderNode();
        var isFolder = node?.Kind == FolderNodeKind.Folder;

        FolderMenuNew.Header = isFolder ? $"_New folder in \"{node!.Name}\"..." : "_New folder...";
        FolderMenuRename.IsEnabled = isFolder;
        FolderMenuDelete.IsEnabled = isFolder;
        FolderMenuToTop.IsEnabled = isFolder && node!.Parent?.Kind == FolderNodeKind.Folder;
    }

    private void FolderTree_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.KeyboardDevice.Modifiers != ModifierKeys.None) return;

        if (e.Key == Key.F2)
        {
            e.Handled = true;
            RenameSelectedFolder();
        }
        else if (e.Key == Key.Delete)
        {
            e.Handled = true;
            DeleteSelectedFolder();
        }
    }

    /// <summary>Right-click selects the folder under the mouse first, so the menu acts on what was clicked.</summary>
    private void FolderTree_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (FindAncestor<TreeViewItem>(e.OriginalSource as DependencyObject) is { } item)
        {
            item.IsSelected = true;
            item.Focus();
        }
    }

    private void CreateFolder()
    {
        var parent = SelectedFolderNode() is { Kind: FolderNodeKind.Folder } selected ? selected : null;

        var name = TextPromptDialog.Show(this, "New folder",
            parent is null ? "Name of the new folder:" : $"Name of the new folder inside \"{parent.Path}\":",
            maxLength: NoteRepository.MaxFolderNameLength);
        if (name is null || !IsFreeFolderName(name, parent, except: null)) return;

        try
        {
            var id = Repository.CreateFolder(name, parent?.FolderId, _machineName);

            if (parent is not null) parent.IsExpanded = true;
            else if (_folderRoots.Count > 0) _folderRoots[0].IsExpanded = true;

            _settings.SelectedFolderKey = $"folder:{id}";
            ReloadAfterFolderChange();
        }
        catch (Exception ex)
        {
            ShowError("Could not create the folder", ex);
        }
    }

    private void RenameSelectedFolder()
    {
        if (SelectedFolderNode() is not { Kind: FolderNodeKind.Folder } folder) return;

        var name = TextPromptDialog.Show(this, "Rename folder", $"New name for \"{folder.Path}\":",
            folder.Name, NoteRepository.MaxFolderNameLength);
        if (name is null || name == folder.Name) return;

        var parent = folder.Parent is { Kind: FolderNodeKind.Folder } p ? p : null;
        if (!IsFreeFolderName(name, parent, except: folder)) return;

        try
        {
            Repository.RenameFolder(folder.FolderId!.Value, name);
            ReloadAfterFolderChange();
        }
        catch (Exception ex)
        {
            ShowError("Could not rename the folder", ex);
        }
    }

    private void DeleteSelectedFolder()
    {
        if (SelectedFolderNode() is not { Kind: FolderNodeKind.Folder } folder) return;

        var destination = folder.Parent is { Kind: FolderNodeKind.Folder } parent
            ? $"\"{parent.Path}\""
            : "Unfiled (and any subfolders to the top level)";

        var answer = MessageBox.Show(this,
            $"Delete the folder \"{folder.Path}\"?\n\n" +
            $"No notes are deleted. Anything inside it moves up to {destination}.",
            "DevNotes", MessageBoxButton.OKCancel, MessageBoxImage.Question);
        if (answer != MessageBoxResult.OK) return;

        try
        {
            Repository.DeleteFolder(folder.FolderId!.Value);

            // The open note may have been in it; its new home is the parent.
            if (_current.FolderId == folder.FolderId)
                _current.FolderId = folder.Parent?.FolderId;

            _settings.SelectedFolderKey = folder.Parent?.Key ?? "all";
            ReloadAfterFolderChange();
        }
        catch (Exception ex)
        {
            ShowError("Could not delete the folder", ex);
        }
    }

    /// <summary>Sibling folders may not share a name (ignoring case) - two "SQL" folders side by side help nobody.</summary>
    private bool IsFreeFolderName(string name, FolderNode? parent, FolderNode? except)
    {
        var siblings = parent?.Children
                       ?? (IEnumerable<FolderNode>)(_folderRoots.Count > 0 ? _folderRoots[0].Children : Array.Empty<FolderNode>());

        if (!siblings.Any(s => !ReferenceEquals(s, except)
                               && string.Equals(s.Name, name.Trim(), StringComparison.CurrentCultureIgnoreCase)))
            return true;

        MessageBox.Show(this,
            $"There is already a folder called \"{name.Trim()}\" {(parent is null ? "at the top level" : $"in \"{parent.Path}\"")}.",
            "DevNotes", MessageBoxButton.OK, MessageBoxImage.Information);
        return false;
    }

    private void MoveFolder(FolderNode folder, FolderNode? newParent)
    {
        try
        {
            Repository.MoveFolder(folder.FolderId!.Value, newParent?.FolderId);
            if (newParent is not null) newParent.IsExpanded = true;
            ReloadAfterFolderChange();
        }
        catch (Exception ex)
        {
            ShowError("Could not move the folder", ex);
        }
    }

    private void MoveNote(NoteSummary note, FolderNode target)
    {
        var folderId = target.Kind == FolderNodeKind.Folder ? target.FolderId : null;

        try
        {
            Repository.MoveNote(note.NoteId, folderId);

            // The open note's RowVer is unaffected - filing is not an edit -
            // so only its folder needs updating in memory.
            if (note.NoteId == _current.NoteId)
                _current.FolderId = folderId;

            ReloadAfterFolderChange();
        }
        catch (Exception ex)
        {
            ShowError("Could not move the note", ex);
        }
    }

    /// <summary>
    /// Re-reads notes and folders after a folder change. The other machine's
    /// folder edits come in at the same time - the same as a refresh, minus the
    /// re-read of the open note, which a folder change cannot have altered.
    /// </summary>
    private void ReloadAfterFolderChange()
    {
        // Rebuilding reads the selection from the old tree, which wins over
        // the settings key; clear it so a key set by the caller takes effect.
        foreach (var node in _folderRoots.SelectMany(r => r.SelfAndDescendants()))
            node.IsSelected = false;

        LoadNoteList(OpenNoteId());
    }

    // ---------------------------------------------------------------------
    // Note list context menu: Move to folder
    // ---------------------------------------------------------------------

    private void NoteMenu_Opened(object sender, RoutedEventArgs e)
    {
        NoteMenuMoveTo.Items.Clear();

        if (NoteList.SelectedItem is not NoteSummary note)
        {
            NoteMenuMoveTo.IsEnabled = false;
            return;
        }

        NoteMenuMoveTo.IsEnabled = true;

        void Add(FolderNode target, string header)
        {
            var current = target.Kind == FolderNodeKind.Folder
                ? note.FolderId == target.FolderId
                : note.FolderId is not { } id || !_folderById.ContainsKey(id);

            var item = new MenuItem { Header = header, IsChecked = current, IsEnabled = !current };
            item.Click += (_, _) => MoveNote(note, target);
            NoteMenuMoveTo.Items.Add(item);
        }

        if (_folderRoots.Count < 2) return;

        Add(_folderRoots[1], "Unfiled");

        var folders = _folderRoots[0].SelfAndDescendants().Where(n => n.Kind == FolderNodeKind.Folder).ToList();
        if (folders.Count > 0) NoteMenuMoveTo.Items.Add(new Separator());

        // Depth-first, so each folder follows its parent; the path says where it sits.
        foreach (var folder in folders)
            Add(folder, folder.Path.Replace("_", "__"));   // a lone _ would be an access key

        if (folders.Count == 0)
            NoteMenuMoveTo.Items.Add(new MenuItem { Header = "(No folders yet - use + New above)", IsEnabled = false });
    }

    // ---------------------------------------------------------------------
    // Drag and drop: notes onto folders, folders onto folders
    // ---------------------------------------------------------------------

    private void NoteList_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        var item = FindAncestor<ListBoxItem>(e.OriginalSource as DependencyObject);
        _dragCandidate = item?.DataContext as NoteSummary;
        _dragStart = _dragCandidate is null ? null : e.GetPosition(null);
    }

    private void NoteList_PreviewMouseMove(object sender, MouseEventArgs e) => MaybeStartDrag(NoteList, e);

    private void FolderTree_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        var item = FindAncestor<TreeViewItem>(e.OriginalSource as DependencyObject);
        _dragCandidate = item?.DataContext is FolderNode { Kind: FolderNodeKind.Folder } folder ? folder : null;
        _dragStart = _dragCandidate is null ? null : e.GetPosition(null);
    }

    private void FolderTree_PreviewMouseMove(object sender, MouseEventArgs e) => MaybeStartDrag(FolderTree, e);

    private void MaybeStartDrag(DependencyObject source, MouseEventArgs e)
    {
        if (_dragStart is not { } start || _dragCandidate is null) return;

        if (e.LeftButton != MouseButtonState.Pressed)
        {
            _dragStart = null;
            return;
        }

        var delta = e.GetPosition(null) - start;
        if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;

        var payload = _dragCandidate;
        _dragStart = null;
        _dragCandidate = null;

        try
        {
            DragDrop.DoDragDrop(source, new DataObject(payload.GetType(), payload), DragDropEffects.Move);
        }
        finally
        {
            SetDropHighlight(null);
        }
    }

    private void FolderTree_DragOver(object sender, DragEventArgs e)
    {
        var target = FindAncestor<TreeViewItem>(e.OriginalSource as DependencyObject)?.DataContext as FolderNode;
        var allowed = target is not null && CanDrop(e.Data, target);

        e.Effects = allowed ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
        SetDropHighlight(allowed ? target : null);
    }

    private void FolderTree_DragLeave(object sender, DragEventArgs e) => SetDropHighlight(null);

    private void FolderTree_Drop(object sender, DragEventArgs e)
    {
        SetDropHighlight(null);

        var target = FindAncestor<TreeViewItem>(e.OriginalSource as DependencyObject)?.DataContext as FolderNode;
        if (target is null || !CanDrop(e.Data, target)) return;
        e.Handled = true;

        if (e.Data.GetData(typeof(NoteSummary)) is NoteSummary note)
            MoveNote(note, target);
        else if (e.Data.GetData(typeof(FolderNode)) is FolderNode folder)
            MoveFolder(folder, target.Kind == FolderNodeKind.Folder ? target : null);
    }

    /// <summary>
    /// What may be dropped where. A note: onto any folder or "Unfiled", but not
    /// where it already is. A folder: onto another folder or "All notes" (the
    /// top level), but never into itself or its own subfolders.
    /// </summary>
    private bool CanDrop(IDataObject data, FolderNode target)
    {
        if (data.GetData(typeof(NoteSummary)) is NoteSummary note)
        {
            return target.Kind switch
            {
                FolderNodeKind.Folder => note.FolderId != target.FolderId,
                FolderNodeKind.Unfiled => note.FolderId is { } id && _folderById.ContainsKey(id),
                _ => false
            };
        }

        if (data.GetData(typeof(FolderNode)) is FolderNode folder)
        {
            return target.Kind switch
            {
                FolderNodeKind.Folder => !target.IsWithin(folder) && !ReferenceEquals(folder.Parent, target),
                FolderNodeKind.All => folder.Parent?.Kind == FolderNodeKind.Folder,
                _ => false
            };
        }

        return false;
    }

    private void SetDropHighlight(FolderNode? node)
    {
        if (ReferenceEquals(_dropHighlight, node)) return;
        if (_dropHighlight is not null) _dropHighlight.IsDropTarget = false;
        _dropHighlight = node;
        if (node is not null) node.IsDropTarget = true;
    }

    private static T? FindAncestor<T>(DependencyObject? element) where T : DependencyObject
    {
        while (element is not null and not T)
        {
            element = element is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(element)
                : LogicalTreeHelper.GetParent(element);
        }

        return element as T;
    }
}
