using System;
using System.Globalization;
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

    /// <summary>
    /// What the tag covers besides the ciphertext: the identity of the thing
    /// being protected, and the whole of its own envelope.
    ///
    /// GCM authenticates the bytes it encrypts and nothing else, so without this
    /// a sealed blob was interchangeable with any other sealed under the same
    /// key. Someone who could write to the file — a synced folder, a backup
    /// drive — could move a document's ciphertext onto a different document, or
    /// put back an older copy of the same one, and it would open cleanly. For a
    /// password store that is the attack that matters: not reading a secret, but
    /// making the wrong secret appear under the right label, or quietly undoing
    /// a rotation.
    ///
    /// The envelope goes in too. <see cref="ProtectedBox.Hint"/> is shown on the
    /// unlock prompt and was previously free for anyone to rewrite; the KDF
    /// parameters, salt and nonce were equally unbound.
    ///
    /// Fields are length-prefixed rather than joined by a separator. A title or
    /// hint containing the separator would otherwise let two different sets of
    /// fields produce the same associated data.
    /// </summary>
    private static byte[] AssociatedData(string context, ProtectedBox box)
    {
        var sb = new StringBuilder();
        Append(sb, "sowrite-box-v1");
        Append(sb, context);
        Append(sb, box.Kdf.MemoryKib.ToString(CultureInfo.InvariantCulture));
        Append(sb, box.Kdf.Iterations.ToString(CultureInfo.InvariantCulture));
        Append(sb, box.Kdf.Parallelism.ToString(CultureInfo.InvariantCulture));
        Append(sb, box.Salt);
        Append(sb, box.Nonce);
        Append(sb, box.Hint ?? "");
        return Encoding.UTF8.GetBytes(sb.ToString());

        static void Append(StringBuilder sb, string field) =>
            sb.Append(field.Length).Append(':').Append(field).Append(';');
    }

    /// <summary>
    /// Encrypts under an already-derived key, with a fresh nonce, bound to
    /// <paramref name="context"/>.
    /// </summary>
    /// <param name="context">
    /// Stable identity of what is being protected — see
    /// <see cref="BoxContext"/>. The same string must be supplied to decrypt,
    /// so it has to be something that does not change while the ciphertext
    /// lives: an id, never a title.
    /// </param>
    public static ProtectedBox Encrypt(
        SecretKey secret, string plaintext, string context, string? hint = null)
    {
        var nonce = RandomNumberGenerator.GetBytes(NonceBytes);

        // Built before the ciphertext, because the associated data is computed
        // from these fields and has to be identical at decryption time.
        var box = new ProtectedBox
        {
            Version = ProtectedBox.CurrentVersion,
            Kdf = secret.Kdf.Clone(),
            Salt = Convert.ToBase64String(secret.Salt),
            Nonce = Convert.ToBase64String(nonce),
            Hint = string.IsNullOrWhiteSpace(hint) ? null : hint,
        };

        var bytes = Encoding.UTF8.GetBytes(plaintext);
        var cipher = new byte[bytes.Length];
        var tag = new byte[TagBytes];

        using var aes = new AesGcm(secret.Key, TagBytes);
        aes.Encrypt(nonce, bytes, cipher, tag, AssociatedData(context, box));
        CryptographicOperations.ZeroMemory(bytes);

        // Tag is appended to the ciphertext so the pair travels as one blob.
        var combined = new byte[cipher.Length + TagBytes];
        cipher.CopyTo(combined, 0);
        tag.CopyTo(combined, cipher.Length);

        box.Data = Convert.ToBase64String(combined);
        return box;
    }

    /// <summary>
    /// Decrypts a box with an already-derived key, checking that it really is
    /// the box belonging to <paramref name="context"/>.
    /// </summary>
    public static string Decrypt(SecretKey secret, ProtectedBox box, string context)
    {
        var nonce = Convert.FromBase64String(box.Nonce);
        var combined = Convert.FromBase64String(box.Data);
        if (combined.Length < TagBytes) throw new WrongPasswordException();

        var cipherLen = combined.Length - TagBytes;
        var plain = new byte[cipherLen];

        // Version zero is a file written before boxes were bound to anything,
        // and opens without associated data. This is not a fallback: a bound box
        // whose version was rewritten to zero lands here and fails the tag
        // check, which is what stops the marker being used to strip the binding.
        // Such a file is upgraded the next time it is saved.
        var aad = box.Version >= ProtectedBox.CurrentVersion
            ? AssociatedData(context, box)
            : Array.Empty<byte>();

        using var aes = new AesGcm(secret.Key, TagBytes);
        try
        {
            aes.Decrypt(
                nonce,
                combined.AsSpan(0, cipherLen),
                combined.AsSpan(cipherLen, TagBytes),
                plain,
                aad);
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
    /// Returns false on a wrong password so callers can prompt again; the key is
    /// handed back on success so it can be cached for saving.
    /// </summary>
    public static bool TryOpen(
        ProtectedBox box, string password, string context,
        out SecretKey? secret, out string? plaintext)
    {
        var candidate = SecretKey.ForBox(password, box);
        try
        {
            plaintext = Decrypt(candidate, box, context);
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

/// <summary>
/// The identity strings a <see cref="ProtectedBox"/> is bound to.
///
/// One place rather than string literals at the call sites, because the value
/// used to encrypt and the value used to decrypt must agree exactly — a typo in
/// one of them locks the user out of their own data, and only for the items
/// that had already been saved.
///
/// Every one of these is an id, never a title. A folder can be renamed without
/// its password, and binding to a name would make a rename destroy the contents.
/// </summary>
public static class BoxContext
{
    public static string Vault(string fileId) => "vault:" + fileId;
    public static string Tracker(string fileId) => "tracker:" + fileId;
    public static string Tab(string tabId) => "tab:" + tabId;
    public static string Document(string documentId) => "doc:" + documentId;
}
