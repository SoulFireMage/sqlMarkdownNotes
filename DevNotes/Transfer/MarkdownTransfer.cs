using System.IO;
using DevNotes.Data;
using DevNotes.Folders;

namespace DevNotes.Transfer;

/// <summary>A file chosen for import, with the sub-directory it sat in when a whole directory was imported.</summary>
public sealed record ImportFile(string Path, IReadOnlyList<string> SubFolders);

public sealed record ImportItem(ImportFile File, ParsedMarkdownFile Parsed)
{
    public bool IsTemplate(bool allAsTemplates) => allAsTemplates || Parsed.Kind == MarkdownFileKind.Template;
}

public sealed class ImportSummary
{
    public int Notes { get; set; }
    public int TemplatesCreated { get; set; }
    public int TemplatesReplaced { get; set; }
    public int TemplatesSkipped { get; set; }
    public List<string> Failures { get; } = new();

    public string Describe()
    {
        var parts = new List<string>();
        if (Notes > 0) parts.Add(Notes == 1 ? "1 note" : $"{Notes} notes");
        if (TemplatesCreated > 0) parts.Add(TemplatesCreated == 1 ? "1 new template" : $"{TemplatesCreated} new templates");
        if (TemplatesReplaced > 0) parts.Add($"{TemplatesReplaced} template(s) replaced");

        var text = parts.Count == 0 ? "Nothing was imported." : "Imported " + string.Join(", ", parts) + ".";
        if (TemplatesSkipped > 0) text += $"\n{TemplatesSkipped} template(s) skipped - a template with that name already exists.";
        if (Failures.Count > 0)
            text += $"\n\n{Failures.Count} file(s) could not be imported:\n" + string.Join("\n", Failures.Take(10));
        return text;
    }
}

/// <summary>
/// Moving markdown in and out of the database as .md files (format in
/// <see cref="MarkdownFile"/>). No UI here: the window picks the files and
/// asks the questions, this does the reading and writing.
/// </summary>
public static class MarkdownTransfer
{
    private const long MaxImportBytes = 20 * 1024 * 1024;   // a note is text; anything this big is a mistake

    /// <summary>Every .md / .markdown file under a directory, remembering each one's sub-directory.</summary>
    public static IReadOnlyList<ImportFile> FilesUnder(string directory)
    {
        var root = Path.GetFullPath(directory);
        return Directory.EnumerateFiles(root, "*.*", SearchOption.AllDirectories)
            .Where(IsMarkdownFile)
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .Select(f =>
            {
                var relative = Path.GetRelativePath(root, Path.GetDirectoryName(f)!);
                var parts = relative == "." ? Array.Empty<string>()
                    : relative.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
                return new ImportFile(f, parts);
            })
            .ToList();
    }

