using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace FSBrowser.Services;

/// <summary>A saved login, decrypted only in memory while the viewer is open.</summary>
public sealed class SavedLogin
{
    public string Site { get; init; } = string.Empty;
    public string Username { get; init; } = string.Empty;
    public string Password { get; init; } = string.Empty;

    /// <summary>True if this entry could not be decrypted (shown, but without a password).</summary>
    public bool Unreadable { get; init; }
}

/// <summary>
/// Reads the passwords the browser engine saved for this profile. The engine encrypts each
/// password with AES-256-GCM; that key is protected by Windows DPAPI for the current user,
/// so only this Windows account can decrypt it. Nothing is written back or cached on disk.
/// </summary>
public static class PasswordStore
{
    private static string EngineFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "FSBrowser", "Profiles", "Default", "EBWebView");

    public static List<SavedLogin> ReadAll()
    {
        var result = new List<SavedLogin>();
        string db = Path.Combine(EngineFolder, "Default", "Login Data");
        string state = Path.Combine(EngineFolder, "Local State");
        if (!File.Exists(db) || !File.Exists(state))
        {
            return result;
        }

        byte[] key = ReadKey(state);

        // The engine keeps the database open, so read a private copy and delete it afterwards.
        string copy = Path.Combine(Path.GetTempPath(), $"fsb-{Guid.NewGuid():N}.db");
        try
        {
            using (var src = new FileStream(db, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var dst = new FileStream(copy, FileMode.CreateNew, FileAccess.Write))
            {
                src.CopyTo(dst);
            }

            using var conn = new SqliteConnection($"Data Source={copy};Mode=ReadOnly;Pooling=False");
            conn.Open();
            using SqliteCommand cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT origin_url, username_value, password_value FROM logins " +
                              "WHERE blacklisted_by_user = 0 ORDER BY origin_url";
            using SqliteDataReader r = cmd.ExecuteReader();
            while (r.Read())
            {
                byte[] blob = r.IsDBNull(2) ? Array.Empty<byte>() : (byte[])r[2];
                string password = string.Empty;
                bool unreadable = false;
                try
                {
                    password = Decrypt(blob, key);
                }
                catch (Exception ex) when (ex is CryptographicException or ArgumentException)
                {
                    unreadable = true; // one bad entry must not hide all the others
                }

                result.Add(new SavedLogin
                {
                    Site = r.IsDBNull(0) ? string.Empty : r.GetString(0),
                    Username = r.IsDBNull(1) ? string.Empty : r.GetString(1),
                    Password = password,
                    Unreadable = unreadable
                });
            }
        }
        finally
        {
            Array.Clear(key);
            try
            {
                File.Delete(copy);
            }
            catch
            {
                // Passwords in the copy stay encrypted; sites/usernames are plain, so deletion is retried by the OS temp cleanup.
            }
        }

        return result;
    }

    private static byte[] ReadKey(string localStatePath)
    {
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(localStatePath));
        string b64 = doc.RootElement.GetProperty("os_crypt").GetProperty("encrypted_key").GetString() ?? string.Empty;
        byte[] wrapped = Convert.FromBase64String(b64);
        if (wrapped.Length < 5 || Encoding.ASCII.GetString(wrapped, 0, 5) != "DPAPI")
        {
            throw new InvalidOperationException("Unsupported password key format.");
        }

        return Unprotect(wrapped.AsSpan(5).ToArray());
    }

    private static string Decrypt(byte[] blob, byte[] key)
    {
        if (blob.Length == 0)
        {
            return string.Empty;
        }

        // "v10"/"v11": 3-byte tag, 12-byte nonce, ciphertext, 16-byte GCM tag.
        if (blob.Length > 31 && blob[0] == 'v' && blob[1] == '1')
        {
            ReadOnlySpan<byte> nonce = blob.AsSpan(3, 12);
            ReadOnlySpan<byte> body = blob.AsSpan(15, blob.Length - 15 - 16);
            ReadOnlySpan<byte> tag = blob.AsSpan(blob.Length - 16, 16);
            byte[] plain = new byte[body.Length];
            using var gcm = new AesGcm(key, 16);
            gcm.Decrypt(nonce, body, tag, plain);
            string s = Encoding.UTF8.GetString(plain);
            Array.Clear(plain);
            return s;
        }

        // Very old entries were DPAPI-protected directly.
        byte[] legacy = Unprotect(blob);
        string text = Encoding.UTF8.GetString(legacy);
        Array.Clear(legacy);
        return text;
    }

    // ---- Windows DPAPI (current user) ----

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Size;
        public IntPtr Data;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(
        ref DataBlob dataIn, IntPtr description, IntPtr entropy, IntPtr reserved,
        IntPtr prompt, int flags, ref DataBlob dataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr mem);

    private static byte[] Unprotect(byte[] data)
    {
        GCHandle pin = GCHandle.Alloc(data, GCHandleType.Pinned);
        try
        {
            var input = new DataBlob { Size = data.Length, Data = pin.AddrOfPinnedObject() };
            var output = new DataBlob();
            if (!CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, ref output))
            {
                throw new CryptographicException(Marshal.GetLastWin32Error());
            }

            try
            {
                byte[] plain = new byte[output.Size];
                Marshal.Copy(output.Data, plain, 0, output.Size);
                return plain;
            }
            finally
            {
                LocalFree(output.Data);
            }
        }
        finally
        {
            pin.Free();
        }
    }
}
