using System.Security.Cryptography;
using System.Text.Json;

namespace AbyssRemote.Host;

public sealed class DeviceRecord
{
    public required string Id { get; init; }
    public required string Name { get; set; }
    public required string TokenHash { get; init; }
    /// <summary>The hash of this device's second key, for the away address (1.2). Null until the
    /// device is set up for away access. A home key never works away, and an away key never
    /// works at home.</summary>
    public string? AwayTokenHash { get; set; }
    public DateTimeOffset CreatedUtc { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset LastSeenUtc { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class HostSettings
{
    public string? CertificateThumbprint { get; set; }
    public string? RootThumbprint { get; set; }
    public List<DeviceRecord> Devices { get; set; } = new();
}

/// <summary>Paired devices and certificate thumbprints in %LOCALAPPDATA%\AbyssRemote\settings.json.
/// Session secrets are never stored, only their SHA-256 hashes.</summary>
public sealed class StateStore
{
    /// <summary>A pairing lasts until the device is revoked. A browser keeps a cookie for about
    /// 400 days at most, so the cookie is set for that long and renewed whenever the device is
    /// used (see /api/v1/me).</summary>
    public static readonly TimeSpan CookieLifetime = TimeSpan.FromDays(400);

    private readonly object _sync = new();
    private readonly string _filename;
    private readonly TimeProvider _clock;
    private readonly HostSettings _settings;
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };

    public StateStore(string directory, TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
        Directory.CreateDirectory(directory);
        _filename = Path.Combine(directory, "settings.json");
        string? text;
        try { text = File.Exists(_filename) ? PatientFile.Do(() => File.ReadAllText(_filename)) : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Not damaged, only out of reach: another program has it open, or Windows refuses.
            throw new InvalidOperationException($"Cannot open {_filename}: {ex.Message} The file was NOT changed.", ex);
        }
        try { _settings = text is null ? new HostSettings() : JsonSerializer.Deserialize<HostSettings>(text, JsonOpts) ?? new HostSettings(); }
        catch (JsonException ex)
        {
            throw new InvalidOperationException(
                $"Cannot read {_filename}. Move that file somewhere safe (paired devices will need to pair again). The file was NOT changed.", ex);
        }
    }

    public string? CertificateThumbprint { get { lock (_sync) return _settings.CertificateThumbprint; } }
    public string? RootThumbprint { get { lock (_sync) return _settings.RootThumbprint; } }

    public void SetCertificateThumbprints(string leaf, string root)
    {
        lock (_sync)
        {
            if (_settings.CertificateThumbprint == leaf && _settings.RootThumbprint == root) return;
            _settings.CertificateThumbprint = leaf;
            _settings.RootThumbprint = root;
            Save();
        }
    }

    /// <summary>Device names are shown in the browser and printed on the host console, so
    /// control characters (which could rewrite console output) are removed.</summary>
    public static string CleanName(string name)
    {
        var cleaned = new string(name.Where(c => !char.IsControl(c)).ToArray()).Trim();
        return cleaned.Length > 60 ? cleaned[..60] : cleaned;
    }

    public (string Id, string Secret) Pair(string name)
    {
        var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var id = Guid.NewGuid().ToString("N");
        var now = _clock.GetUtcNow();
        lock (_sync)
        {
            _settings.Devices.Add(new DeviceRecord { Id = id, Name = CleanName(name), TokenHash = Hash(secret), CreatedUtc = now, LastSeenUtc = now });
            Save();
        }
        return (id, secret);
    }

    /// <summary>Checks a cookie of the form "{deviceId}.{secret}" in constant time. <paramref name="away"/>
    /// says which key it must match: the home key, or the away key for requests through the away
    /// address.</summary>
    public DeviceRecord? Authenticate(string? cookie, bool away = false)
    {
        if (string.IsNullOrWhiteSpace(cookie)) return null;
        var parts = cookie.Split('.', 2);
        if (parts.Length != 2 || parts[0].Length != 32 || parts[1].Length != 64) return null;
        lock (_sync)
        {
            var device = _settings.Devices.FirstOrDefault(d => d.Id == parts[0]);
            if (device is null) return null;
            string? stored = away ? device.AwayTokenHash : device.TokenHash;
            if (stored is null) return null;
            byte[] expected, given;
            try
            {
                expected = Convert.FromHexString(stored);
                given = Convert.FromHexString(Hash(parts[1]));
            }
            catch (FormatException) { return null; }
            return CryptographicOperations.FixedTimeEquals(given, expected) ? device : null;
        }
    }

    /// <summary>Gives a paired device a new away key (replacing an older one) and returns the
    /// secret for its away cookie, or null when the device is gone.</summary>
    public (string Secret, string Name)? SetAwayKey(string id)
    {
        var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        lock (_sync)
        {
            var device = _settings.Devices.FirstOrDefault(d => d.Id == id);
            if (device is null) return null;
            device.AwayTokenHash = Hash(secret);
            Save();
            return (secret, device.Name);
        }
    }

    /// <summary>Forgets every away key, so no device can use the away address until it is set up
    /// again. Runs whenever the server starts with away access off. Returns how many were removed.</summary>
    public int ClearAwayKeys()
    {
        lock (_sync)
        {
            int count = 0;
            foreach (var device in _settings.Devices.Where(d => d.AwayTokenHash is not null))
            {
                device.AwayTokenHash = null;
                count++;
            }
            if (count > 0) Save();
            return count;
        }
    }

    /// <summary>Live connections call this before acting, so a revocation applies mid-session.</summary>
    public bool IsActive(string id)
    {
        lock (_sync) return _settings.Devices.Any(d => d.Id == id);
    }

    public IReadOnlyList<object> Devices()
    {
        lock (_sync)
            return _settings.Devices
                .Select(d => (object)new { id = d.Id, name = d.Name, createdUtc = d.CreatedUtc, lastSeenUtc = d.LastSeenUtc, away = d.AwayTokenHash is not null })
                .ToList();
    }

    public int RevokeAll()
    {
        lock (_sync)
        {
            int count = _settings.Devices.Count;
            _settings.Devices.Clear();
            Save();
            return count;
        }
    }

    public bool Revoke(string id)
    {
        lock (_sync)
        {
            int removed = _settings.Devices.RemoveAll(d => d.Id == id);
            if (removed > 0) Save();
            return removed > 0;
        }
    }

    public void UpdateSeen(string id)
    {
        lock (_sync)
        {
            var device = _settings.Devices.FirstOrDefault(d => d.Id == id);
            var now = _clock.GetUtcNow();
            if (device is null || now - device.LastSeenUtc < TimeSpan.FromMinutes(5)) return;
            device.LastSeenUtc = now;
            Save();
        }
    }

    private static string Hash(string token) => Convert.ToHexString(SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(token)));

    private void Save()
    {
        string temp = _filename + ".tmp";
        string json = JsonSerializer.Serialize(_settings, JsonOpts);
        try
        {
            PatientFile.Do(() =>
            {
                File.WriteAllText(temp, json);
                File.Move(temp, _filename, true);
                return true;
            });
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* the next save replaces it */ }
        }
    }
}

/// <summary>Reading or replacing a file can fail for a moment while another program has it open:
/// an antivirus looking at it right after Windows started, a backup, an indexer. Waiting a
/// little is all it takes, so a few tries come before giving up.</summary>
internal static class PatientFile
{
    public const int Tries = 8;
    public static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(150);

    public static T Do<T>(Func<T> action)
    {
        for (int attempt = 1; ; attempt++)
        {
            try { return action(); }
            catch (Exception ex) when (attempt < Tries && MayPass(ex))
            {
                Thread.Sleep(Pause);
            }
        }
    }

    /// <summary>A file in use or refused for now. A file or folder that is not there stays away.</summary>
    private static bool MayPass(Exception ex) =>
        ex is UnauthorizedAccessException || (ex is IOException && ex is not FileNotFoundException and not DirectoryNotFoundException);
}