    public static bool IsMarkdownFile(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".md" or ".markdown" or ".txt";

    /// <summary>Reads and classifies the files. Nothing is written; unreadable files go to <paramref name="failures"/>.</summary>
    public static IReadOnlyList<ImportItem> Read(IEnumerable<ImportFile> files, List<string> failures)
    {
        var items = new List<ImportItem>();
        foreach (var file in files)
        {
            try
            {
                if (new FileInfo(file.Path).Length > MaxImportBytes)
                {
                    failures.Add($"{Path.GetFileName(file.Path)} - larger than 20 MB");
                    continue;
                }

                var text = File.ReadAllText(file.Path);   // detects UTF-8/16 BOMs, defaults to UTF-8
                items.Add(new ImportItem(file, MarkdownFile.Parse(text, file.Path)));
            }
            catch (Exception ex)
            {
                failures.Add($"{Path.GetFileName(file.Path)} - {ex.Message}");
            }
        }

        return items;
    }

    /// <summary>
    /// Writes the items to the database. Templates go to Kat.NoteTemplates
    /// (an existing name is replaced only if <paramref name="replaceTemplates"/>).
    /// Notes are always added as new notes. A note DevNotes exported goes to the
    /// folder in its front matter (or <paramref name="defaultFolderPath"/> if it
    /// had none); a plain markdown file goes to <paramref name="defaultFolderPath"/>
    /// plus the sub-directory it was imported from. Missing folders are created.
    /// </summary>
    public static ImportSummary Import(
        NoteRepository repository, string machine, IReadOnlyList<ImportItem> items,
        bool allAsTemplates, IReadOnlyList<string> defaultFolderPath, bool replaceTemplates,
        ImportSummary? summary = null)
    {
        summary ??= new ImportSummary();
        var folderIds = new Dictionary<string, int?>(StringComparer.CurrentCultureIgnoreCase);

        int? FolderFor(IReadOnlyList<string> path)
        {
            var key = string.Join("\u001f", path);
            if (!folderIds.TryGetValue(key, out var id))
                folderIds[key] = id = repository.EnsureFolderPath(path, machine);
            return id;
        }

        foreach (var item in items)
        {
            var parsed = item.Parsed;
            try
            {
                if (item.IsTemplate(allAsTemplates))
                {
                    var result = repository.SaveTemplate(parsed.Name, parsed.Content, machine, replaceTemplates);
                    switch (result)
                    {
                        case TemplateSaveResult.Created: summary.TemplatesCreated++; break;
                        case TemplateSaveResult.Replaced: summary.TemplatesReplaced++; break;
                        default: summary.TemplatesSkipped++; break;
                    }
                    continue;
                }

                // A file DevNotes exported says where it belongs (no folder =
                // it was unfiled, so it goes where the user is importing to).
                // A plain markdown file is filed by the directory it was in.
                var path = parsed.Kind is not null
                    ? (parsed.FolderPath.Count > 0 ? parsed.FolderPath : defaultFolderPath)
                    : defaultFolderPath.Concat(item.File.SubFolders).ToList();

                var title = parsed.Name.Length > 200 ? parsed.Name[..200] : parsed.Name;
                repository.Create(title, parsed.Content, machine, Array.Empty<string>(), FolderFor(path));
                summary.Notes++;
            }
            catch (Exception ex)
            {
                summary.Failures.Add($"{Path.GetFileName(item.File.Path)} - {ex.Message}");
            }
        }

        return summary;
    }

    /// <summary>
    /// Writes notes as .md files under <paramref name="targetDirectory"/>,
    /// mirroring the folder tree below <paramref name="root"/> as
    /// sub-directories. Each file's front matter also carries its full folder
    /// path, so importing it elsewhere rebuilds the same structure.
    /// </summary>
    /// <returns>How many files were written.</returns>
    public static int ExportNotes(
        NoteRepository repository, IEnumerable<int> noteIds,
        IReadOnlyDictionary<int, FolderNode> folderById, FolderNode root, string targetDirectory)
    {
        Directory.CreateDirectory(targetDirectory);
        var written = 0;

        foreach (var noteId in noteIds)
        {
            var note = repository.Get(noteId);
            if (note is null) continue;   // deleted since the list was read

            var folder = note.FolderId is { } id && folderById.TryGetValue(id, out var node) ? node : null;

            // Sub-directories for the folders between the exported root and the note's own folder.
            var segments = new List<string>();
            for (var n = folder; n is { Kind: FolderNodeKind.Folder } && !ReferenceEquals(n, root); n = n.Parent)
                segments.Insert(0, MarkdownFile.SafeFileName(n.Name));

            var directory = Path.Combine(new[] { targetDirectory }.Concat(segments).ToArray());
            Directory.CreateDirectory(directory);

            var text = MarkdownFile.ForNote(note.Title, folder?.Path, note.EditedDate, note.EditedOn, note.Content);
            File.WriteAllText(MarkdownFile.UniquePath(directory, MarkdownFile.SafeFileName(note.Title)), text, MarkdownFile.FileEncoding);
            written++;
        }

        return written;
    }

    public static int ExportTemplates(IEnumerable<NoteTemplate> templates, string targetDirectory)
    {
        Directory.CreateDirectory(targetDirectory);
        var written = 0;
        foreach (var template in templates)
        {
            var path = MarkdownFile.UniquePath(targetDirectory, MarkdownFile.SafeFileName(template.Name));
            File.WriteAllText(path, MarkdownFile.ForTemplate(template.Name, template.Content), MarkdownFile.FileEncoding);
            written++;
        }
        return written;
    }

    /// <summary>A new directory for an export, so files never land loose among whatever is already there.</summary>
    public static string NewExportDirectory(string parent, string name)
    {
        var baseName = $"{MarkdownFile.SafeFileName(name)} {DateTime.Now:yyyy-MM-dd}";
        var path = Path.Combine(parent, baseName);
        for (var n = 2; Directory.Exists(path) || File.Exists(path); n++)
            path = Path.Combine(parent, $"{baseName} ({n})");
        return path;
    }
}
