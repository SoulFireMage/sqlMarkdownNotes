using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DevNotes.Diagnostics;
using Microsoft.Data.SqlClient;

namespace DevNotes.Config;

/// <summary>
/// Stores the saved connections on disk, encrypted with DPAPI at
/// <see cref="DataProtectionScope.CurrentUser"/> scope.
///
/// The blob is keyed to the Windows user profile on that machine, so copying it
/// to another machine (or another user profile) makes it inert - Unprotect
/// throws and the book comes back empty, which sends the app back to the
/// connection dialog. That is correct and intended: each machine does its own
/// setup.
/// </summary>
public static class ConnectionStore
{
    /// <summary>Full path of the encrypted credential file. Exposed for diagnostics only.</summary>
    public static string ConfigPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DevNotes", "connection.dat");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    /// <summary>Every saved profile plus the active one. Empty if there is nothing stored.</summary>
    public static ConnectionBook Load()
    {
        var text = LoadRaw();
        if (string.IsNullOrWhiteSpace(text)) return new ConnectionBook();

        try
        {
            var book = JsonSerializer.Deserialize<ConnectionBook>(text, JsonOptions);
            if (book is null) return new ConnectionBook();

            book.Normalise();
            return book;
        }
        catch (JsonException)
        {
            // Not JSON, so this file was written by the first build, which stored
            // a bare connection string. Not logged with the exception: its
            // message can quote the decrypted text, which holds the password.
            Log.Info("Stored connections are in the legacy format - migrating");
            return MigrateLegacyConnectionString(text);
        }
    }

    /// <summary>
    /// Writes the whole book as one protected blob. Written to a temporary file
    /// and then moved into place, so an interrupted write cannot leave a
    /// truncated credentials file behind.
    /// </summary>
    public static void Save(ConnectionBook book)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath)!);

        var json = JsonSerializer.Serialize(book, JsonOptions);
        var cipher = ProtectedData.Protect(
            Encoding.UTF8.GetBytes(json),
            optionalEntropy: null,
            scope: DataProtectionScope.CurrentUser);

        var temporaryPath = ConfigPath + ".tmp";
        File.WriteAllBytes(temporaryPath, cipher);
        File.Move(temporaryPath, ConfigPath, overwrite: true);
    }

    /// <summary>Removes the stored connections so the next start asks for them again.</summary>
    public static void Clear()
    {
        if (File.Exists(ConfigPath)) File.Delete(ConfigPath);
    }

    private static string? LoadRaw()
    {
        if (!File.Exists(ConfigPath)) return null;
        try
        {
            var plain = ProtectedData.Unprotect(
                File.ReadAllBytes(ConfigPath), null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(plain);
        }
        catch (CryptographicException ex)
        {
            Log.Warn($"Could not decrypt {ConfigPath} - the connection will be asked for again", ex);
            return null;   // profile changed or file corrupt - ask again
        }
    }

    /// <summary>
    /// Wraps a connection string written by the first build into a single
    /// profile, so an existing setup keeps working. The next Save rewrites the
    /// file in the book format.
    /// </summary>
    private static ConnectionBook MigrateLegacyConnectionString(string connectionString)
    {
        var book = new ConnectionBook();

        try
        {
            var builder = new SqlConnectionStringBuilder(connectionString);

            var profile = new ConnectionProfile
            {
                Name = "Default",
                Server = builder.DataSource,
                Database = builder.InitialCatalog,
                UserId = builder.UserID,
                Password = builder.Password
            };

            profile.Normalise();
            book.Profiles.Add(profile);
            book.ActiveId = profile.Id;
        }
        catch (ArgumentException)
        {
            // Unparseable - start clean rather than carrying a broken profile.
            // The exception is not logged: it would echo the connection string.
            Log.Warn("The legacy stored connection could not be parsed - starting clean");
        }

        return book;
    }
}