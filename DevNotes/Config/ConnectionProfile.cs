using DevNotes.Diagnostics;
using Microsoft.Data.SqlClient;
using System.Text.Json.Serialization;

namespace DevNotes.Config;

/// <summary>
/// One saved SQL Server target. Lives in memory while the connection manager is
/// open and is persisted inside the DPAPI-encrypted book, so the password never
/// leaves that blob - it is not written to any other file and never shown in the
/// profile list.
/// </summary>
public sealed class ConnectionProfile
{
    public string Id { get; set; } = NewId();

    public string Name { get; set; } = string.Empty;

    public string Server { get; set; } = string.Empty;

    public string Database { get; set; } = string.Empty;

    /// <summary>SQL login - SQL authentication only, there is no integrated-auth path.</summary>
    public string UserId { get; set; } = string.Empty;

    public string Password { get; set; } = string.Empty;

    /// <summary>UTC. Diagnostics only, so the manager can say when it last worked.</summary>
    public DateTime? LastUsedUtc { get; set; }

    public DateTime? LastTestOkUtc { get; set; }

    /// <summary>The real SQL error text from the last failed test or switch.</summary>
    public string? LastError { get; set; }

    public static string NewId() => Guid.NewGuid().ToString("n");

    [JsonIgnore]   // computed - must not be echoed into the stored file
    public bool IsComplete =>
        !string.IsNullOrWhiteSpace(Server)
        && !string.IsNullOrWhiteSpace(Database)
        && !string.IsNullOrWhiteSpace(UserId);

    [JsonIgnore]
    public bool HasPassword => Password.Length > 0;

    /// <summary>
    /// SQL authentication only. <c>Encrypt=True</c> is SqlClient's default but is
    /// stated explicitly, and <c>TrustServerCertificate=True</c> is required
    /// because a small-shop private-cloud server usually has a self-signed
    /// certificate.
    /// </summary>
    public string BuildConnectionString() => new SqlConnectionStringBuilder
    {
        DataSource = Server.Trim(),
        InitialCatalog = Database.Trim(),
        UserID = UserId.Trim(),
        Password = Password,
        Encrypt = SqlConnectionEncryptOption.Mandatory,
        TrustServerCertificate = true,
        ConnectTimeout = 15,
        ApplicationName = "DevNotes"
    }.ConnectionString;

    /// <summary>Server\database, for the status bar and the profile list. Never the password.</summary>
    public string Describe() => string.IsNullOrWhiteSpace(Server)
        ? "(not configured)"
        : $"{Server.Trim()}\\{Database.Trim()}";

    /// <summary>A copy with a new id and " (copy)" appended to the name.</summary>
    public ConnectionProfile Clone() => new()
    {
        Name = string.IsNullOrWhiteSpace(Name) ? "(copy)" : Name + " (copy)",
        Server = Server,
        Database = Database,
        UserId = UserId,
        Password = Password
    };

    public void Normalise()
    {
        Name = Name.Trim();
        Server = Server.Trim();
        Database = Database.Trim();
        UserId = UserId.Trim();

        if (Name.Length == 0) Name = Describe();
    }

    /// <summary>
    /// Opens a connection and runs <c>SELECT 1</c>. Reports the actual exception
    /// text on failure - it is the only thing that distinguishes a
    /// certificate-chain failure from a login failure from a missing database.
    /// </summary>
    public static bool TryTest(ConnectionProfile profile, out string message)
    {
        try
        {
            using var cn = new SqlConnection(profile.BuildConnectionString());
            cn.Open();
            using var cmd = cn.CreateCommand();
            cmd.CommandText = "SELECT 1;";
            cmd.ExecuteScalar();

            message = "Connection succeeded.";
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn($"Connection test failed for {profile.Describe()}", ex);
            message = $"Connection failed: {ex.Message}";
            return false;
        }
    }
}