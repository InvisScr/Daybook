using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Konscious.Security.Cryptography;

namespace Daybook.Security;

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
/// Raised when a <see cref="ProtectedBox"/> is not merely unopenable but
/// structurally broken — base64 that is not base64, a nonce of the wrong
/// length, a blob too short to hold a tag.
///
/// Deliberately separate from <see cref="WrongPasswordException"/>. Those two
/// are different events and want different words: one means try again, the
/// other means this file is damaged and no password will help. Telling a
/// truncated file "incorrect password" sends someone hunting for a typo in a
/// password that was never the problem.
///
/// A failed tag check stays a <see cref="WrongPasswordException"/> even though
/// tampering could equally have caused it. That one genuinely cannot be told
/// apart, and guessing would leak which files an attacker had touched.
/// </summary>
public sealed class CorruptVaultException : Exception
{
    public CorruptVaultException(string what)
        : base($"This data is damaged and cannot be read ({what}). "
             + "No password will open it; restore it from a backup.") { }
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

    private readonly byte[] _salt;
    private readonly KdfParams _kdf;
    // A caller must not be able to change the metadata of a derived key.
    public byte[] Salt => (byte[])_salt.Clone();
    public KdfParams Kdf => _kdf.Clone();

    internal static bool Supported(KdfParams? p) =>
        p is { Parallelism: >= 1 and <= 8, Iterations: >= 1 and <= 6, MemoryKib: <= 131072 }
        && p.MemoryKib >= 8 * p.Parallelism;

    private SecretKey(byte[] key, byte[] salt, KdfParams kdf)
    {
        _key = key;
        _salt = salt;
        _kdf = kdf;
    }

    internal byte[] Key => _key.Length > 0
        ? _key
        : throw new ObjectDisposedException(nameof(SecretKey));

    /// <summary>Derives a key under a brand-new salt, for first-time protection.</summary>
    public static SecretKey Create(string password, KdfParams? kdf = null)
    {
        var p = (kdf ?? new KdfParams()).Clone();
        if (!Supported(p)) throw new ArgumentOutOfRangeException(nameof(kdf), "Unsupported key-derivation settings.");
        var salt = RandomNumberGenerator.GetBytes(VaultCrypto.SaltBytes);
        return new SecretKey(VaultCrypto.DeriveKey(password, salt, p), salt, p);
    }

