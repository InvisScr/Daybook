using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Daybook.Services;

/// <summary>
/// The on-disk locations of the two things Daybook writes: the vault directory
/// and the settings file. Everything else the app persists lives inside one of
/// them — custom themes are stored in <c>settings.json</c>, and the built-in
/// themes are compiled in.
///
/// The choice is recorded in a pointer file next to the executable rather than
/// in the settings file, because the settings file is itself one of the things
/// being located. A user who moves the whole application directory takes their
/// configuration with them, which is the point of keeping it here.
/// </summary>
public sealed class AppPaths
{
    public const string PointerFileName = "paths.json";

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>
    /// The directory holding the executable. This is what relative paths in the
    /// pointer file resolve against, so a portable install stays portable when
    /// the folder is moved or copied to another machine.
    /// </summary>
    public static string AppDirectory => AppContext.BaseDirectory;

    /// <summary>The directory name this application keeps its own things under.</summary>
    private const string DirectoryName = "Daybook";

    /// <summary>The name used before the application was renamed. See <see cref="MigrateLegacyLocations"/>.</summary>
    private const string LegacyDirectoryName = "SoWrite";

    /// <summary>
    /// The application's own directory beneath the XDG data root. The vaults are
    /// the "Folders" directory inside it and the backups are that directory's
    /// sibling, which is why migration moves this parent rather than trying to
    /// find and move each of them.
    /// </summary>
    private static string DataParent(string name) => Path.Combine(
        XdgDirectory(Environment.SpecialFolder.LocalApplicationData, "XDG_DATA_HOME", ".local/share"),
        name);

    /// <summary>The application's own directory beneath the XDG config root.</summary>
    private static string SettingsParent(string name) => Path.Combine(
        XdgDirectory(Environment.SpecialFolder.ApplicationData, "XDG_CONFIG_HOME", ".config"),
        name);

    /// <summary>Where the vaults live when nothing has been configured.</summary>
    public static string DefaultDataDirectory => Path.Combine(DataParent(DirectoryName), "Folders");

    /// <summary>Where preferences live when nothing has been configured.</summary>
    public static string DefaultSettingsFile => Path.Combine(SettingsParent(DirectoryName), "settings.json");

    // ---- Migration from the previous name ----------------------------------

    /// <summary>One directory carried over from the old name, or the reason it was not.</summary>
    /// <param name="From">The directory that was found.</param>
    /// <param name="To">Where it was moved, or would have been.</param>
    /// <param name="Error">Null when the move succeeded.</param>
    public sealed record LegacyMove(string From, string To, string? Error);

    /// <summary>
    /// Moves the directories left behind by the old name to the ones this
    /// version reads. Without this the rename looks like data loss: the app
    /// comes up with an empty folder list while the vaults sit untouched under
    /// the previous name.
    ///
    /// This is deliberately not called from <see cref="Resolve"/>. Resolve runs
    /// against a caller-supplied application directory throughout the test
    /// harnesses, but the directories moved here are the real ones under the
    /// user's home — so folding it in would have every test run migrate the
    /// developer's own vaults.
    /// </summary>
    /// <param name="migrateData">
    /// False when a pointer file already chose a vault directory. The move only
    /// ever targets the default location, so relocating storage and then
    /// upgrading would otherwise shuffle a directory the app does not read.
    /// </param>
    /// <param name="migrateSettings">As above, for the settings file.</param>
    /// <returns>What was moved. Empty on a fresh install and on every launch after the first.</returns>
    public static IReadOnlyList<LegacyMove> MigrateLegacyLocations(
        bool migrateData = true, bool migrateSettings = true)
    {
        var moves = new List<LegacyMove>();

        if (migrateData)
        {
            var move = MoveLegacyDirectory(DataParent(LegacyDirectoryName), DataParent(DirectoryName));
            if (move is not null) moves.Add(move);
        }

        if (migrateSettings)
        {
            var move = MoveLegacyDirectory(SettingsParent(LegacyDirectoryName), SettingsParent(DirectoryName));
            if (move is not null) moves.Add(move);
        }

        return moves;
    }

