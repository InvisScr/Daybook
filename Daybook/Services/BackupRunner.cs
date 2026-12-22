using System;
using System.Threading;

namespace Daybook.Services;

/// <summary>
/// Keeps the second copy of the store up to date, without anything having to
/// remember to ask.
///
/// Driven by <see cref="VaultFileIo.Changed"/>, so it notices every write from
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
    private readonly Guid? _destinationId;
    private readonly string? _sourceId;
    private readonly SettingsService? _profile;

    /// <summary>Guards against two copies running at once over a slow disk.</summary>
    private readonly SemaphoreSlim _running = new(1, 1);

    private readonly object _gate = new();
    private readonly Timer _timer;
    private DateTimeOffset _next;
    private long _generation;
    private long _completed;
    private bool _disposed;
    public event Action<string?>? StatusChanged;

    /// <summary>Set when a copy fails, so the settings screen can say so.</summary>
    internal DateTimeOffset? LastSuccess { get; private set; }
    public string? LastError { get; private set; }

    public BackupRunner(Func<string> storeDirectory, Func<string?> mirrorDirectory,
        TimeSpan? interval = null, Guid? destinationId = null, string? sourceId = null, SettingsService? profile = null)
    {
        _storeDirectory = storeDirectory;
        _mirrorDirectory = mirrorDirectory;
        _destinationId = destinationId;
        _sourceId = sourceId;
        _profile = profile;
        _interval = interval ?? DefaultInterval;

        _timer = new Timer(_ => Flush());
        VaultFileIo.Changed += OnChanged;
    }

    private void OnChanged(string path)
    {
        lock (_gate)
        {
            if (_disposed || _mirrorDirectory() == null
                || !AppPaths.SamePath(System.IO.Path.GetDirectoryName(path)!, _storeDirectory())) return;
            _generation++;
            Schedule();
        }
    }

    internal void RequestCopy()
    {
        lock (_gate)
        {
            if (_disposed || _mirrorDirectory() == null) return;
            _generation++;
            Schedule();
        }
    }

    private void Schedule()
    {
        if (_disposed || _completed == _generation) return;
        var wait = _next - DateTimeOffset.UtcNow;
        _timer.Change(wait > TimeSpan.Zero ? wait : TimeSpan.Zero, Timeout.InfiniteTimeSpan);
    }

    /// <summary>
    /// Copies the store to the configured location now, whatever the interval
    /// says. Returns what happened, for a caller that asked for it explicitly.
    /// </summary>
    public (bool Copied, string Message) CopyNow() => Copy(onlyPending: false);

    private (bool Copied, string Message) Copy(bool onlyPending)
    {
        _running.Wait();
        try
        {
            long generation;
            lock (_gate)
            {
                if (_disposed || _mirrorDirectory() == null) return (false, "No second location is set.");
                // A manual copy may have completed while a timer or flush
                // waited here. Do not race its status write with a duplicate
                // read of the profile. New generations still need a copy.
                if (onlyPending && _completed == _generation)
                    return (true, "The copy was already up to date.");
                generation = _generation;
            }
            var destination = _mirrorDirectory() ?? throw new InvalidOperationException("Destination changed.");
            var count = BackupService.Mirror(_storeDirectory(), destination, _destinationId, _sourceId, _profile);
            lock (_gate)
            {
                if (_mirrorDirectory() == destination) _completed = generation;
                else throw new InvalidOperationException("Destination changed.");
                LastError = null;
                LastSuccess = DateTimeOffset.UtcNow;
            }
            StatusChanged?.Invoke(null);
            return (true, count == 0
                ? "The copy was already up to date."
                : $"Copied {count} file{(count == 1 ? "" : "s")} to {destination}.");
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            StatusChanged?.Invoke(LastError);
            return (false, $"Could not copy: {ex.Message}");
        }
        finally
        {
            lock (_gate)
            {
                _next = DateTimeOffset.UtcNow + (LastError != null && _interval > TimeSpan.FromMinutes(1)
                    ? TimeSpan.FromMinutes(1) : _interval);
                Schedule();
            }
            _running.Release();
        }
    }

    /// <summary>
    /// Copies anything still outstanding, for the way out. Called on exit so a
    /// session's last edits are not left behind by the interval.
    /// </summary>
    public void Flush()
    {
        lock (_gate) { if (_generation == _completed) return; }
        Copy(onlyPending: true);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            VaultFileIo.Changed -= OnChanged;
            _timer.Dispose();
        }
        _running.Wait();
        _running.Release();
    }
}
