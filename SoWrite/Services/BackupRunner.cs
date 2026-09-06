using System;
using System.Threading;
using System.Threading.Tasks;

using Daybook.Models;

namespace Daybook.Services;

/// <summary>
/// Keeps the second copy of the store up to date, without anything having to
/// remember to ask.
///
/// Driven by <see cref="VaultFileIo.Saved"/>, so it notices every write from
/// every mode, and throttled so a burst of saves — logging an entry, editing a
/// remark, collapsing a panel — is one copy rather than twenty. The copy itself
/// runs off the UI thread: the destination may well be a slow or removable
/// disk, which is rather the point of having one.
/// </summary>
public sealed class BackupRunner : IDisposable
{
    /// <summary>
    /// Longest a change can go uncopied. Short enough that little is at risk,
    /// long enough that a busy minute is still one copy.
    /// </summary>
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromMinutes(10);

    private readonly Func<string> _storeDirectory;
    private readonly Func<string?> _mirrorDirectory;
    private readonly TimeSpan _interval;

    /// <summary>Guards against two copies running at once over a slow disk.</summary>
    private readonly SemaphoreSlim _running = new(1, 1);

    private DateTimeOffset _lastCopy = DateTimeOffset.MinValue;
    private bool _pending;
    private bool _disposed;

    /// <summary>Set when a copy fails, so the settings screen can say so.</summary>
    public string? LastError { get; private set; }

    public BackupRunner(Func<string> storeDirectory, Func<string?> mirrorDirectory,
        TimeSpan? interval = null)
    {
        _storeDirectory = storeDirectory;
        _mirrorDirectory = mirrorDirectory;
        _interval = interval ?? DefaultInterval;

        VaultFileIo.Saved += OnSaved;
    }

    private void OnSaved(string path, VaultFile file)
    {
        if (_disposed || _mirrorDirectory() is null) return;

        _pending = true;

        if (DateTimeOffset.UtcNow - _lastCopy < _interval) return;

        // Fire and forget: a save must not wait on a copy to a network share.
        _ = Task.Run(() => CopyNow());
    }

    /// <summary>
    /// Copies the store to the configured location now, whatever the interval
    /// says. Returns what happened, for a caller that asked for it explicitly.
    /// </summary>
    public (bool Copied, string Message) CopyNow()
    {
        if (_mirrorDirectory() is not { } destination)
            return (false, "No second location is set.");

        // An explicit request should finish with the copy up to date even when
        // a save started the background pass a moment earlier. CopyNow is
        // already synchronous by contract, so waiting for that pass is less
        // surprising than making the button fail because it lost a race.
        _running.Wait();

        try
        {
            var count = BackupService.Mirror(_storeDirectory(), destination);

            _lastCopy = DateTimeOffset.UtcNow;
            _pending = false;
            LastError = null;

            return (true, count == 0
                ? "The copy was already up to date."
                : $"Copied {count} file{(count == 1 ? "" : "s")} to {destination}.");
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            return (false, $"Could not copy: {ex.Message}");
        }
        finally
        {
            _running.Release();
        }
    }

    /// <summary>
    /// Copies anything still outstanding, for the way out. Called on exit so a
    /// session's last edits are not left behind by the interval.
    /// </summary>
    public void Flush()
    {
        if (_pending) CopyNow();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        VaultFileIo.Saved -= OnSaved;
    }
}
