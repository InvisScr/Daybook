using System.Text.Json.Serialization;

namespace SoWrite.Security;

/// <summary>
/// Argon2id tuning parameters. Stored alongside the ciphertext so that files
/// written by an older build (or a slower machine) still open later.
/// </summary>
public sealed class KdfParams
{
    /// <summary>Memory cost in kibibytes.</summary>
    [JsonPropertyName("m")] public int MemoryKib { get; set; } = 65536;

    /// <summary>Number of passes.</summary>
    [JsonPropertyName("t")] public int Iterations { get; set; } = 3;

    /// <summary>Degree of parallelism (lanes).</summary>
    [JsonPropertyName("p")] public int Parallelism { get; set; } = 2;

    public KdfParams Clone() => new()
    {
        MemoryKib = MemoryKib,
        Iterations = Iterations,
        Parallelism = Parallelism,
    };
}

/// <summary>
/// A self-describing envelope holding AES-256-GCM ciphertext plus everything
/// needed to derive the key again from a password.
///
/// The same shape is used at three nesting levels: the whole vault file, a
/// single tab, and a single document. That is what lets a folder, a tab and a
/// document each carry an independent password.
/// </summary>
public sealed class ProtectedBox
{
    /// <summary>
    /// The newest box format: ciphertext bound to its own envelope and to the
    /// identity of the thing it protects, through GCM's associated data.
    /// </summary>
    public const int CurrentVersion = 1;

    /// <summary>
    /// Which format this box was written in. Absent — and so zero — in every
    /// file written before the binding existed, which is exactly what marks
    /// those boxes as needing to be opened without it.
    ///
    /// Unauthenticated, like the rest of the envelope, and it does not need to
    /// be. Rewriting it to zero on a bound box does not strip the binding: the
    /// ciphertext was sealed *with* associated data, so opening it without any
    /// fails the tag check. A downgrade breaks the file rather than opening it.
    /// </summary>
    [JsonPropertyName("v")] public int Version { get; set; }

    [JsonPropertyName("kdf")] public KdfParams Kdf { get; set; } = new();

    /// <summary>Base64 Argon2id salt (16 bytes).</summary>
    [JsonPropertyName("salt")] public string Salt { get; set; } = "";

    /// <summary>Base64 AES-GCM nonce (12 bytes).</summary>
    [JsonPropertyName("nonce")] public string Nonce { get; set; } = "";

    /// <summary>Base64 ciphertext with the 16-byte GCM tag appended.</summary>
    [JsonPropertyName("data")] public string Data { get; set; } = "";

    /// <summary>
    /// Optional plaintext hint shown on the unlock prompt. Never derived from
    /// the password itself.
    /// </summary>
    [JsonPropertyName("hint")] public string? Hint { get; set; }
}
