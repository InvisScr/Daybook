using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Daybook.Models;

namespace Daybook.Services;

/// <summary>
/// Loads and saves <see cref="AppSettings"/> as JSON under the XDG config
/// directory — deliberately not next to the vaults, so preferences can be
/// synced or reset without touching encrypted data.
/// </summary>
public sealed class SettingsService
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
    };

    public string FilePath { get; private set; }

    public AppSettings Current { get; private set; } = new();

    private Dictionary<string, long> _loadedCounters = new();
    private Dictionary<string, string> _loadedTrust = new();
    private (string? Source, string? Target, Guid? Id) _registration;
    internal event Action<string>? SaveFailed;
    // The second argument indicates conflicting local and saved choices.
    internal event Action<string, bool>? PolicyReconciled;
    internal event Action? VerificationChanged;
    internal string? VerificationWarning { get; private set; }

    private void SetVerificationWarning(string? message)
    {
        if (VerificationWarning == message) return;
        VerificationWarning = message;
        VerificationChanged?.Invoke();
    }

    // Ordinary preference updates may merge concurrent trust changes. A
    // displaced parent is different: never recreate it or write to its stand-in.
    private string? _parentIdentity;
    private bool _knownFile;
    private string? _requiredRevision;
    private bool _reviewingMove;

    // An empty digest denotes an absent first-use file.
    private string ProfileRevision() => File.Exists(FilePath)
        ? PrivateFile.Hash(PrivateFile.Read(FilePath, 8 * 1024 * 1024)) : "";

    // Cold startup has no saved identity when preferences live on the
    // missing drive. A preference write must never create that data root.
    private VaultStore? _configuredStore;
    private bool _missingSharedParent;
    internal VaultStore? ConfiguredStore
    {
        set
        {
            _configuredStore = value;
            _missingSharedParent = false;
            if (value == null || value.RootExists) return;
            // A portable drive may contain both Folders/ and a sibling profile.
            // Remember the absence until Try again, even if the drive returns
            // just before a placement write.
            for (var parent = Path.GetDirectoryName(value.RootDirectory);
                 parent != null && !Directory.Exists(parent); parent = Path.GetDirectoryName(parent))
                if (AppPaths.IsUnder(FilePath, parent)) { _missingSharedParent = true; break; }
        }
    }

    internal bool WaitingForProfile => _configuredStore is { RootExists: false } store
        && (_missingSharedParent || AppPaths.IsUnder(FilePath, store.RootDirectory));

    internal static void ValidateRegistration(AppSettings profile)
    {
        // A path without a destination ID can be a legacy preference.
        // An enrolled destination must always have its original source.
        if (profile.MirrorId is { } destination &&
            (destination == Guid.Empty || !Guid.TryParseExact(profile.StorageId, "N", out _)
                || !Path.IsPathFullyQualified(profile.MirrorDirectory ?? "")))
            throw new IOException("Incomplete backup registration. Check the settings file and reopen Daybook.");
    }

    // The caller holds both directories through pointer publication.
    internal void VerifyReconnect(string expectedSource)
    {
        VerifyProfile();
        var disk = ReadProfile(FilePath);
        ValidateRegistration(disk);
        if (disk.StorageId != expectedSource || (disk.StorageId, disk.MirrorDirectory, disk.MirrorId) != _registration)
            throw new IOException("Storage registration changed. Reopen Daybook to review this profile.");
        MergeTrust(disk);
        MergePreferences(disk);
    }

    internal void ReadReconnectedProfile()
    {
        VerifyBinding();
        var profile = File.Exists(FilePath) ? ReadProfile(FilePath) : null;
        if (profile != null && _knownFile && (profile.StorageId, profile.MirrorDirectory, profile.MirrorId) != _registration)
            throw new IOException("Storage registration changed. Reopen Daybook to review this profile.");
        if (profile != null) ValidateRegistration(profile);
        if (_configuredStore is { } store && !VaultFileIo.MatchesSource(store.RootDirectory, profile?.StorageId ?? Current.StorageId))
            throw new IOException("Cannot verify the storage marker. Reconnect the original storage or repair the marker.");
        if (profile == null) return;
        if (_knownFile)
        {
            MergeTrust(profile);
            MergePreferences(profile);
            return;
        }
        // A sibling file can return even when its parent never went away.
        BindProfile();
        Current = profile;
        Normalize();
        RememberBaseline();
        PreferencesMerged?.Invoke(true);
    }

    private void BindProfile()
    {
        _parentIdentity = PrivateFile.Identity(Path.GetDirectoryName(FilePath)!);
        _knownFile = File.Exists(FilePath);
        _requiredRevision = null;
    }

    internal void VerifyProfile()
    {
        if (WaitingForProfile)
            throw new IOException("Reconnect the original storage and choose Try again before saving settings.");
        VerifyBinding();
    }

    private void VerifyBinding()
    {
        AppPaths.ValidateSettingsName(Path.GetFileName(FilePath));
        PrivateFile.Check(FilePath);
        var parent = Path.GetDirectoryName(FilePath)!;
        if ((_parentIdentity != null && PrivateFile.Identity(parent) != _parentIdentity)
            || (_knownFile && !File.Exists(FilePath))
            || (_requiredRevision != null && ProfileRevision() != _requiredRevision))
            throw new IOException("Settings storage changed. Reconnect the original profile before saving.");
    }

    // Called on the backup worker under the destination lease. Read the
    // atomically published profile without mutating UI or cached trust.
    internal void VerifyMirror(string? source, string target, Guid? id)
    {
        VerifyProfile();
        var disk = ReadProfile(FilePath);
        if (source == null || id == null
            || (disk.StorageId, disk.MirrorDirectory, disk.MirrorId) != (source, target, id))
            throw new IOException("Backup registration changed. Reopen Daybook before copying.");
    }

    internal void BeginMoveReview()
    {
        VerifyProfile();
        _requiredRevision = ProfileRevision();
        _reviewingMove = true;
    }

    // An online move may start after a peer has changed registration.
    // Pinning the latest bytes alone does not validate the shell's binding.
    // The relocator repeats this under the profile lease. Once the source
    // marker moves, only the profile binding can still be checked here.
    internal void VerifyMoveRegistration()
    {
        VerifyBinding();
        if (!File.Exists(FilePath)) return;
        var disk = ReadProfile(FilePath);
        ValidateRegistration(disk);
        if ((disk.StorageId, disk.MirrorDirectory, disk.MirrorId) != _registration)
            throw new IOException("Storage registration changed. Reopen Daybook before moving storage.");
    }

    internal void EndMoveReview()
    {
        if (!_reviewingMove) return;
        _reviewingMove = false;
        try
        {
            // Cancellation and early refusal also pass here. A foreign
            // revision stays protected until the original profile returns.
            VerifyProfile();
            _requiredRevision = null;
        }
        catch (Exception ex)
        {
            SaveFailed?.Invoke($"Settings changed during relocation. Reopen Daybook to review them. {ex.Message}");
        }
    }

    // Registration and trust have their own conflict checks. Compare the other
    // serialized fields individually, including mutable placement and theme data.
    private static readonly System.Text.Json.Serialization.Metadata.JsonPropertyInfo[] Preferences =
        JsonSerializerOptions.Default.GetTypeInfo(typeof(AppSettings)).Properties
            .Where(p => p.Get != null && p.Set != null && p.Name is not
                ("storageId" or "mirrorDirectory" or "mirrorId" or "fileTrust" or "vaultCounters" or "theme" or "customThemes"))
            .ToArray();

    private readonly Dictionary<string, object?> _loadedPreferences = new();
    internal event Action<bool>? PreferencesMerged;

    private static object? Value(object? value) => value switch
    {
        WindowPlacement or Dictionary<string, WindowPlacement> => JsonSerializer.Serialize(value),
        _ => value
    };

    private (string Key, string Palettes) _loadedThemes;

    private static (string Key, string Palettes) ThemeRevision(AppSettings profile)
    {
        var palettes = ThemeManager.BuildCustomThemes(profile.CustomThemes);
        var selected = ThemeManager.BuiltIn.Concat(palettes).FirstOrDefault(t =>
            string.Equals(t.Key, profile.Theme, StringComparison.OrdinalIgnoreCase));
        return (selected?.Key ?? ThemeManager.Default.Key, JsonSerializer.Serialize(palettes.Select(t => t.ToCustom())));
    }

    // A selection and the palettes it references must come from one revision.
    // On simultaneous edits keep the published set and flag the conflict.
    private bool MergeThemes(AppSettings disk)
    {
        var original = _loadedThemes;
        var incoming = ThemeRevision(disk);
        if (incoming == original) return false;
        var local = ThemeRevision(Current);
        _loadedThemes = incoming;
        if (local == incoming) return false;
        Current.Theme = disk.Theme;
        Current.CustomThemes = disk.CustomThemes;
        NormalizeThemes();
        if (local != original)
            SaveFailed?.Invoke("Themes changed elsewhere. The saved palettes and selection were kept. Review Settings.");
        return true;
    }

    private void MergePreferences(AppSettings disk)
    {
        disk.IdleLockMinutes = Math.Clamp(disk.IdleLockMinutes, 0, 24 * 60);
        disk.BackupVersions = Math.Clamp(disk.BackupVersions, 0, 100);
        disk.Window ??= new();
        NormalizeCardWindows(disk);
        disk.CustomThemes ??= new();
        var themesChanged = MergeThemes(disk);
        var changed = themesChanged;
        foreach (var field in Preferences)
        {
            var original = _loadedPreferences[field.Name];
            var incoming = field.Get!(disk);
            var incomingValue = Value(incoming);
            if (Equals(incomingValue, original)) continue;
            // Even if publication fails, an adopted peer edit is never a
            // local change on the next retry.
            _loadedPreferences[field.Name] = incomingValue;
            var local = Value(field.Get(Current));
            if (field.Name is "backupVersions" or "idleLockMinutes")
            {
                // Even an unrelated save can observe a new revision during a
                // gesture. Notify the dialog before refreshing the binding,
                // including when the thumb happens to match the peer value.
                var history = field.Name == "backupVersions";
                var conflict = !Equals(local, original) && !Equals(local, incoming);
                field.Set!(Current, incoming);
                changed = true;
                PolicyReconciled?.Invoke(history ? nameof(AppSettings.BackupVersions)
                    : nameof(AppSettings.IdleLockMinutes), conflict);
                if (conflict)
                    SaveFailed?.Invoke(history
                        ? "Version history changed elsewhere. Review the saved limit before changing it again."
                        : "Idle lock changed elsewhere. The saved timeout was kept. Review Settings.");
            }
            else if (Equals(local, original))
            {
                field.Set!(Current, incoming);
                changed = true;
            }
        }
        if (changed) PreferencesMerged?.Invoke(themesChanged);
    }

    private void RememberBaseline(AppSettings? saved = null)
    {
        var profile = saved ?? Current;
        _loadedThemes = ThemeRevision(profile);
        foreach (var field in Preferences)
            _loadedPreferences[field.Name] = Value(field.Get!(profile));
        _registration = (profile.StorageId, profile.MirrorDirectory, profile.MirrorId);
        _loadedCounters = new(Current.VaultCounters);
        _loadedTrust = new(Current.FileTrust);
    }

    public SettingsService(string? filePath = null)
    {
        // AppPaths owns the default, so there is one definition of where
        // preferences live rather than two that can drift.
        FilePath = filePath ?? AppPaths.DefaultSettingsFile;

        Load();
    }

    /// <summary>
    /// Reads settings from disk. A missing or unreadable file falls back to
    /// defaults rather than failing to start — preferences are never worth
    /// blocking the app over.
    /// </summary>
    public void Load()
    {
        BindProfile();
        try
        {
            if (!File.Exists(FilePath))
            {
                Current = new AppSettings();
                RememberBaseline();
                return;
            }

            Current = ReadProfile(FilePath, forDisplay: true);
        }
        catch (Exception)
        {
            Current = new AppSettings();
        }

        Normalize();
        RememberBaseline();
    }

    /// <summary>
    /// Points this service at a new file and writes the current preferences
    /// there. The <see cref="AppSettings"/> instance is deliberately kept — it
    /// is what the app's bindings are attached to, and it already holds the
    /// values being relocated.
    ///
    /// Keeping it also means a preference added to <see cref="AppSettings"/>
    /// later comes along automatically. Copying field by field at the call site
    /// would silently reset any property someone forgot to add to the list, and
    /// nothing would fail to compile.
    /// </summary>
    public void RelocateTo(string filePath)
    {
        if (!AppPaths.SamePath(filePath, FilePath))
        {
            FilePath = filePath;
            BindProfile();
        }
        Save();
    }

    /// <summary>Writes settings via a temp file and atomic replace.</summary>
    internal bool Paused { get; set; }

    public void Save() => TrySave();

    internal int SavedRetention => (int)_loadedPreferences["backupVersions"]!;

    private void RevertPolicies()
    {
        // Placement, backup and verification saves must never retry a
        // rejected policy choice. Refresh live editors and the dialog too.
        var savedIdle = (int)_loadedPreferences["idleLockMinutes"]!;
        var idleChanged = Current.IdleLockMinutes != savedIdle;
        var historyChanged = Current.BackupVersions != SavedRetention;
        if (!idleChanged && !historyChanged) return;
        Current.BackupVersions = SavedRetention;
        Current.IdleLockMinutes = savedIdle;
        if (historyChanged) PolicyReconciled?.Invoke(nameof(AppSettings.BackupVersions), false);
        if (idleChanged) PolicyReconciled?.Invoke(nameof(AppSettings.IdleLockMinutes), false);
        PreferencesMerged?.Invoke(false);
    }

    private string? RevokedDirectory(string? target) =>
        _registration.Id != null && _registration.Target is { } previous
            && previous != target && Directory.Exists(previous) ? previous : null;

    internal PrivateFile.DirectoryLeases LeaseRegistration(string target)
    {
        VerifyProfile();
        var parent = Path.GetDirectoryName(FilePath)!;
        VaultStore.CreateRestrictedDirectory(parent);
        return new(parent, RevokedDirectory(target), target);
    }

    internal bool TrySave(PrivateFile.DirectoryLeases? enrollment = null, Action<PrivateFile.DirectoryLeases>? afterMerge = null)
    {
        if (Paused) { RevertPolicies(); return false; }

        try
        {
            VerifyProfile();
            VaultStore.CreateRestrictedDirectory(Path.GetDirectoryName(FilePath)!);

            // Fence an in-flight copy without holding up unrelated edits for
            // the duration of a backup. A missing mirror can still be cleared.
            var parent = Path.GetDirectoryName(FilePath)!;
            var previous = RevokedDirectory(Current.MirrorDirectory);
            using var local = enrollment == null ? new PrivateFile.DirectoryLeases(parent, previous) : null;
            var leases = enrollment ?? local!;
            leases.Require(parent);
            if (previous != null) leases.Require(previous);
            VerifyProfile();
            if (File.Exists(FilePath))
            {
                var disk = ReadProfile(FilePath);
                var registration = (disk.StorageId, disk.MirrorDirectory, disk.MirrorId);
                if (registration != _registration
                    && registration != (Current.StorageId, Current.MirrorDirectory, Current.MirrorId))
                    throw new IOException("Storage registration changed elsewhere. Reopen Daybook.");
                MergeTrust(disk);
                MergePreferences(disk);
            }
            // A sort change invalidates positions from the previous view.
            // A closing session can recompute both under this same lease.
            if (afterMerge != null) afterMerge(leases);
            else if (Current.AlwaysSortByRecent != (bool)_loadedPreferences["alwaysSortByRecent"]!)
                Current.LastFolderIndex = Current.LastTrackerIndex = -1;
            Normalize();
            Persist();
            return true;
        }
        catch (Exception ex)
        {
            RevertPolicies();
            SaveFailed?.Invoke($"Settings and file verification history could not be saved. {ex.Message}");
            return false;
        }
    }

    internal static AppSettings ReadProfile(string path, bool forDisplay = false) =>
        ReadProfile(path, out _, forDisplay);

    private static AppSettings ReadProfile(string path, out JsonElement original, bool forDisplay = false)
    {
        try
        {
            var profile = ParseProfile(path, out original);
            // A read-only load can display the remaining valid preferences.
            // Never merge or overwrite a damaged revision during a save.
            if (!forDisplay && profile.CustomThemes?.Any(theme => theme == null) == true)
                throw new IOException("Remove the empty entry in customThemes from the settings file.");
            return profile;
        }
        catch (Exception ex) when (ex is InvalidOperationException or JsonException or InvalidDataException)
        {
            throw new IOException("The settings file contains invalid JSON text. Repair its names and values.", ex);
        }
    }

    private static AppSettings ParseProfile(string path, out JsonElement original)
    {
        // Decode every string strictly, including unknown names and values
        // the settings deserializer would skip. Keep UTF-8 BOM compatibility.
        ReadOnlySpan<byte> bytes = PrivateFile.Read(path, 8 * 1024 * 1024);
        if (bytes.StartsWith(System.Text.Encoding.UTF8.Preamble)) bytes = bytes[3..];
        var reader = new Utf8JsonReader(bytes);
        while (reader.Read())
            if (reader.TokenType is JsonTokenType.PropertyName or JsonTokenType.String)
                _ = reader.GetString();
        var root = original = JsonElement.Parse(bytes);
        bool Has(string key) => root.TryGetProperty(key, out _);
        if (root.ValueKind == JsonValueKind.Object &&
            (Has("payload") || Has("protection") || Has("dataDirectory") || Has("settingsFile")
             || (Has("Source") && Has("Files")) || Has("alarms")
             || (Has("Folders") && Has("Trackers"))
             || root.EnumerateObject().Any(p => p.Value.ValueKind == JsonValueKind.String
                 && (p.Name.Contains(".swv.") || p.Name.Contains(".swt.")) && p.Value.GetString()?.Length == 64)))
            throw new IOException("The settings file contains Daybook data or backup metadata. Choose another file.");
        return root.Deserialize<AppSettings>(Json)
            ?? throw new InvalidDataException("The settings file is unreadable.");
    }

    private void MergeTrust(AppSettings disk)
    {
        // A stale preference write must never erase a newer verification.
        var counters = Merge(_loadedCounters, Current.VaultCounters, new(disk.VaultCounters ?? new()));
        var trust = Merge(_loadedTrust, Current.FileTrust, new(disk.FileTrust ?? new()));
        // Resolve deletions only after merging the slots. Another instance
        // may have registered a recovery copy since the last local read.
        foreach (var (id, seen) in _loadedCounters)
            if (!counters.ContainsKey(id) && RollbackGuard.References(trust, id))
                counters[id] = seen;
        Current.VaultCounters = counters;
        Current.FileTrust = trust;
        _loadedCounters = disk.VaultCounters ?? new();
        _loadedTrust = disk.FileTrust ?? new();
    }

    // The caller holds the settings directory lease.
    private void Persist(AppSettings? profile = null, byte[]? bytes = null)
    {
        bytes ??= JsonSerializer.SerializeToUtf8Bytes(profile ?? Current, Json);
        if (bytes.Length > 8 * 1024 * 1024) throw new IOException("Settings exceed the read limit.");
        PrivateFile.Write(FilePath, stream => stream.Write(bytes), beforePublish: VerifyProfile);
        BindProfile();
        // Pin the bytes we just committed, never an unrelated later write.
        if (_reviewingMove) _requiredRevision = PrivateFile.Hash(bytes);
        RememberBaseline(profile);
        SetVerificationWarning(null);
    }

    internal PrivateFile.DirectoryLeases? ReviewRetention(string path) => ReadTrust(Path.GetDirectoryName(path));

    private PrivateFile.DirectoryLeases? ReadTrust(string? leasedRoot)
    {
        var directory = Path.GetDirectoryName(FilePath)!;
        VerifyProfile();
        VaultStore.CreateRestrictedDirectory(directory);
        var lease = leasedRoot != null && AppPaths.SamePath(directory, leasedRoot)
            ? null : new PrivateFile.DirectoryLeases(directory);
        try
        {
            if (Paused) throw new IOException("Storage is moving.");
            VerifyProfile();
            if (File.Exists(FilePath))
            {
                var disk = ReadProfile(FilePath);
                if ((disk.StorageId, disk.MirrorDirectory, disk.MirrorId) != _registration)
                    throw new IOException("Storage registration changed. Reopen Daybook.");
                // Authorization precedes snapshot capture, including the first
                // save to observe a peer change. Keep the lease through publication.
                MergePreferences(disk);
                MergeTrust(disk);
            }
            else if (_loadedTrust.Count != 0 || _loadedCounters.Count != 0)
                throw new IOException("Verification history is missing. Check storage.");
            return lease;
        }
        catch
        {
            lease?.Dispose();
            throw;
        }
    }

    // No lease is held across a user prompt or password derivation.
    internal void BeginReview(VaultFile file, VaultStore? source = null)
    {
        using var lease = ReadTrust(null);
        RequireReviewSource(file, source);
        file.ReviewSource = source;
        file.TrustStamp = RollbackGuard.Stamp(Current, file);
    }

    private static void RequireReviewSource(VaultFile file, VaultStore? source)
    {
        if (source != null && (!source.RootExists || file.SourcePath == null
            || !AppPaths.SamePath(Path.GetDirectoryName(file.SourcePath)!, source.RootDirectory)))
            throw new IOException("Storage unavailable or changed. Reconnect the original location.");
    }

    internal void CompleteReview(VaultFile file, VaultStore? source = null)
    {
        var path = file.SourcePath ?? throw new IOException("Missing file location.");
        using var data = PrivateFile.Lease(Path.GetDirectoryName(path)!);
        using var settings = AuthorizeEditor(file, path);
        if (PrivateFile.Digest(path) != file.Fingerprint)
            throw new IOException("This file changed while opening. Review it again.");
        // A separate profile can remain writable after its data root changed.
        // Check the original store under both leases, after any unlock prompt.
        if (file.ReviewSource != source)
            throw new IOException("Storage changed while opening. Review the selection again.");
        RequireReviewSource(file, source);
        RecordVerified(file, opening: true);
        file.ReviewSource = null;
        file.TrustOwner = this;
    }

    // For recovery the primary can be offline. Require fresh trust even then.
    internal PrivateFile.DirectoryLeases? AuthorizeEditor(VaultFile file, string? leasedPath)
    {
        var lease = ReadTrust(leasedPath == null ? null : Path.GetDirectoryName(leasedPath));
        try
        {
            if (file.TrustStamp != RollbackGuard.Stamp(Current, file)
                || leasedPath != null && !AppPaths.SamePath(leasedPath, file.SourcePath!))
                throw new IOException("Verification history changed. Reopen the file to review it.");
            return lease;
        }
        catch
        {
            lease?.Dispose();
            throw;
        }
    }

    internal void RecordVerified(VaultFile file, bool opening = false)
    {
        // A failed opening must not erase a previous primary's pending mark.
        var preserve = opening && VerificationWarning != null;
        var counters = preserve ? new Dictionary<string, long>(Current.VaultCounters) : null;
        var trust = preserve ? new Dictionary<string, string>(Current.FileTrust) : null;
        RollbackGuard.Remember(Current, file);
        try { PersistTrust(); }
        catch (Exception ex)
        {
            if (opening)
            {
                Current.VaultCounters = counters ?? new(_loadedCounters);
                Current.FileTrust = trust ?? new(_loadedTrust);
                throw;
            }
            // The primary was already published. Keep its new mark pending
            // and report the preference failure without retrying the edit.
            SetVerificationWarning($"File saved, but verification history could not be saved. {ex.Message}");
        }
        file.TrustStamp = RollbackGuard.Stamp(Current, file);
    }

    // The caller holds the profile lease. Publish only the marks alongside
    // the latest disk preferences, leaving unrelated local drafts pending.
    private void PersistTrust()
    {
        if (!File.Exists(FilePath)) { Persist(); return; }
        var disk = ReadProfile(FilePath, out var original);
        if ((disk.StorageId, disk.MirrorDirectory, disk.MirrorId) != _registration)
            throw new IOException("Storage registration changed. Reopen Daybook.");
        MergePreferences(disk);
        disk.FileTrust = Current.FileTrust;
        disk.VaultCounters = Current.VaultCounters;
        // Retain sparse palettes and fields belonging to other versions.
        // Only the two verification dictionaries belong to this write.
        using var output = new MemoryStream();
        using (var writer = new Utf8JsonWriter(output, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            foreach (var property in original.EnumerateObject())
            {
                if (property.Name is "fileTrust" or "vaultCounters") continue;
                writer.WritePropertyName(property.Name);
                writer.WriteRawValue(property.Value.GetRawText(), skipInputValidation: true);
            }
            writer.WritePropertyName("fileTrust");
            JsonSerializer.Serialize(writer, disk.FileTrust);
            writer.WritePropertyName("vaultCounters");
            JsonSerializer.Serialize(writer, disk.VaultCounters);
            writer.WriteEndObject();
        }
        Persist(disk, output.ToArray());
    }

    internal void RetryVerification()
    {
        if (VerificationWarning == null) return;
        try
        {
            // Merge under the profile lease. Do not republish the vault or
            // overwrite preferences another installation has since changed.
            using var lease = ReadTrust(null);
            PersistTrust();
        }
        catch (Exception ex)
        {
            SetVerificationWarning($"File saved, but verification history is still pending. {ex.Message}");
        }
    }

    internal PrivateFile.DirectoryLeases? AuthorizeLog(string path, VaultFile? original)
    {
        var lease = ReadTrust(Path.GetDirectoryName(path));
        try
        {
            if (!VaultFileIo.MatchesSource(Path.GetDirectoryName(path)!, Current.StorageId))
                throw new IOException("Reconnect the original storage.");
            if (original == null ? RollbackGuard.KnownPath(Current, path)
                : RollbackGuard.Changed(Current, original) || RollbackGuard.LooksRolledBack(Current, original, out _))
                throw new IOException("Open the changed tracker to review it before logging.");
            return lease;
        }
        catch
        {
            lease?.Dispose();
            throw;
        }
    }

    private static Dictionary<string, T> Merge<T>(Dictionary<string, T> baseline,
        Dictionary<string, T> local, Dictionary<string, T> disk)
    {
        foreach (var key in baseline.Keys.Union(local.Keys))
        {
            bool Same(Dictionary<string, T> left, Dictionary<string, T> right) =>
                left.TryGetValue(key, out var a) == right.TryGetValue(key, out var b)
                && EqualityComparer<T>.Default.Equals(a, b);
            if (Same(local, baseline) || Same(local, disk)) continue;
            if (!Same(disk, baseline))
                throw new IOException("Verification history changed elsewhere. Reopen Daybook.");
            if (local.TryGetValue(key, out var value)) disk[key] = value;
            else disk.Remove(key);
        }
        return disk;
    }

    private void NormalizeThemes()
    {
        Current.CustomThemes ??= new List<CustomTheme>();
        Current.CustomThemes.RemoveAll(theme => theme == null);

        // Registering here rather than at the call sites is what keeps the
        // available themes and the settings file from drifting apart: every
        // load and every save goes through this method, so there is no path
        // that updates one without the other. SetCustomThemes drops entries a
        // hand-edited file got wrong, so this also normalizes the list.
        ThemeManager.SetCustomThemes(Current.CustomThemes);
        Current.CustomThemes = ThemeManager.Custom.Select(t => t.ToCustom()).ToList();

        if (string.IsNullOrWhiteSpace(Current.Theme))
            Current.Theme = "Dark";

        // A theme that no longer exists — deleted, or renamed by hand — would
        // otherwise leave the app resolving to the default with no explanation.
        if (!ThemeManager.Available.Any(
                t => string.Equals(t.Key, Current.Theme, StringComparison.OrdinalIgnoreCase)))
            Current.Theme = ThemeManager.Default.Key;
    }

    private static void NormalizeCardWindows(AppSettings profile)
    {
        profile.CardWindows ??= new();
        foreach (var (key, placement) in profile.CardWindows.ToList())
            if (placement is null) profile.CardWindows[key] = new WindowPlacement();
    }

    /// <summary>Clamps values a hand-edited or older settings file might get wrong.</summary>
    private void Normalize()
    {
        Current.VaultCounters ??= new();
        Current.FileTrust ??= new();
        NormalizeThemes();

        // 0 is meaningful (idle locking off); anything negative is not.
        if (Current.IdleLockMinutes < 0) Current.IdleLockMinutes = 0;
        if (Current.IdleLockMinutes > 24 * 60) Current.IdleLockMinutes = 24 * 60;

        Current.EditorFontSize = TypographyManager.Clamp(Current.EditorFontSize);

        // 0 is meaningful (keep no versions); a hand-edited file asking for
        // thousands would fill the disk with copies of the same folder.
        Current.BackupVersions = Math.Clamp(Current.BackupVersions, 0, 100);

        // Blank is the same as unset, so an emptied field in the settings
        // dialog turns the copy off rather than aiming it at nowhere.
        if (string.IsNullOrWhiteSpace(Current.MirrorDirectory))
            Current.MirrorDirectory = null;

        // A hand-edited file could otherwise ask for a listing wider than the
        // window, or one collapsed to nothing with no way to drag it back.
        Current.DocumentListWidth = double.IsFinite(Current.DocumentListWidth)
            ? Math.Clamp(Current.DocumentListWidth,
                AppSettings.MinDocumentListWidth, AppSettings.MaxDocumentListWidth)
            : AppSettings.DefaultDocumentListWidth;

        // Bounded by the modes that exist. Forgetting to widen this when one is
        // added does not fail to compile — it silently pins the app back to
        // notes on every launch.
        Current.LastMode = Math.Clamp(Current.LastMode, 0, (int)AppMode.Alarms);

        // 0 is meaningful (never ring a late alarm). A day is already far past
        // the point where a noise is a reminder rather than a surprise.
        Current.AlarmWakeGraceMinutes = Math.Clamp(Current.AlarmWakeGraceMinutes, 0, 24 * 60);
        if (Current.LastFolderIndex < -1) Current.LastFolderIndex = -1;
        if (Current.LastTrackerIndex < -1) Current.LastTrackerIndex = -1;

        Current.Window ??= new WindowPlacement();
        NormalizeCardWindows(Current);

        // A zero-sized window would be unrecoverable without editing the file.
        if (Current.Window.IsValid && (Current.Window.Width < 320 || Current.Window.Height < 240))
            Current.Window.IsValid = false;
    }

    /// <summary>Idle timeout as the <see cref="TimeSpan"/> the folder view model wants.</summary>
    public TimeSpan IdleTimeout => TimeSpan.FromMinutes(Current.IdleLockMinutes);

    /// <summary>Wake grace as the <see cref="TimeSpan"/> the alarm scheduler wants.</summary>
    public TimeSpan AlarmWakeGrace => TimeSpan.FromMinutes(Current.AlarmWakeGraceMinutes);
}
