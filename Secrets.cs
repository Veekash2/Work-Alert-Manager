using System.Security.Cryptography;
using System.Text;

namespace PipelineWatch;

/// <summary>
/// Encrypts saved secrets (GitLab token, Gmail App Password, GitHub token).
/// Windows: DPAPI, tied to your Windows account.
/// Linux: AES-GCM with a random key in ~/.config/PipelineWatch/secret.key that only your user can read (chmod 600).
/// </summary>
static class Secrets
{
    const string LinuxPrefix = "lx1:";

    public static string Protect(string plain)
    {
        if (string.IsNullOrWhiteSpace(plain)) return "";
        var data = Encoding.UTF8.GetBytes(plain.Trim());
        if (OperatingSystem.IsWindows())
            return Convert.ToBase64String(ProtectedData.Protect(data, null, DataProtectionScope.CurrentUser));
        return ProtectWithKeyFile(data);
    }

    /// <summary>The Linux scheme (AES-GCM + key file). Separate so it can be tested on any OS.</summary>
    internal static string ProtectWithKeyFile(byte[] data)
    {
        var key = LinuxKey();
        var nonce = RandomNumberGenerator.GetBytes(12);
        var cipher = new byte[data.Length];
        var tag = new byte[16];
        using (var aes = new AesGcm(key, 16)) aes.Encrypt(nonce, data, cipher, tag);
        return LinuxPrefix + Convert.ToBase64String(nonce.Concat(cipher).Concat(tag).ToArray());
    }

    /// <summary>Returns "" if there's nothing saved or it can't be decrypted (yet).</summary>
    public static string Unprotect(string stored)
    {
        if (string.IsNullOrEmpty(stored)) return "";
        try
        {
            if (stored.StartsWith(LinuxPrefix))
            {
                var all = Convert.FromBase64String(stored[LinuxPrefix.Length..]);
                var nonce = all[..12];
                var tag = all[^16..];
                var cipher = all[12..^16];
                var plain = new byte[cipher.Length];
                using var aes = new AesGcm(LinuxKey(), 16);
                aes.Decrypt(nonce, cipher, tag, plain);
                return Encoding.UTF8.GetString(plain);
            }
            if (OperatingSystem.IsWindows())
                return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(stored), null, DataProtectionScope.CurrentUser));
            return "";
        }
        catch { return ""; }
    }

    static byte[] LinuxKey()
    {
        var path = Store.PathIn("secret.key");
        if (File.Exists(path))
        {
            var k = File.ReadAllBytes(path);
            if (k.Length == 32) return k;
        }
        Directory.CreateDirectory(Store.Folder);
        var key = RandomNumberGenerator.GetBytes(32);
        File.WriteAllBytes(path, key);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        return key;
    }
}
