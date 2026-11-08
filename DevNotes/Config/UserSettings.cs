using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using DevNotes.Diagnostics;

namespace DevNotes.Config;

/// <summary>
/// Non-secret UI state: window geometry and the persisted column widths.
/// Plain JSON on purpose - there is nothing here worth protecting, and the
/// credential file is the only thing that needs DPAPI.
/// </summary>
public sealed class UserSettings
{
    private static readonly string ConfigPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DevNotes", "settings.json");

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public double? WindowLeft { get; set; }
    public double? WindowTop { get; set; }
    public double WindowWidth { get; set; } = 1280;
    public double WindowHeight { get; set; } = 760;
    public bool WindowMaximized { get; set; }

    /// <summary>
    /// Column widths are stored as proportions of the pane area, not pixels.
    /// Pixel widths would be restored as fixed <c>GridLength</c>s, which
    /// stops the columns filling the window: widen the window and the extra
    /// space sits there unallocated. Proportions are restored as star widths, so
    /// the layout persists across restarts *and* still grows with the window.
    /// </summary>
    public double ListColumnRatio { get; set; } = 0.20;
    public double SourceColumnRatio { get; set; } = 0.40;
    public double PreviewColumnRatio { get; set; } = 0.40;

    // Legacy: the first build stored pixel widths. Kept only so an existing
    // settings file migrates cleanly; cleared during load, so they are not
    // written back.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? ListColumnWidth { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? SourceColumnWidth { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? PreviewColumnWidth { get; set; }

    /// <summary>
    /// Whether the title + markdown editor pane is shown. Hidden leaves the note
    /// list and the rendered preview, which is the read-only "pretty output" view.
    /// </summary>
    public bool EditorPaneVisible { get; set; } = true;

    /// <summary>
    /// The three column proportions, normalised and guaranteed usable. Anything
    /// nonsensical in the file falls back to the defaults rather than producing
    /// a collapsed or overflowing layout.
    /// </summary>
    public (double List, double Source, double Preview) ColumnRatios()
    {
        var total = ListColumnRatio + SourceColumnRatio + PreviewColumnRatio;

        if (ListColumnRatio <= 0 || SourceColumnRatio <= 0 || PreviewColumnRatio <= 0 || total <= 0)
            return (0.20, 0.40, 0.40);

        return (ListColumnRatio / total, SourceColumnRatio / total, PreviewColumnRatio / total);
    }

    public static UserSettings Load()
    {
        try
        {
            if (!File.Exists(ConfigPath)) return new UserSettings();
            var json = File.ReadAllText(ConfigPath);
            var settings = JsonSerializer.Deserialize<UserSettings>(json) ?? new UserSettings();
            settings.MigrateLegacyColumnWidths();
            return settings;
        }
        catch (Exception ex)
        {
            // Corrupt or unreadable settings must never stop the app starting.
            Log.Warn($"Could not read {ConfigPath} - using default settings", ex);
            return new UserSettings();
        }
    }

    /// <summary>
    /// A settings file written by the first build holds pixel column widths.
    /// Convert them to proportions once so nobody's layout jumps, then drop them
    /// so they are not written back.
    /// </summary>
    private void MigrateLegacyColumnWidths()
    {
        if (ListColumnWidth is > 0 && SourceColumnWidth is > 0 && PreviewColumnWidth is > 0)
        {
            var legacyTotal = ListColumnWidth.Value + SourceColumnWidth.Value + PreviewColumnWidth.Value;
            if (legacyTotal > 0)
            {
                ListColumnRatio = ListColumnWidth.Value / legacyTotal;
                SourceColumnRatio = SourceColumnWidth.Value / legacyTotal;
                PreviewColumnRatio = PreviewColumnWidth.Value / legacyTotal;
            }
        }

        ListColumnWidth = null;
        SourceColumnWidth = null;
        PreviewColumnWidth = null;
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath)!);
            File.WriteAllText(ConfigPath, JsonSerializer.Serialize(this, JsonOptions));
        }
        catch (Exception ex)
        {
            // Losing window geometry is not worth interrupting the user for.
            Log.Warn($"Could not save {ConfigPath}", ex);
        }
    }
}