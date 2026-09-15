namespace DevNotes.Data;

/// <summary>
/// Timestamps are stored UTC (<c>SYSUTCDATETIME()</c>) in <c>DATETIME2(0)</c>
/// columns and are converted to local time for display only.
/// SqlClient materialises DATETIME2 as a DateTime with
/// <see cref="DateTimeKind.Unspecified"/>, so the kind has to be stated
/// explicitly before converting.
/// </summary>
internal static class Timestamps
{
    private const string DisplayFormat = "yyyy-MM-dd HH:mm";

    public static DateTime ToLocal(DateTime utcFromSql) =>
        DateTime.SpecifyKind(utcFromSql, DateTimeKind.Utc).ToLocalTime();

    public static string Format(DateTime utcFromSql) =>
        ToLocal(utcFromSql).ToString(DisplayFormat);

    /// <summary>Time only, for messages such as the save-conflict dialog.</summary>
    public static string FormatTime(DateTime utcFromSql) =>
        ToLocal(utcFromSql).ToString("HH:mm");
}