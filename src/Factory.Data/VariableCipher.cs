using System.Security.Cryptography;
using System.Text;

namespace Factory.Data;

/// <summary>
/// Encrypts project variables at rest (T-045) with AES-GCM. The key is <c>Factory:Variables:Key</c> (Base64, 32
/// bytes) or a key file the factory creates next to its data on first use; without the key the stored values cannot be
/// read, so a database dump alone does not give them away. What a value belongs to (project, name, flags) is bound to
/// it as associated data: a row whose flags were changed in the database no longer decrypts.
/// </summary>
public sealed class VariableCipher
{
    private const byte FormatVersion = 1;
    private const int NonceSize = 12;
    private const int TagSize = 16;

    private readonly byte[] _key;
    private readonly byte[] _macKey;

    public VariableCipher(byte[] key)
    {
        if (key.Length != 32)
        {
            throw new ArgumentException("The variables key must be 32 bytes.", nameof(key));
        }

        _key = key;
        // A separate key for digests, so a digest never says anything about the encryption key.
        _macKey = HMACSHA256.HashData(key, "factory-variables-digest"u8);
    }

    /// <summary>The configured key, else the key file (created with a new random key when it does not exist).</summary>
    public static VariableCipher Create(string? base64Key, string keyFile)
    {
        if (!string.IsNullOrWhiteSpace(base64Key))
        {
            return new VariableCipher(Convert.FromBase64String(base64Key.Trim()));
        }

        if (!File.Exists(keyFile))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(keyFile))!);
            try
            {
                using var stream = new FileStream(keyFile, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                stream.Write(Encoding.ASCII.GetBytes(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))));
                if (!OperatingSystem.IsWindows())
                {
                    File.SetUnixFileMode(keyFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }
            }
            catch (IOException) when (File.Exists(keyFile))
            {
                // Another process created it first: use that one.
            }
        }

        return new VariableCipher(Convert.FromBase64String(File.ReadAllText(keyFile).Trim()));
    }

    /// <summary>Version byte, nonce, tag, then the cipher text; <paramref name="context"/> must be given again to decrypt.</summary>
    public byte[] Encrypt(string value, string context)
    {
        var plain = Encoding.UTF8.GetBytes(value);
        var result = new byte[1 + NonceSize + TagSize + plain.Length];
        result[0] = FormatVersion;
        var nonce = result.AsSpan(1, NonceSize);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(_key, TagSize);
        aes.Encrypt(nonce, plain, result.AsSpan(1 + NonceSize + TagSize), result.AsSpan(1 + NonceSize, TagSize), Encoding.UTF8.GetBytes(context));
        return result;
    }

    /// <summary>Throws <see cref="CryptographicException"/> for another key, another context, or changed data.</summary>
    public string Decrypt(byte[] data, string context)
    {
        if (data.Length < 1 + NonceSize + TagSize || data[0] != FormatVersion)
        {
            throw new CryptographicException("Unknown format of a stored variable.");
        }

        var plain = new byte[data.Length - 1 - NonceSize - TagSize];
        using var aes = new AesGcm(_key, TagSize);
        aes.Decrypt(data.AsSpan(1, NonceSize), data.AsSpan(1 + NonceSize + TagSize), data.AsSpan(1 + NonceSize, TagSize), plain, Encoding.UTF8.GetBytes(context));
        return Encoding.UTF8.GetString(plain);
    }

    /// <summary>A keyed digest: a file name or cache key made from values cannot be used to guess them.</summary>
    public string Digest(string text) => Convert.ToHexStringLower(HMACSHA256.HashData(_macKey, Encoding.UTF8.GetBytes(text)))[..16];
}
