using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using Daybook.Models;

namespace Daybook.Services;

/// <summary>
/// Loads and saves <c>alarms.json</c>, beside the vaults.
///
/// Beside them, and not encrypted like them. An alarm has to be readable the
/// moment the application starts, before any password has been typed, or it
/// cannot go off — so this is the one store whose contents are in the clear,
/// and the Alarms screen says as much where the user can see it.
///
/// The shape follows <see cref="SettingsService"/>: one instance holding one
/// <see cref="AlarmData"/>, normalised on both load and save, written through a
/// temp file and an atomic replace. What it deliberately does not follow is the
/// way that service swallows an unreadable file and carries on with defaults.
/// Losing a theme that way costs a colour scheme. Losing this file that way
/// would silently delete every alarm the user had set, and they would find out
/// by not being woken up.
/// </summary>
public sealed class AlarmStore
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
    };

    private readonly Func<bool>? _available;
    public string FilePath { get; }

    public AlarmData Current { get; private set; } = new();

    /// <summary>
    /// Set when the file existed but could not be read, naming where it was put.
    /// The screen shows this; nothing else changes behaviour because of it.
    /// </summary>
    private string? _revision;
    private bool _writeBlocked;
    public string? LoadError { get; private set; }
    internal bool CanAcknowledgeRecovery => !_writeBlocked && LoadError != null;

    internal bool AcknowledgeRecovery()
    {
        if (!CanAcknowledgeRecovery) return false;
        var kept = Current.RecoveryFile;
        Current.RecoveryFile = null;
        if (Save()) { LoadError = null; return true; }
        Current.RecoveryFile = kept;
        return false;
    }

    /// <param name="directory">
    /// Where the vaults live. Injected rather than resolved so the harnesses can
    /// point it at a temp directory, matching every other store.
    /// </param>
    public AlarmStore(string? directory = null, Func<bool>? available = null)
    {
        _available = available;
        FilePath = Path.Combine(
            directory ?? AppPaths.DefaultDataDirectory, VaultFileIo.AlarmsFileName);

        Load();
    }

    /// <summary>
    /// Reads the alarms.
    ///
    /// A file that is simply not there is the ordinary first-run case and means
    /// no alarms. A file that is there and unreadable is a different thing
    /// entirely: it is moved aside, kept, and reported, because the user's
    /// alarms are in it somewhere and overwriting it with an empty list would
    /// destroy the only copy.
    /// </summary>
    public void Load() => Load(retry: true);

    private void Load(bool retry)
    {
        _revision = null;
        _writeBlocked = false;
        LoadError = null;

        if (!File.Exists(FilePath))
        {
            Current = new AlarmData();
            return;
        }

        try
        {
            var bytes = PrivateFile.Read(FilePath, 8 * 1024 * 1024);
            _revision = PrivateFile.Hash(bytes);
            Current = JsonSerializer.Deserialize<AlarmData>(PrivateFile.Decode(bytes), Json)
                      ?? throw new InvalidDataException("Empty alarms.");
            if (Current.Alarms?.Exists(a => a == null) == true || Current.Alarms?.Count > 10000)
                throw new InvalidDataException("Invalid alarm list.");
        }
        catch (Exception ex)
        {
            Current = new AlarmData();

            var kept = SetAside(out var changed);
            if (changed && retry)
            {
                Load(retry: false);
                return;
            }
            Current.RecoveryFile = Path.GetFileName(kept);
            _writeBlocked = kept == null;
            _revision = null;
            LoadError = kept is null
                ? $"The alarms file could not be read ({ex.Message}), and could not be set aside either. It has been left alone; nothing new will be saved over it."
                : $"The alarms file could not be read ({ex.Message}). It has been kept as “{Path.GetFileName(kept)}” and a new one started.";
        }

        if (Current.RecoveryFile is { Length: < 64 } name
            && System.Text.RegularExpressions.Regex.IsMatch(name, @"^alarms\.json(?:\.[0-9]+)?\.bad\z"))
            LoadError ??= $"An unreadable alarms file was kept as “{name}”. A new one was started.";
        else Current.RecoveryFile = null;
        Normalize();
    }

    /// <summary>
    /// Moves an unreadable file out of the way, keeping every earlier casualty
    /// rather than overwriting the last one. Returns where it went, or null if
    /// it could not be moved — in which case the caller must not write, or the
    /// broken file (and whatever is recoverable from it) is gone for good.
    /// </summary>
    private string? SetAside(out bool changed)
    {
        changed = false;
        try
        {
            if (_revision == null) return null;
            using var lease = PrivateFile.Lease(Path.GetDirectoryName(FilePath)!);
            if (_available?.Invoke() == false) return null;
            PrivateFile.Check(FilePath);
            var target = FilePath + ".bad";

            for (var n = 2; File.Exists(target); n++)
                target = $"{FilePath}.{n}.bad";

            if (PrivateFile.Digest(FilePath) != _revision)
            {
                changed = true;
                return null;
            }
            File.Move(FilePath, target);
            return target;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Writes the alarms via a temp file and an atomic replace.
    ///
    /// Unlike the settings service this reports whether it worked. An alarm the
    /// user has just set and which quietly failed to reach the disk is the one
    /// failure this feature cannot absorb — it looks exactly like an alarm that
    /// was set, right up until the morning it does not go off.
    /// </summary>
    public bool Save()
    {
        // The file was unreadable and could not be moved aside. Writing now
        // would replace it with whatever little we managed to parse.
        if (_writeBlocked && File.Exists(FilePath)) return false;
        if (Current.Alarms?.Count > 10000 || Current.Alarms?.Exists(a => a == null) == true) return false;

        Normalize();

        try
        {
            if (_available?.Invoke() == false) return false;
            VaultFileIo.CreateRestrictedDirectory(Path.GetDirectoryName(FilePath)!);

            using var lease = PrivateFile.Lease(Path.GetDirectoryName(FilePath)!);
            if ((File.Exists(FilePath) ? PrivateFile.Digest(FilePath) : null) != _revision) return false;
            var bytes = JsonSerializer.SerializeToUtf8Bytes(Current, Json);
            if (bytes.Length > 8 * 1024 * 1024) return false;
            PrivateFile.Write(FilePath, output => output.Write(bytes), _revision != null);
            _revision = PrivateFile.Hash(bytes);
            if (_writeBlocked) LoadError = null;
            _writeBlocked = false;
            VaultFileIo.NotifyChange(FilePath);
            VaultFileIo.TryRestrictDirectory(Path.GetDirectoryName(FilePath)!);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Repairs what a hand-edited or partly-written file can get wrong.</summary>
    private void Normalize()
    {
        Current.Alarms ??= new List<Alarm>();

        foreach (var alarm in Current.Alarms)
        {
            // The property initializer only runs for a new object. One the
            // serializer filled in from JSON with no "id" arrives empty, and two
            // alarms sharing an empty id cannot be told apart by the list.
            if (string.IsNullOrWhiteSpace(alarm.Id))
                alarm.Id = Guid.NewGuid().ToString("n");

            if (string.IsNullOrWhiteSpace(alarm.Label))
                alarm.Label = Alarm.DefaultLabel;

            alarm.Schedule ??= new AlarmSchedule();
            alarm.Delivery ??= new AlarmDelivery();

            if (string.IsNullOrWhiteSpace(alarm.Schedule.Kind))
                alarm.Schedule.Kind = AlarmSchedule.OnceKind;

            // Blank is unset, so an emptied field means "the default sound"
            // rather than a path to nowhere that fails silently at 7am.
            if (string.IsNullOrWhiteSpace(alarm.Delivery.SoundFile))
                alarm.Delivery.SoundFile = null;

            // An outcome nobody recognises would leave the alarm neither
            // waiting nor spent — invisible to the scheduler and to the lists.
            if (alarm.Outcome is not null
                && alarm.Outcome is not (AlarmOutcome.Rang or AlarmOutcome.Late or AlarmOutcome.Missed))
                alarm.Outcome = null;

            // Spent means there is a time to show for it. A file claiming one
            // without the other renders as an alarm that went off at nothing.
            if (alarm.Outcome is null) alarm.FiredAt = null;
            else alarm.FiredAt ??= alarm.Schedule.At;
        }
    }
}
