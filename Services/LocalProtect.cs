using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace FSBrowser.Services;

/// <summary>
/// Reads/writes small local files encrypted with Windows DPAPI (current user). Plaintext files
/// from older versions are still readable and are re-written encrypted on the next save.
/// DPAPI does not protect against malware already running as this user.
/// </summary>
public static class LocalProtect
{
    private static readonly byte[] Magic = Encoding.ASCII.GetBytes("FSB1");
    private static readonly byte[] Entropy = Encoding.ASCII.GetBytes("FSBrowser.LocalData.v1");

    public static void WriteText(string path, string text)
    {
        byte[] blob = ProtectedData.Protect(Encoding.UTF8.GetBytes(text), Entropy, DataProtectionScope.CurrentUser);
        string tmp = path + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            fs.Write(Magic);
            fs.Write(blob);
        }

        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>Returns the text, or null if the file is missing or cannot be decrypted.</summary>
    public static string? ReadText(string path, out bool wasPlaintext)
    {
        wasPlaintext = false;
        if (!File.Exists(path))
        {
            return null;
        }

        byte[] data = File.ReadAllBytes(path);
        if (data.Length > Magic.Length && data.AsSpan(0, Magic.Length).SequenceEqual(Magic))
        {
            try
            {
                byte[] plain = ProtectedData.Unprotect(data[Magic.Length..], Entropy, DataProtectionScope.CurrentUser);
                return Encoding.UTF8.GetString(plain);
            }
            catch (CryptographicException)
            {
                return null; // other Windows user, or tampered
            }
        }

        wasPlaintext = true;
        return Encoding.UTF8.GetString(data);
    }
}