    /// <summary>Derives a key using the salt and cost already recorded in <paramref name="box"/>.</summary>
    public static SecretKey ForBox(string password, ProtectedBox box)
    {
        if (box.Version is < 0 or > ProtectedBox.CurrentVersion || box.Kdf is null
            || box.Salt?.Length != 24 || box.Nonce?.Length != 16
            || box.Data is not { Length: >= 24 and <= 134217728 })
            throw new CorruptVaultException("invalid protected envelope");
        var kdf = box.Kdf.Clone();
        if (!Supported(kdf))
            throw new CorruptVaultException("unusable key-derivation settings");

        var salt = VaultCrypto.DecodeOrThrow(box.Salt, "salt");
        if (salt.Length != VaultCrypto.SaltBytes || VaultCrypto.DecodeOrThrow(box.Nonce, "nonce").Length != 12
            || VaultCrypto.DecodeOrThrow(box.Data, "ciphertext").Length < 16)
            throw new CorruptVaultException("invalid salt, nonce or ciphertext length");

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
    /// The domain separator that opens every associated-data string, so a box
    /// from this application cannot be reinterpreted as one from somewhere else.
    /// </summary>
    private const string Domain = "daybook-box-v1";

    /// <summary>
    /// The same separator as it read before the application was renamed.
    ///
    /// It is cryptographic input, not a user-visible string, and the rename
    /// replaced it along with the prose. Every box sealed before that carries a
    /// tag computed over the old spelling, so it is the only thing that opens
    /// them. Nothing is written under it.
    /// </summary>
    private const string LegacyDomain = "sowrite-box-v1";

    /// <summary>
    /// Argon2id. Memory-hard by design, which is what makes offline guessing
    /// against a stolen vault file expensive.
    /// </summary>
    internal static byte[] DeriveKey(string password, byte[] salt, KdfParams p)
    {
        var bytes = Encoding.UTF8.GetBytes(password);
        Derivations.Wait();
        try
        {
            using var argon = new Argon2id(bytes)
            {
                Salt = salt, MemorySize = p.MemoryKib,
                Iterations = p.Iterations, DegreeOfParallelism = p.Parallelism,
            };
            return argon.GetBytes(KeyBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            Derivations.Release();
        }
    }

    private static readonly System.Threading.SemaphoreSlim Derivations = new(2);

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
    private static byte[] AssociatedData(string domain, string context, ProtectedBox box)
    {
        var sb = new StringBuilder();
        Append(sb, domain);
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
        var kdf = secret.Kdf;
        if (!SecretKey.Supported(kdf)) throw new ArgumentException("Unsupported key-derivation settings.", nameof(secret));
        var nonce = RandomNumberGenerator.GetBytes(NonceBytes);

        // Built before the ciphertext, because the associated data is computed
        // from these fields and has to be identical at decryption time.
        var box = new ProtectedBox
        {
            Version = ProtectedBox.CurrentVersion,
            Kdf = kdf,
            Salt = Convert.ToBase64String(secret.Salt),
            Nonce = Convert.ToBase64String(nonce),
            Hint = string.IsNullOrWhiteSpace(hint) ? null : hint,
        };

        var bytes = Encoding.UTF8.GetBytes(plaintext);
        var cipher = new byte[bytes.Length];
        var tag = new byte[TagBytes];

        using var aes = new AesGcm(secret.Key, TagBytes);
        try { aes.Encrypt(nonce, bytes, cipher, tag, AssociatedData(Domain, context, box)); }
        finally { CryptographicOperations.ZeroMemory(bytes); }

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
    /// <param name="uncountedContext">
    /// The identity this box would have been sealed under before the save
    /// counter joined it — see <see cref="ProtectedBox.UncountedVersion"/>.
    /// Null where the identity never changed, which is every context except a
    /// vault's and a tracker's.
    /// </param>
    public static string Decrypt(
        SecretKey secret, ProtectedBox box, string context, string? uncountedContext = null)
    {
        if (box.Version is < 0 or > ProtectedBox.CurrentVersion)
            throw new CorruptVaultException("unsupported protected envelope");
        var nonce = DecodeOrThrow(box.Nonce, "nonce");
        var combined = DecodeOrThrow(box.Data, "ciphertext");

        // Structure first, and reported as damage. A blob too short to contain a
        // tag, or a nonce of the wrong size, is not a password that happens to
        // be wrong — AesGcm would throw ArgumentException for the nonce, which
        // used to escape the unlock dialog entirely.
        if (nonce.Length != NonceBytes)
            throw new CorruptVaultException($"nonce is {nonce.Length} bytes, expected {NonceBytes}");
        if (combined.Length < TagBytes)
            throw new CorruptVaultException("ciphertext is too short to hold its tag");

        var cipherLen = combined.Length - TagBytes;
        var plain = new byte[cipherLen];

        using var aes = new AesGcm(secret.Key, TagBytes);

        bool Opens(byte[] aad)
        {
            try
            {
                aes.Decrypt(
                    nonce,
                    combined.AsSpan(0, cipherLen),
                    combined.AsSpan(cipherLen, TagBytes),
                    plain,
                    aad);
                return true;
            }
            catch (AuthenticationTagMismatchException)
            {
                // AesGcm clears the destination on a failed tag, so the buffer
                // is safe to hand to the next candidate.
                return false;
            }
        }

        // Version zero predates the binding entirely and opens with no
        // associated data. That is one exact recipe, not a permissive one: a
        // bound box relabelled to zero fails here, which is what stops the
        // marker being used to strip the binding.
        var opened = box.Version switch
        {
            0 => Opens(Array.Empty<byte>()),
            ProtectedBox.UncountedVersion => OpensAsUncounted(),
            _ => Opens(AssociatedData(Domain, context, box)),
        };

        if (!opened) throw new WrongPasswordException();

        var text = Encoding.UTF8.GetString(plain);
        CryptographicOperations.ZeroMemory(plain);
        return text;

        // Version one is the awkward one: three different recipes were written
        // under that single marker, because neither the save counter joining the
        // identity nor the rename rewriting the domain separator moved the
        // version with it. Nothing in the file says which of the three it is, so
        // the only way to read those files is to try each.
        //
        // Trying candidates costs nothing an attacker can use. Each is a full
        // tag check under a key that still has to come from the right password,
        // and all three are identities this application genuinely wrote. The one
        // real effect is that a version-one vault box is bound to "one of these"
        // rather than to exactly one — which is the weakness those files already
        // had, and it ends the moment the file is saved and rewritten at the
        // current version under a single recipe.
        bool OpensAsUncounted() =>
            // Newest first: since the rename, and with the counter bound in.
            Opens(AssociatedData(Domain, context, box))
            // Before the rename, counter already bound in.
            || Opens(AssociatedData(LegacyDomain, context, box))
            // Before the counter was part of a vault's or tracker's identity.
            || (uncountedContext is not null
                && uncountedContext != context
                && Opens(AssociatedData(LegacyDomain, uncountedContext, box)));
    }

    /// <summary>
    /// Base64 that is expected to be base64. Anything else means the envelope
    /// was damaged or hand-edited, not that the password is wrong.
    /// </summary>
    internal static byte[] DecodeOrThrow(string value, string field)
    {
        try
        {
            return Convert.FromBase64String(value);
        }
        catch (FormatException)
        {
            throw new CorruptVaultException($"{field} is not readable");
        }
    }

    /// <summary>
    /// Derives a key from <paramref name="password"/> and decrypts in one step.
    /// Returns false on a wrong password so callers can prompt again; the key is
    /// handed back on success so it can be cached for saving.
    ///
    /// A <see cref="CorruptVaultException"/> is deliberately *not* caught here.
    /// Reporting damage as a wrong password would send the user round the prompt
    /// forever on a file no password can open, so it travels up to the caller.
    /// </summary>
    public static bool TryOpen(
        ProtectedBox box, string password, string context,
        out SecretKey? secret, out string? plaintext,
        string? uncountedContext = null)
    {
        var candidate = SecretKey.ForBox(password, box);
        try
        {
            plaintext = Decrypt(candidate, box, context, uncountedContext);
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
        catch
        {
            candidate.Dispose();
            throw;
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
    /// <param name="saveCounter">
    /// Bound in so an old copy of this file cannot be relabelled as a new one.
    /// The counter sits in the clear in the envelope, where anyone may edit it —
    /// but raising it changes the associated data, and the ciphertext was sealed
    /// under the number it was actually written with. An attacker can therefore
    /// present old contents with their true, lower counter, or a raised counter
    /// with contents that no longer open. Not both.
    /// </param>
    public static string Vault(string fileId, long saveCounter) =>
        $"vault:{fileId}:{saveCounter.ToString(CultureInfo.InvariantCulture)}";

    public static string Tracker(string fileId, long saveCounter) =>
        $"tracker:{fileId}:{saveCounter.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>
    /// What <see cref="Vault"/> returned before the save counter was part of a
    /// file's identity, for boxes at <see cref="ProtectedBox.UncountedVersion"/>.
    ///
    /// The counter was folded into these two strings without the box version
    /// moving with it, so files saved in that window were sealed under one
    /// identity and afterwards looked up under another. A changed identity is
    /// indistinguishable from a changed key, so those files reported an
    /// incorrect password — for a password the user had typed correctly, on data
    /// that was never damaged. Kept for reading only; nothing is written here.
    /// </summary>
    public static string UncountedVault(string fileId) => "vault:" + fileId;

    /// <summary>The counter-less form of <see cref="Tracker"/>. See <see cref="UncountedVault"/>.</summary>
    public static string UncountedTracker(string fileId) => "tracker:" + fileId;

    public static string Tab(string tabId) => "tab:" + tabId;
    public static string Document(string documentId) => "doc:" + documentId;
}
