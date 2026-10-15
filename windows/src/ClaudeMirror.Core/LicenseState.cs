using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ClaudeMirror.Core;

/// <summary>An activated Pro license on this device, as last confirmed by Lemon Squeezy.</summary>
public sealed record LicenseState
{
    public required string Key { get; init; }
    /// <summary>Lemon Squeezy's id for this device's activation; validate and deactivate need it.</summary>
    public required string InstanceId { get; init; }
    public string Status { get; init; } = "active";
    public string? CustomerEmail { get; init; }
    public DateTimeOffset ActivatedUtc { get; init; }
    public DateTimeOffset LastValidatedUtc { get; init; }

    public static string DefaultPath => Path.Combine(AppSettings.DefaultDirectory, "license.json");

    /// <summary>The saved license, or null when there is none or it can't be read (the app is then Free).</summary>
    public static LicenseState? Load(string? path = null)
    {
        path ??= DefaultPath;
        if (!File.Exists(path)) return null;
        try
        {
            var stored = JsonSerializer.Deserialize<LicenseState>(File.ReadAllText(path));
            if (stored is null) return null;
            return stored with { Key = Unprotect(stored.Key), InstanceId = Unprotect(stored.InstanceId) };
        }
        catch (Exception e) when (e is JsonException or FormatException or CryptographicException or IOException)
        {
            return null;
        }
    }

    /// <summary>Saves with the key and instance id encrypted for the current Windows user.</summary>
    public void Save(string? path = null)
    {
        path ??= DefaultPath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var stored = this with { Key = Protect(Key), InstanceId = Protect(InstanceId) };
        File.WriteAllText(path, JsonSerializer.Serialize(stored, new JsonSerializerOptions
        {
            WriteIndented = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        }));
    }

    public static void Delete(string? path = null)
    {
        try { File.Delete(path ?? DefaultPath); }
        catch (IOException) { }
    }

    private static string Protect(string value) =>
        OperatingSystem.IsWindows()
            ? Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(value), null, DataProtectionScope.CurrentUser))
            : value;

    private static string Unprotect(string value) =>
        OperatingSystem.IsWindows()
            ? Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(value), null, DataProtectionScope.CurrentUser))
            : value;
}
