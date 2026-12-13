using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SipPhone.Core;

namespace SipPhone;

/// <summary>
/// Saves the settings to %APPDATA%\SipPhone\settings.json. The password is encrypted with
/// Windows DPAPI, so only the same Windows user can read it.
/// </summary>
internal static class SettingsStore
{
    private static readonly string Folder =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SipPhone");
    private static readonly string FilePath = Path.Combine(Folder, "settings.json");

    internal sealed class Stored
    {
        public string Server { get; set; } = "";
        public string Username { get; set; } = "";
        public string AuthUsername { get; set; } = "";
        public string ProtectedPassword { get; set; } = "";
        public int LocalPort { get; set; } = 5070;
        public string Transport { get; set; } = "Udp";
        public string InputDevice { get; set; } = "";
        public string OutputDevice { get; set; } = "";
        public string LastTarget { get; set; } = "";
    }

    public static Stored Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<Stored>(File.ReadAllText(FilePath)) ?? new Stored();
        }
        catch { /* broken file: start fresh */ }
        return new Stored();
    }

    public static void Save(Stored s)
    {
        try
        {
            Directory.CreateDirectory(Folder);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(s, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { /* settings are a convenience */ }
    }

    public static string Protect(string password)
    {
        if (password.Length == 0) return "";
        var data = ProtectedData.Protect(Encoding.UTF8.GetBytes(password), null, DataProtectionScope.CurrentUser);
        return Convert.ToBase64String(data);
    }

    public static string Unprotect(string stored)
    {
        if (stored.Length == 0) return "";
        try
        {
            var data = ProtectedData.Unprotect(Convert.FromBase64String(stored), null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(data);
        }
        catch { return ""; }
    }

    public static DiagSettings ToSettings(Stored s) => new()
    {
        Server = s.Server.Trim(),
        Username = s.Username.Trim(),
        AuthUsername = s.AuthUsername.Trim(),
        Password = Unprotect(s.ProtectedPassword),
        LocalPort = s.LocalPort,
        Transport = Enum.TryParse<SipTransportKind>(s.Transport, out var t) ? t : SipTransportKind.Udp,
    };
}