    /// <summary>
    /// Renames one directory, once. Returns null when there was nothing to do,
    /// which is the ordinary case on every launch but the first.
    /// </summary>
    /// <remarks>
    /// A destination that already exists is left strictly alone rather than
    /// merged. Two directories both holding a <c>settings.json</c> and a vault
    /// of the same name cannot be reconciled without choosing which copy wins,
    /// and choosing silently is how the wrong one gets overwritten. The old
    /// directory stays where it is so nothing is lost either way.
    /// </remarks>
    internal static LegacyMove? MoveLegacyDirectory(string legacy, string current)
    {
        if (!Directory.Exists(legacy) || Directory.Exists(current)) return null;

        try
        {
            // The XDG root itself may not exist yet on a fresh account.
            var parent = Path.GetDirectoryName(Normalize(current));
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);

            Directory.Move(legacy, current);
            return new LegacyMove(legacy, current, null);
        }
        catch (Exception ex)
        {
            // Reported rather than thrown. A failed move leaves the vaults
            // readable under the old name, so the app can still start and say
            // where they are — which beats refusing to launch.
            return new LegacyMove(legacy, current, ex.Message);
        }
    }

    /// <summary>
    /// An XDG base directory, guaranteed absolute.
    ///
    /// <see cref="Environment.GetFolderPath(Environment.SpecialFolder)"/> returns
    /// an empty string on Unix when the directory does not exist yet — which is
    /// the case on a fresh account that has never had a <c>~/.local/share</c>.
    /// Combining that empty string with "Daybook/Folders" yields a *relative*
    /// path, so the vaults would be created under whatever the working directory
    /// happened to be, and would appear to move whenever the app was launched
    /// from somewhere else. Falling back to the spec's own default keeps the
    /// location fixed.
    /// </summary>
    private static string XdgDirectory(Environment.SpecialFolder folder, string variable, string fallback)
    {
        var path = Environment.GetFolderPath(folder);
        if (!string.IsNullOrEmpty(path)) return path;

        // The variable is still authoritative when it names a directory that
        // has not been created yet.
        var configured = Environment.GetEnvironmentVariable(variable);
        if (!string.IsNullOrEmpty(configured) && Path.IsPathRooted(configured)) return configured;

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), fallback);
    }

    /// <summary>Absolute path of the pointer file, whether or not it exists.</summary>
    public string PointerFile { get; }

    /// <summary>Directory the <c>.swv</c> vault files are read from and written to.</summary>
    public string DataDirectory { get; }

    /// <summary>Full path of the preferences file, custom themes included.</summary>
    public string SettingsFile { get; }

    /// <summary>True when a pointer file chose this location, rather than the default.</summary>
    public bool DataDirectoryIsConfigured { get; }

    /// <summary>True when a pointer file chose this location, rather than the default.</summary>
    public bool SettingsFileIsConfigured { get; }

    /// <summary>
    /// Set when a pointer file exists but could not be read. The defaults are
    /// used in that case — losing track of the vaults because of a stray comma
    /// would be far worse than ignoring the file — but the Storage settings
    /// surface this so it does not fail silently.
    /// </summary>
    public string? PointerError { get; }

    // With a reserved path even a fallback launch could rewrite the
    // conflicting file through an alarm heartbeat or a later settings save.
    public bool RequiresRepair { get; private init; }

    private AppPaths(string pointerFile, string dataDirectory, string settingsFile,
        bool dataConfigured, bool settingsConfigured, string? pointerError)
    {
        PointerFile = pointerFile;
        DataDirectory = dataDirectory;
        SettingsFile = settingsFile;
        DataDirectoryIsConfigured = dataConfigured;
        SettingsFileIsConfigured = settingsConfigured;
        PointerError = pointerError;
    }

    // ---- Path primitives ---------------------------------------------------
    //
    // Every path comparison in the app goes through these three. They used to be
    // written out at each call site, and the copies disagreed: one of them
    // compared against `root + DirectorySeparatorChar` while
    // AppContext.BaseDirectory already ends in a separator, so the test could
    // never match and no path was ever stored relative to the application
    // directory — which silently disabled the portable layout.

    /// <summary>
    /// Absolute, with any trailing separator removed. A directory means the same
    /// thing written with or without one, and the two spellings must not compare
    /// unequal or concatenate into a doubled separator.
    /// </summary>
    public static string Normalize(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    /// <summary>True when both spellings name the same location.</summary>
    public static bool SamePath(string a, string b) =>
        string.Equals(Normalize(a), Normalize(b), PathComparison);

    /// <summary>True when <paramref name="path"/> sits inside <paramref name="root"/>.</summary>
    public static bool IsUnder(string path, string root)
    {
        var full = Normalize(path);
        var top = Normalize(root);

        return full.Length > top.Length
            && full.StartsWith(top, PathComparison)
            // Guards against "/opt/daybook-old" counting as inside "/opt/daybook".
            && full[top.Length] == Path.DirectorySeparatorChar;
    }

    /// <summary>
    /// Ordinal on Linux, where the app ships and where two paths differing only
    /// in case are genuinely two different files.
    /// </summary>
    private static StringComparison PathComparison =>
        OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

    /// <summary>
    /// Resolves the effective paths. A missing pointer file, a missing key, or
    /// a blank value each fall back to the default for that path independently,
    /// so a pointer file may relocate the vaults and leave settings alone.
    /// </summary>
    /// <param name="appDirectory">Overridable for tests; defaults to the executable's directory.</param>
    public static AppPaths Resolve(string? appDirectory = null)
    {
        var dir = appDirectory ?? AppDirectory;
        var pointer = Path.Combine(dir, PointerFileName);

        PathsConfig? config = null;
        string? error = null;

        if (File.Exists(pointer))
        {
            try
            {
                // Encoding.UTF8 strips a leading BOM, so a file written by an
                // editor that insists on one still parses.
                config = JsonSerializer.Deserialize<PathsConfig>(
                    PrivateFile.ReadText(pointer, 65536), Json);

                if (config is null) error = $"{PointerFileName} is empty.";
            }
            catch (Exception ex)
            {
                error = $"{PointerFileName} could not be read: {ex.Message}";
            }
        }

        string? data, settings;
        var field = "dataDirectory";
        try
        {
            data = Absolute(config?.DataDirectory, dir, field, ref error, config?.LiteralData == true);
            ValidateTarget(data ?? DefaultDataDirectory, directory: true);
            field = "settingsFile";
            settings = Absolute(config?.SettingsFile, dir, field, ref error, config?.LiteralSettings == true);
            ValidateSettingsLocation(data ?? DefaultDataDirectory, settings ?? DefaultSettingsFile, dir);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException or UnauthorizedAccessException)
        {
            return new AppPaths(pointer, DefaultDataDirectory, DefaultSettingsFile, false, false,
                $"Daybook stopped before opening storage. {ex.Message}\n\n"
                + $"Correct {field} in {pointer} and restart Daybook.")
                { RequiresRepair = true };
        }

        return new AppPaths(
            pointer,
            data ?? DefaultDataDirectory,
            settings ?? DefaultSettingsFile,
            data is not null,
            settings is not null,
            error);
    }

    /// <summary>
    /// Expands and absolutises a configured path. Returns null for anything
    /// blank or unusable, which the caller reads as "use the default".
    /// </summary>
    private static string? Absolute(string? value, string appDirectory, string key, ref string? error, bool literal)
    {
        if (string.IsNullOrEmpty(value) || !literal && string.IsNullOrWhiteSpace(value)) return null;

        // Expand reports an unresolved reference itself rather than leaving one
        // for a second parser to spot in its output. Re-scanning the expanded
        // string cannot tell a '$' the expander skipped from one it produced,
        // and would reject a directory that genuinely has a dollar in its name.
        string? problem = null;
        var expanded = literal ? value : Expand(value.Trim(), out problem);

        // Taken literally, a relative "$MYVAULTS/data" becomes a directory
        // actually named "$MYVAULTS" under the application folder, which the
        // app then creates and reports as a location the user chose, while
        // their real vaults sit elsewhere and the folder list comes up empty.
        // Desktop sessions routinely lack variables set in a shell rc, so this
        // is the expected way for a hand-edited pointer file to be wrong.
        if (problem is not null)
        {
            error ??= $"{PointerFileName}: \"{key}\" could not be used — {problem}. "
                      + "The default location is being used instead.";
            return null;
        }

        return Path.GetFullPath(Path.IsPathRooted(expanded)
            ? expanded
            : Path.Combine(appDirectory, expanded));
    }

    /// <summary>
    /// Expands a leading <c>~</c> and <c>$VAR</c> / <c>${VAR}</c> references.
    /// Hand-editing this file is a supported way to configure the app, and both
    /// forms are what anyone editing a config file on Linux will reach for.
    ///
    /// <c>$$</c> is a literal dollar. Paths written by the app are escaped that
    /// way, so a directory whose name genuinely contains a dollar survives the
    /// round trip instead of being read back as a variable reference.
    /// </summary>
    public static string Expand(string value) => Expand(value, out _);

    /// <summary>
    /// As above, additionally reporting why the value could not be expanded.
    /// The caller decides what that means; this only observes it.
    /// </summary>
    /// <param name="problem">
    /// A description of the first unusable reference, or null when the whole
    /// value expanded. Anything reported here leaves the result unusable — the
    /// alternative is treating "$MYVAULTS/data" as a directory actually named
    /// "$MYVAULTS", which the app would then create and present as a location
    /// the user chose while their real vaults sat elsewhere.
    /// </param>
    public static string Expand(string value, out string? problem)
    {
        problem = null;

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        if (value == "~")
        {
            value = home;
        }
        else if (value.StartsWith("~/", StringComparison.Ordinal))
        {
            value = Path.Combine(home, value[2..]);
        }
        else if (value.StartsWith("~", StringComparison.Ordinal))
        {
            // "~someone" is a real shell form this does not implement. Left
            // alone it is not even absolute, so it would quietly become a
            // directory named "~someone" inside the application folder.
            problem = $"\"{value}\" uses ~user, which is not supported here — write the path in full";
            return value;
        }

        var result = new StringBuilder(value.Length);

        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] != '$')
            {
                result.Append(value[i]);
                continue;
            }

            // Trailing dollar, nothing to reference.
            if (i + 1 >= value.Length)
            {
                result.Append('$');
                continue;
            }

            // "$$" is an escaped literal dollar.
            if (value[i + 1] == '$')
            {
                result.Append('$');
                i++;
                continue;
            }

            int start, end;

            if (value[i + 1] == '{')
            {
                start = i + 2;
                end = value.IndexOf('}', start);

                // An unterminated "${VAR" is a typo, not literal text. Taken
                // literally it becomes a directory named "${VAR".
                if (end < 0)
                {
                    problem = $"\"{value}\" has a ${{ with no closing brace";
                    return value;
                }
            }
            else if (char.IsLetter(value[i + 1]) || value[i + 1] == '_')
            {
                // Names start with a letter or underscore, as in the shell, so
                // "$2026" in a directory name is a dollar rather than a broken
                // reference to a variable called "2026".
                start = i + 1;
                end = start;
                while (end < value.Length && (char.IsLetterOrDigit(value[end]) || value[end] == '_')) end++;
            }
            else
            {
                result.Append('$');
                continue;
            }

            var name = value[start..end];
            var resolved = Environment.GetEnvironmentVariable(name);

            if (resolved is null)
            {
                problem = $"${name} is not set";
                return value;
            }

            result.Append(resolved);
            i = value[i + 1] == '{' ? end : end - 1;
        }

        return result.ToString();
    }

    /// <summary>Escapes a path for storage, so reading it back yields the same path.</summary>
    private static string? EscapeForStorage(string? value) =>
        value?.Replace("$", "$$", StringComparison.Ordinal);

    /// <summary>
    /// A copy reporting a different settings file. Used when the settings
    /// service in play was constructed against an explicit path: the location
    /// reported to the user has to be the file actually being read and written,
    /// or the Storage section names one thing while the app uses another — and
    /// a relocation would move the wrong file.
    /// </summary>
    public AppPaths WithSettingsFile(string settingsFile) => new(
        PointerFile, DataDirectory, Path.GetFullPath(settingsFile),
        DataDirectoryIsConfigured, settingsConfigured: true, PointerError);

    // ---- Writing -----------------------------------------------------------

    /// <summary>
    /// True when the pointer file can be created or replaced. An application
    /// installed into a read-only location can still run — it just cannot
    /// remember a new choice, and the Storage settings say so rather than
    /// letting the user set a path that silently reverts on restart.
    /// </summary>
    public static bool CanWritePointer(string? appDirectory = null) =>
        IsWritableDirectory(appDirectory ?? AppDirectory, create: true);

    /// <summary>
    /// Proves a directory is writable by writing to it. Permission bits alone do
    /// not settle it: a read-only mount, a full disk, or an immutable flag all
    /// pass a permissions check and then fail the write half-way through.
    /// </summary>
    public static bool IsWritableDirectory(string directory, bool create = false)
    {
        // A unique name per probe, deleted in a finally. A fixed name let two
        // instances checking the same directory delete each other's probe — one
        // would then report a perfectly good location as unwritable — and a
        // crash between the write and the delete left the dotfile behind inside
        // the user's vault directory.
        var probe = Path.Combine(directory, $".daybook-write-test-{Guid.NewGuid():n}");

        try
        {
            if (create) Directory.CreateDirectory(directory);

            PrivateFile.Write(probe, string.Empty, replace: false);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
        finally
        {
            try { File.Delete(probe); } catch (Exception) { /* Nothing to do. */ }
        }
    }

    /// <summary>
    /// Records a choice of paths. Passing null for either keeps the default for
    /// that path — and, because a null is written as an absent key rather than
    /// an explicit one, a later change to the default is picked up rather than
    /// being frozen in at the moment the user changed something unrelated.
    ///
    /// Paths inside the application directory are stored relative to it, so the
    /// folder stays movable.
    /// </summary>
    /// <returns>
    /// The paths as committed. Returned rather than re-reading the file through
    /// <see cref="Resolve"/>, because Resolve re-runs variable expansion: a
    /// directory the user picked whose name contains a '$' would come back
    /// expanded into a different path — or rejected outright — after their
    /// files had already been moved into it.
    /// </returns>
    public static AppPaths WritePointer(string? dataDirectory, string? settingsFile,
        string? appDirectory = null)
    {
        var dir = appDirectory ?? AppDirectory;

        Directory.CreateDirectory(dir);

        // Escaped on the way in, so a directory whose name contains a dollar
        // reads back as itself on the next launch rather than as a variable
        // reference — which would send the app to the default location while
        // the files it just moved sat where the user put them.
        var json = EncodePointer(dataDirectory, settingsFile, dir);

        var path = Path.Combine(dir, PointerFileName);

        // Nothing configured is expressed as no file at all, so "reset to
        // defaults" leaves the application directory as it was found.
        if (dataDirectory is null && settingsFile is null)
        {
            if (File.Exists(path)) File.Delete(path);
        }
        else
        {
            PrivateFile.Write(path, json);
        }

        return new AppPaths(
            path,
            dataDirectory is null ? DefaultDataDirectory : Normalize(dataDirectory),
            settingsFile is null ? DefaultSettingsFile : Normalize(settingsFile),
            dataDirectory is not null,
            settingsFile is not null,
            null);
    }

    // Exists() conflates an absent leaf with errors such as ENAMETOOLONG.
    // Ask the filesystem, allowing missing first-use and disconnected roots.
    private static void ValidateTarget(string path, bool directory)
    {
        PrivateFile.Check(path, directory);
        if (!directory && Path.EndsInDirectorySeparator(path))
            throw new IOException("Choose a file for settings.");
        var longestMissingName = 0;
        for (string? current = Normalize(path); current != null; current = Path.GetDirectoryName(current))
        {
            try
            {
                var attributes = File.GetAttributes(current);
                if (attributes.HasFlag(FileAttributes.Directory) != directory)
                    throw new IOException(directory ? "A directory is required here." : "Choose a file for settings.");
                if (directory) PrivateFile.CheckMissingNames(current, longestMissingName);
                return;
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
            longestMissingName = Math.Max(longestMissingName, Encoding.UTF8.GetByteCount(Path.GetFileName(current)));
            directory = true;
        }
    }

    internal static void ValidateLocations(string data, string settings, string app)
    {
        var field = "dataDirectory";
        try
        {
            ValidateTarget(data, directory: true);
            field = "settingsFile";
            ValidateSettingsLocation(data, settings, app);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException or UnauthorizedAccessException)
        {
            throw new IOException($"Check {field}. {ex.Message}", ex);
        }
    }

    private static void ValidateSettingsLocation(string data, string settings, string app)
    {
        ValidateTarget(settings, directory: false);
        if (SamePath(data, settings)) throw new IOException("Choose a settings file separate from the data directory.");
        var parent = Path.GetDirectoryName(Normalize(settings))
            ?? throw new IOException("Choose a file for settings.");
        var name = Path.GetFileName(Normalize(settings));
        bool SameDirectory(string other) => SamePath(parent, other)
            || PrivateFile.Identity(parent) is { } id && id == PrivateFile.Identity(other);
        if ((SameDirectory(app) && string.Equals(name, PointerFileName, PathComparison))
            || (VaultFileIo.IsManagedFileName(name) && (SameDirectory(data)
                || SameDirectory(BackupService.VersionsDirectoryFor(data))
                || File.Exists(Path.Join(parent, ".daybook-mirror.json")))))
            throw new IOException("Choose a dedicated settings file. This location is reserved by Daybook.");
        ValidateSettingsName(name);
        if (File.Exists(settings)) SettingsService.ValidateRegistration(SettingsService.ReadProfile(settings));
    }

    internal static void ValidateSettingsName(string name)
    {
        if (name.Equals(".daybook-mirror.json", PathComparison)
            || System.Text.RegularExpressions.Regex.IsMatch(name,
                @"^(?:\.daybook-[a-fA-F0-9]{64}\.json|.*\.sw[vt]\.[0-9]{8}-[0-9]{6}(?:-[0-9]+)?)\z",
                System.Text.RegularExpressions.RegexOptions.Singleline))
            throw new IOException("Choose a dedicated settings file. This name is reserved for backups.");
    }

    // Keep the traditional hand-editable syntax for ordinary choices.
    // Only names that would be trimmed or expanded need literal treatment.
    internal static string EncodePointer(string? dataDirectory, string? settingsFile, string dir)
    {
        ValidateLocations(dataDirectory ?? DefaultDataDirectory, settingsFile ?? DefaultSettingsFile, dir);
        static bool Literal(string? path) => path != null && (path.Trim() != path || path.StartsWith('~'));
        var data = Relativise(dataDirectory, dir);
        var settings = Relativise(settingsFile, dir);
        var json = JsonSerializer.Serialize(new PathsConfig
        {
            DataDirectory = Literal(data) ? data : EscapeForStorage(data),
            SettingsFile = Literal(settings) ? settings : EscapeForStorage(settings),
            LiteralData = Literal(data),
            LiteralSettings = Literal(settings),
        }, Json);
        var config = JsonSerializer.Deserialize<PathsConfig>(json, Json)!;
        string? error = null;
        var resolvedData = Absolute(config.DataDirectory, dir, "dataDirectory", ref error, config.LiteralData);
        var resolvedSettings = Absolute(config.SettingsFile, dir, "settingsFile", ref error, config.LiteralSettings);
        if (error != null || dataDirectory != null && (resolvedData == null || !SamePath(resolvedData, dataDirectory))
            || settingsFile != null && (resolvedSettings == null || !SamePath(resolvedSettings, settingsFile)))
            throw new IOException("These locations cannot be recorded exactly for restart.");
        return json;
    }

    /// <summary>Shortens a path to a relative one when it sits under the app directory.</summary>
    private static string? Relativise(string? path, string appDirectory)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;

        var full = Normalize(path);

        if (!IsUnder(full, appDirectory)) return full;

        var relative = Path.GetRelativePath(Normalize(appDirectory), full);

        // A path that has to climb out of the app directory is clearer, and
        // survives a move better, written out in full.
        return relative.StartsWith("..", StringComparison.Ordinal) ? full : relative;
    }

    // ---- Portable layout ---------------------------------------------------

    /// <summary>Vault directory used by a portable install.</summary>
    public static string PortableDataDirectory(string? appDirectory = null) =>
        Path.Combine(appDirectory ?? AppDirectory, "Data", "Folders");

    /// <summary>Settings file used by a portable install.</summary>
    public static string PortableSettingsFile(string? appDirectory = null) =>
        Path.Combine(appDirectory ?? AppDirectory, "Data", "settings.json");

    /// <summary>The application directory these paths were resolved against.</summary>
    public string AppDirectoryInUse => Path.GetDirectoryName(PointerFile) ?? AppDirectory;

    /// <summary>True when both paths already point inside the application directory.</summary>
    public bool IsPortable =>
        IsUnder(DataDirectory, AppDirectoryInUse) && IsUnder(SettingsFile, AppDirectoryInUse);

    private sealed class PathsConfig
    {
        [JsonPropertyName("literalData"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool LiteralData { get; set; }
        [JsonPropertyName("literalSettings"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool LiteralSettings { get; set; }
        [JsonPropertyName("dataDirectory")] public string? DataDirectory { get; set; }
        [JsonPropertyName("settingsFile")] public string? SettingsFile { get; set; }
    }
}
