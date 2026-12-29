using System.IO;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SkydiveWin.Models;

namespace SkydiveWin.Services;

/// <summary>
/// Manages Navigator's per-user settings file (%LocalAppData%\Navigator\user-settings.json), layered property-by-property
/// over the app's base appsettings.json defaults. Applies each key individually so one mistyped property never wipes
/// valid settings (such as a lowered spend limit), and always runs AppSettings.SanitizeInPlace() on the merged result.
///
/// Safety guarantees:
/// - ReloadFromDisk() runs only when idle (before a request starts), never during an active run.
/// - AcquireRunWriteLock() holds OS FileShare.Read locks on BOTH user-settings.json (OpenOrCreate) and the base
///   appsettings.json file for the duration of an active agent run so no external editor or process can modify them
///   while Navigator is acting.
/// </summary>
public sealed class UserSettingsStore
{
    public const string DefaultFileName = "user-settings.json";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly JsonDocumentOptions ParseOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };
    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };
    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true
    };

    private static readonly Dictionary<string, PropertyInfo> WritableProperties =
        typeof(AppSettings)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.CanRead && p.CanWrite && p.GetIndexParameters().Length == 0)
            .ToDictionary(p => p.Name, p => p, StringComparer.OrdinalIgnoreCase);

    private readonly record struct FileStamp(bool Exists, long Length, long LastWriteUtcTicks);

    private readonly object _sync = new();
    private readonly Action<string>? _onWarning;
    private readonly AppSettings _baseDefaults;
    private AppSettings _current;
    private FileStamp _lastObservedFileStamp;
    private string? _lastNotifiedWarning;
    private FileStream? _runLockStream;
    private FileStream? _baseRunLockStream;
    private int _runLockRefCount;

    public string? BaseSettingsPath { get; }
    public string UserSettingsPath { get; }
    public bool LoadedWithWarning { get; private set; }
    public string? LastLoadWarning { get; private set; }
    public int DiskReadCount { get; private set; }

    /// <summary>Returns an immutable snapshot of the active merged settings.</summary>
    public AppSettings Current
    {
        get
        {
            lock (_sync)
            {
                return _current.Clone();
            }
        }
    }

    public event Action<AppSettings>? SettingsChanged;

    public UserSettingsStore(
        string? baseSettingsPath = null,
        string? userSettingsPath = null,
        Action<string>? onWarning = null,
        bool ensureUserFileExists = false)
    {
        BaseSettingsPath = string.IsNullOrWhiteSpace(baseSettingsPath)
            ? AppSettings.ResolveBaseSettingsPath()
            : baseSettingsPath;
        UserSettingsPath = string.IsNullOrWhiteSpace(userSettingsPath)
            ? GetDefaultUserSettingsPath()
            : userSettingsPath;
        _onWarning = onWarning;

        _baseDefaults = AppSettings.LoadFromBasePath(BaseSettingsPath);
        _lastObservedFileStamp = ReadFileStamp(UserSettingsPath);
        _current = LoadMergedLocked(previous: null, out bool hadWarning, out string? warning, out _);
        LoadedWithWarning = hadWarning;
        LastLoadWarning = warning;

        if (warning is not null)
        {
            _lastNotifiedWarning = warning;
            NotifyWarning(warning);
        }

        if (ensureUserFileExists)
        {
            EnsureFileExists();
        }
    }

    public static string GetDefaultUserSettingsPath() =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Navigator",
            DefaultFileName);

    /// <summary>
    /// Ensures user-settings.json exists on disk (creating "{}" if absent) so AcquireRunWriteLock can
    /// always hold an OS write-deny handle during active agent runs.
    /// </summary>
    public void EnsureFileExists()
    {
        string? warn = null;
        lock (_sync)
        {
            try
            {
                if (File.Exists(UserSettingsPath))
                {
                    return;
                }

                string? dir = Path.GetDirectoryName(UserSettingsPath);
                if (!string.IsNullOrWhiteSpace(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                File.WriteAllText(UserSettingsPath, "{}\n", Utf8NoBom);
                _lastObservedFileStamp = ReadFileStamp(UserSettingsPath);
            }
            catch (Exception ex)
            {
                warn = $"Could not initialize user settings file '{UserSettingsPath}': {ex.Message}";
            }
        }

        if (warn is not null)
        {
            NotifyWarningDeduplicated(warn);
        }
    }

    /// <summary>
    /// Re-reads user-settings.json from disk when idle (never while a run write-lock is held) and ONLY when
    /// the file's existence, length, or last-write timestamp has changed since the last read. If the file cannot
    /// be parsed, keeps the last valid settings intact and emits a warning only when the warning text changes.
    /// </summary>
    public AppSettings ReloadFromDisk()
    {
        AppSettings snapshot;
        string? warningToEmit = null;

        lock (_sync)
        {
            if (_runLockRefCount > 0)
            {
                return _current.Clone();
            }

            FileStamp currentStamp = ReadFileStamp(UserSettingsPath);
            if (currentStamp == _lastObservedFileStamp)
            {
                return _current.Clone();
            }

            _lastObservedFileStamp = currentStamp;
            AppSettings candidate = LoadMergedLocked(previous: _current, out bool hadWarning, out string? warning, out bool parseFailed);
            LoadedWithWarning = hadWarning;
            if (parseFailed)
            {
                // Keep last good _current so a half-edited file never resets a lowered spend limit to defaults.
                warning = warning is not null
                    ? warning.Replace("; using defaults.", "; kept previous settings.", StringComparison.Ordinal)
                    : "User settings file could not be parsed; kept previous settings.";
                LastLoadWarning = warning;
            }
            else
            {
                _current = candidate;
                if (warning is not null)
                {
                    LastLoadWarning = warning;
                }
                else
                {
                    _lastNotifiedWarning = null;
                }
            }

            if (warning is not null && !string.Equals(warning, _lastNotifiedWarning, StringComparison.Ordinal))
            {
                _lastNotifiedWarning = warning;
                warningToEmit = warning;
            }

            snapshot = _current.Clone();
        }

        if (warningToEmit is not null)
        {
            NotifyWarning(warningToEmit);
        }

        return snapshot;
    }

    /// <summary>
    /// Applies a settings update from inside Navigator (e.g., Phase 3 Settings window), persists it to
    /// user-settings.json, clamps all values, and notifies listeners. Active runs keep their pre-run snapshot.
    /// </summary>
    public AppSettings SaveChanges(Action<AppSettings> mutator)
    {
        ArgumentNullException.ThrowIfNull(mutator);

        AppSettings updatedSnapshot;
        lock (_sync)
        {
            // When idle, always reload any concurrent hand edits from disk first so saving one setting from the UI
            // never silently overwrites unrelated changes made in an external editor while Settings was open.
            if (_runLockRefCount == 0 && File.Exists(UserSettingsPath))
            {
                FileStamp currentStamp = ReadFileStamp(UserSettingsPath);
                AppSettings reloaded = LoadMergedLocked(previous: _current, out bool hadWarning, out string? warning, out bool parseFailed);
                _lastObservedFileStamp = currentStamp;
                if (!parseFailed)
                {
                    _current = reloaded;
                    LoadedWithWarning = hadWarning;
                    LastLoadWarning = warning;
                }
            }

            AppSettings candidate = _current.Clone();
            mutator(candidate);
            candidate.SanitizeInPlace();

            WriteDiffToDiskLocked(candidate);
            _lastObservedFileStamp = ReadFileStamp(UserSettingsPath);
            _lastNotifiedWarning = null;
            LoadedWithWarning = false;
            LastLoadWarning = null;
            _current = candidate;
            updatedSnapshot = _current.Clone();
        }

        SettingsChanged?.Invoke(updatedSnapshot);
        return updatedSnapshot;
    }

    /// <summary>
    /// Holds OS FileShare.Read handles on user-settings.json (OpenOrCreate) and BaseSettingsPath (appsettings.json)
    /// for the duration of an active agent run so no external process can modify either file while the agent is acting,
    /// while in-process SaveChanges() can still update user-settings.json cleanly for the next request.
    /// </summary>
    public IDisposable AcquireRunWriteLock()
    {
        var warnings = new List<string>();
        bool acquired = false;
        lock (_sync)
        {
            if (_runLockRefCount > 0)
            {
                _runLockRefCount++;
                acquired = true;
            }
            else
            {
                try
                {
                    string? dir = Path.GetDirectoryName(UserSettingsPath);
                    if (!string.IsNullOrWhiteSpace(dir))
                    {
                        Directory.CreateDirectory(dir);
                    }

                    bool existedBefore = File.Exists(UserSettingsPath);
                    _runLockStream = new FileStream(
                        UserSettingsPath,
                        FileMode.OpenOrCreate,
                        FileAccess.ReadWrite,
                        FileShare.Read);

                    if (!existedBefore)
                    {
                        byte[] emptyObj = Utf8NoBom.GetBytes("{}\n");
                        _runLockStream.Write(emptyObj, 0, emptyObj.Length);
                        _runLockStream.Flush();
                        warnings.Add($"User settings file '{UserSettingsPath}' was missing; recreated empty file to lock during run.");
                    }

                    acquired = true;
                }
                catch (Exception ex)
                {
                    warnings.Add($"Could not acquire run write-lock on '{UserSettingsPath}': {ex.Message}");
                }

                if (!string.IsNullOrWhiteSpace(BaseSettingsPath) && File.Exists(BaseSettingsPath))
                {
                    try
                    {
                        _baseRunLockStream = new FileStream(
                            BaseSettingsPath,
                            FileMode.Open,
                            FileAccess.Read,
                            FileShare.Read);
                        acquired = true;
                    }
                    catch (Exception ex)
                    {
                        warnings.Add($"Could not acquire run write-lock on '{BaseSettingsPath}': {ex.Message}");
                    }
                }

                if (acquired)
                {
                    _runLockRefCount = 1;
                }
            }
        }

        foreach (string w in warnings)
        {
            NotifyWarning(w);
        }

        return acquired ? new RunLockRelease(this) : NoOpLock.Instance;
    }

    private void ReleaseRunWriteLock()
    {
        lock (_sync)
        {
            if (_runLockRefCount <= 0)
            {
                return;
            }

            _runLockRefCount--;
            if (_runLockRefCount == 0)
            {
                if (_runLockStream is not null)
                {
                    try
                    {
                        _runLockStream.Flush();
                        _runLockStream.Dispose();
                    }
                    catch
                    {
                        // Ignore close errors on release.
                    }
                    finally
                    {
                        _runLockStream = null;
                    }
                }

                if (_baseRunLockStream is not null)
                {
                    try
                    {
                        _baseRunLockStream.Dispose();
                    }
                    catch
                    {
                        // Ignore close errors on release.
                    }
                    finally
                    {
                        _baseRunLockStream = null;
                    }
                }
            }
        }
    }

    private AppSettings LoadMergedLocked(
        AppSettings? previous,
        out bool hadWarning,
        out string? warningMessage,
        out bool parseFailed)
    {
        hadWarning = false;
        warningMessage = null;
        parseFailed = false;
        AppSettings merged = _baseDefaults.Clone();
        merged.SanitizeInPlace();

        if (!File.Exists(UserSettingsPath))
        {
            return merged;
        }

        try
        {
            DiskReadCount++;
            string userJson = ReadAllTextShared(UserSettingsPath);
            if (string.IsNullOrWhiteSpace(userJson))
            {
                return merged;
            }

            JsonNode? userNode = JsonNode.Parse(userJson, documentOptions: ParseOptions);
            if (userNode is not JsonObject userObj)
            {
                hadWarning = true;
                parseFailed = true;
                warningMessage = "Ignored user-settings.json because it is not a JSON object; using defaults.";
                return merged;
            }

            var unknownKeys = new List<string>();
            var invalidKeys = new List<string>();
            foreach (var kv in userObj)
            {
                // Support "StartingModel" as an alias for "Model".
                string targetKey = kv.Key.Equals("StartingModel", StringComparison.OrdinalIgnoreCase)
                    ? nameof(AppSettings.Model)
                    : kv.Key;

                if (!WritableProperties.TryGetValue(targetKey, out PropertyInfo? prop))
                {
                    unknownKeys.Add(kv.Key);
                    continue;
                }

                try
                {
                    object? value = kv.Value is null
                        ? null
                        : kv.Value.Deserialize(prop.PropertyType, ReadOptions);

                    if (value is null && prop.PropertyType.IsValueType && Nullable.GetUnderlyingType(prop.PropertyType) is null)
                    {
                        invalidKeys.Add(kv.Key);
                        if (previous is not null)
                        {
                            prop.SetValue(merged, prop.GetValue(previous));
                        }
                        continue;
                    }

                    prop.SetValue(merged, value);
                }
                catch
                {
                    invalidKeys.Add(kv.Key);
                    if (previous is not null)
                    {
                        prop.SetValue(merged, prop.GetValue(previous));
                    }
                }
            }

            merged.SanitizeInPlace();

            if (unknownKeys.Count > 0 || invalidKeys.Count > 0)
            {
                hadWarning = true;
                var parts = new List<string>();
                if (unknownKeys.Count > 0)
                {
                    parts.Add($"unknown setting(s): {string.Join(", ", unknownKeys)}");
                }

                if (invalidKeys.Count > 0)
                {
                    parts.Add($"invalid value(s): {string.Join(", ", invalidKeys)}");
                }

                warningMessage = $"Ignored {string.Join("; ", parts)} in user-settings.json.";
            }

            return merged;
        }
        catch (Exception ex)
        {
            hadWarning = true;
            parseFailed = true;
            warningMessage = $"User settings file could not be read ({ex.Message}); using defaults.";
            return merged;
        }
    }

    private void WriteDiffToDiskLocked(AppSettings updated)
    {
        JsonObject baseObj = JsonSerializer.SerializeToNode(_baseDefaults)!.AsObject();
        JsonObject updatedObj = JsonSerializer.SerializeToNode(updated)!.AsObject();
        var diffObj = new JsonObject();

        foreach (var kv in updatedObj)
        {
            string baseText = baseObj[kv.Key]?.ToJsonString() ?? "null";
            string newText = kv.Value?.ToJsonString() ?? "null";
            if (!string.Equals(baseText, newText, StringComparison.Ordinal))
            {
                diffObj[kv.Key] = kv.Value?.DeepClone();
            }
        }

        string? dir = Path.GetDirectoryName(UserSettingsPath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string payload = diffObj.ToJsonString(WriteOptions) + "\n";
        if (_runLockStream is not null)
        {
            byte[] bytes = Utf8NoBom.GetBytes(payload);
            _runLockStream.Seek(0, SeekOrigin.Begin);
            _runLockStream.SetLength(0);
            _runLockStream.Write(bytes, 0, bytes.Length);
            _runLockStream.Flush();
            return;
        }

        string tmpPath = UserSettingsPath + ".tmp." + Guid.NewGuid().ToString("N")[..8];
        File.WriteAllText(tmpPath, payload, Utf8NoBom);
        try
        {
            File.Move(tmpPath, UserSettingsPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmpPath))
            {
                try { File.Delete(tmpPath); } catch { }
            }
        }
    }

    private static string ReadAllTextShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(fs, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static FileStamp ReadFileStamp(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            return fi.Exists
                ? new FileStamp(true, fi.Length, fi.LastWriteTimeUtc.Ticks)
                : new FileStamp(false, 0, 0);
        }
        catch
        {
            return new FileStamp(false, 0, 0);
        }
    }

    private void NotifyWarningDeduplicated(string message)
    {
        bool shouldEmit;
        lock (_sync)
        {
            shouldEmit = !string.Equals(message, _lastNotifiedWarning, StringComparison.Ordinal);
            if (shouldEmit)
            {
                _lastNotifiedWarning = message;
            }
        }

        if (shouldEmit)
        {
            NotifyWarning(message);
        }
    }

    private void NotifyWarning(string message)
    {
        try
        {
            _onWarning?.Invoke(message);
        }
        catch
        {
            // Never disrupt startup or runs if diagnostic logging fails.
        }
    }

    private sealed class RunLockRelease(UserSettingsStore owner) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.ReleaseRunWriteLock();
            }
        }
    }

    private sealed class NoOpLock : IDisposable
    {
        public static readonly NoOpLock Instance = new();
        public void Dispose() { }
    }
}
