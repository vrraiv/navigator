using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SkydiveWin.Models;

namespace SkydiveWin.Services;

/// <summary>
/// Manages Navigator's per-user settings file (%LocalAppData%\Navigator\user-settings.json), layered property-by-property
/// over the app's base appsettings.json defaults. Always runs AppSettings.SanitizeInPlace() on the merged result.
///
/// Safety guarantees:
/// - Never hot-reloads external disk edits during a session; active runs snapshot Current at request start.
/// - Holds an OS-level FileShare.Read handle during active agent runs (AcquireRunWriteLock) so external editors
///   or processes cannot modify user-settings.json while Navigator is running a task.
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

    private readonly object _sync = new();
    private readonly Action<string>? _onWarning;
    private AppSettings _baseDefaults;
    private AppSettings _current;
    private FileStream? _runLockStream;
    private int _runLockRefCount;

    public string? BaseSettingsPath { get; }
    public string UserSettingsPath { get; }
    public bool LoadedWithWarning { get; private set; }
    public string? LastLoadWarning { get; private set; }

    /// <summary>Returns an immutable per-request snapshot of the active merged settings.</summary>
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
        _current = LoadMergedLocked(out bool hadWarning);
        LoadedWithWarning = hadWarning;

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
            }
            catch (Exception ex)
            {
                NotifyWarning($"Could not initialize user settings file '{UserSettingsPath}': {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Applies a settings update from inside Navigator (e.g., Phase 3 Settings window), persists it atomically
    /// to user-settings.json, clamps all values, and notifies listeners. Active runs keep their pre-run snapshot.
    /// </summary>
    public AppSettings SaveChanges(Action<AppSettings> mutator)
    {
        ArgumentNullException.ThrowIfNull(mutator);

        AppSettings updatedSnapshot;
        lock (_sync)
        {
            AppSettings candidate = _current.Clone();
            mutator(candidate);
            candidate.SanitizeInPlace();

            WriteDiffToDiskLocked(candidate);
            _current = candidate;
            updatedSnapshot = _current.Clone();
        }

        SettingsChanged?.Invoke(updatedSnapshot);
        return updatedSnapshot;
    }

    /// <summary>
    /// Holds a FileAccess.ReadWrite, FileShare.Read handle on user-settings.json for the duration of an active
    /// agent run so no external process (Notepad, VS Code, browser Save As, etc.) can open the file for writing
    /// while the agent is acting, while in-process SaveChanges() can still update the file cleanly for the next request.
    /// </summary>
    public IDisposable AcquireRunWriteLock()
    {
        string? warn = null;
        bool acquired = false;
        lock (_sync)
        {
            if (_runLockStream is not null)
            {
                _runLockRefCount++;
                acquired = true;
            }
            else if (File.Exists(UserSettingsPath))
            {
                try
                {
                    _runLockStream = new FileStream(
                        UserSettingsPath,
                        FileMode.Open,
                        FileAccess.ReadWrite,
                        FileShare.Read);
                    _runLockRefCount = 1;
                    acquired = true;
                }
                catch (Exception ex)
                {
                    warn = $"Could not acquire run write-lock on '{UserSettingsPath}': {ex.Message}";
                }
            }
        }

        if (warn is not null)
        {
            NotifyWarning(warn);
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
            if (_runLockRefCount == 0 && _runLockStream is not null)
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
        }
    }

    private AppSettings LoadMergedLocked(out bool hadWarning)
    {
        hadWarning = false;
        AppSettings merged = _baseDefaults.Clone();
        merged.SanitizeInPlace();

        if (!File.Exists(UserSettingsPath))
        {
            return merged;
        }

        try
        {
            string userJson = ReadAllTextShared(UserSettingsPath);
            if (string.IsNullOrWhiteSpace(userJson))
            {
                return merged;
            }

            JsonNode? userNode = JsonNode.Parse(userJson, documentOptions: ParseOptions);
            if (userNode is not JsonObject userObj)
            {
                hadWarning = true;
                NotifyWarning($"User settings file '{UserSettingsPath}' is not a JSON object; using defaults.");
                return merged;
            }

            JsonObject mergedObj = JsonSerializer.SerializeToNode(merged)!.AsObject();
            var existingKeys = mergedObj
                .Select(kv => kv.Key)
                .ToDictionary(k => k, k => k, StringComparer.OrdinalIgnoreCase);

            foreach (var kv in userObj)
            {
                // Support "StartingModel" as an alias for "Model".
                string targetKey = kv.Key.Equals("StartingModel", StringComparison.OrdinalIgnoreCase)
                    ? nameof(AppSettings.Model)
                    : kv.Key;

                if (existingKeys.TryGetValue(targetKey, out string? canonicalKey))
                {
                    mergedObj[canonicalKey] = kv.Value?.DeepClone();
                }
            }

            AppSettings? deserialized = mergedObj.Deserialize<AppSettings>(ReadOptions);
            if (deserialized is null)
            {
                hadWarning = true;
                NotifyWarning($"User settings file '{UserSettingsPath}' could not be deserialized; using defaults.");
                return merged;
            }

            deserialized.SanitizeInPlace();
            return deserialized;
        }
        catch (Exception ex)
        {
            hadWarning = true;
            NotifyWarning($"User settings file '{UserSettingsPath}' is malformed ({ex.Message}); using defaults.");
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

    private void NotifyWarning(string message)
    {
        LastLoadWarning ??= message;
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
