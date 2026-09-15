using System.Text.Json.Serialization;

namespace DevNotes.Config;

/// <summary>
/// The decrypted contents of <c>connection.dat</c>: every saved profile, plus
/// which one is active. Serialised to JSON and then protected with DPAPI as a
/// single blob - so credentials stay encrypted at rest and the file is inert on
/// any other machine or Windows profile.
/// </summary>
public sealed class ConnectionBook
{
    public List<ConnectionProfile> Profiles { get; set; } = new();

    public string? ActiveId { get; set; }

    /// <summary>Navigation only - never serialised, or the active profile would be echoed twice.</summary>
    [JsonIgnore]
    public ConnectionProfile? Active => Find(ActiveId);

    public ConnectionProfile? Find(string? id) =>
        id is null ? null : Profiles.FirstOrDefault(p => p.Id == id);

    /// <summary>
    /// Removes a profile. The active profile is refused, and the last profile
    /// cannot be removed at all - the app always needs somewhere to connect to.
    /// </summary>
    public bool TryRemove(string id)
    {
        if (Profiles.Count <= 1) return false;
        if (id == ActiveId) return false;

        return Profiles.RemoveAll(p => p.Id == id) > 0;
    }

    public void Normalise()
    {
        foreach (var profile in Profiles)
            profile.Normalise();

        if (Active is null)
            ActiveId = Profiles.FirstOrDefault()?.Id;
    }
}