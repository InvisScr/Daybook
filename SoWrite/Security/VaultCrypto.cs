using System;
using System.Security.Cryptography;
using System.Text;
using Konscious.Security.Cryptography;

namespace SoWrite.Security;

/// <summary>
/// Raised when a password does not open a <see cref="ProtectedBox"/>. GCM
/// authentication failure is indistinguishable from tampering, so the message
/// deliberately stays vague.
/// </summary>
public sealed class WrongPasswordException : Exception
{
    public WrongPasswordException() : base("Incorrect password, or the data has been altered.") { }
}

/// <summary>
/// A derived key held in memory for as long as an item stays unlocked.
///
/// Caching this matters: Argon2id is intentionally slow, and auto-save would
/// otherwise re-derive it every few seconds. The salt is reused across saves
/// (safe, because a fresh nonce is generated each time) and the key is zeroed
/// on <see cref="Dispose"/>, which is what re-locking an item does.
/// </summary>
public sealed class SecretKey : IDisposable
{
    private byte[] _key;

    public byte[] Salt { get; }
    public KdfParams Kdf { get; }

    private SecretKey(byte[] key, byte[] salt, KdfParams kdf)
    {
        _key = key;
        Salt = salt;
        Kdf = kdf;
    }

    internal byte[] Key => _key.Length > 0
        ? _key
        : throw new ObjectDisposedException(nameof(SecretKey));

    /// <summary>Derives a key under a brand-new salt, for first-time protection.</summary>
    public static SecretKey Create(string password, KdfParams? kdf = null)
    {
        var p = (kdf ?? new KdfParams()).Clone();
        var salt = RandomNumberGenerator.GetBytes(VaultCrypto.SaltBytes);
        return new SecretKey(VaultCrypto.DeriveKey(password, salt, p), salt, p);
    }

    /// <summary>Derives a key using the salt and cost already recorded in <paramref name="box"/>.</summary>
    public static SecretKey ForBox(string password, ProtectedBox box)
    {
        var salt = Convert.FromBase64String(box.Salt);
        var kdf = box.Kdf.Clone();
        return new SecretKey(VaultCrypto.DeriveKey(password, salt, kdf), salt, kdf);
    }

    public void Dispose()
    {
        CryptographicOperations.ZeroMemory(_key);
        _key = Array.Empty<byte>();
    }
}

/// <summary>
/// Password-based authenticated encryption: Argon2id for key derivation,
/// AES-256-GCM for confidentiality and integrity.
/// </summary>
public static class VaultCrypto
{
    internal const int SaltBytes = 16;
    private const int NonceBytes = 12;
    private const int TagBytes = 16;
    private const int KeyBytes = 32;

    /// <summary>
    /// Argon2id. Memory-hard by design, which is what makes offline guessing
    /// against a stolen vault file expensive.
    /// </summary>
    internal static byte[] DeriveKey(string password, byte[] salt, KdfParams p)
    {
        using var argon = new Argon2id(Encoding.UTF8.GetBytes(password))
        {
            Salt = salt,
            MemorySize = p.MemoryKib,
            Iterations = p.Iterations,
            DegreeOfParallelism = p.Parallelism,
        };
        return argon.GetBytes(KeyBytes);
    }

    /// <summary>Encrypts under an already-derived key, with a fresh nonce.</summary>
    public static ProtectedBox Encrypt(SecretKey secret, string plaintext, string? hint = null)
    {
        var nonce = RandomNumberGenerator.GetBytes(NonceBytes);
        var bytes = Encoding.UTF8.GetBytes(plaintext);
        var cipher = new byte[bytes.Length];
        var tag = new byte[TagBytes];

        using var aes = new AesGcm(secret.Key, TagBytes);
        aes.Encrypt(nonce, bytes, cipher, tag);
        CryptographicOperations.ZeroMemory(bytes);

        // Tag is appended to the ciphertext so the pair travels as one blob.
        var combined = new byte[cipher.Length + TagBytes];
        cipher.CopyTo(combined, 0);
        tag.CopyTo(combined, cipher.Length);

        return new ProtectedBox
        {
            Kdf = secret.Kdf.Clone(),
            Salt = Convert.ToBase64String(secret.Salt),
            Nonce = Convert.ToBase64String(nonce),
            Data = Convert.ToBase64String(combined),
            Hint = string.IsNullOrWhiteSpace(hint) ? null : hint,
        };
    }

    /// <summary>Decrypts a box with an already-derived key.</summary>
    public static string Decrypt(SecretKey secret, ProtectedBox box)
    {
        var nonce = Convert.FromBase64String(box.Nonce);
        var combined = Convert.FromBase64String(box.Data);
        if (combined.Length < TagBytes) throw new WrongPasswordException();

        var cipherLen = combined.Length - TagBytes;
        var plain = new byte[cipherLen];

        using var aes = new AesGcm(secret.Key, TagBytes);
        try
        {
            aes.Decrypt(nonce, combined.AsSpan(0, cipherLen), combined.AsSpan(cipherLen, TagBytes), plain);
        }
        catch (AuthenticationTagMismatchException)
        {
            throw new WrongPasswordException();
        }

        var text = Encoding.UTF8.GetString(plain);
        CryptographicOperations.ZeroMemory(plain);
        return text;
    }

    /// <summary>
    /// Derives a key from <paramref name="password"/> and decrypts in one step.
    /// Returns null on a wrong password so callers can prompt again; the key is
    /// handed back on success so it can be cached for saving.
    /// </summary>
    public static bool TryOpen(ProtectedBox box, string password, out SecretKey? secret, out string? plaintext)
    {
        var candidate = SecretKey.ForBox(password, box);
        try
        {
            plaintext = Decrypt(candidate, box);
            secret = candidate;
            return true;
        }
        catch (WrongPasswordException)
        {
            candidate.Dispose();
            secret = null;
            plaintext = null;
            return false;
        }
    }
}
