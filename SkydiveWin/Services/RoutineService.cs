using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SkydiveWin.Services;

/// <summary>
/// Disk-backed storage and strict schema validation for plain-English reusable voice routines
/// (`%LocalAppData%\Navigator\routines.json`). Never persists raw tool JSON, scripts, or screenshots.
/// </summary>
public sealed class RoutineService : IRoutineService
{
    public const int MaxRoutines = 50;
    public const int MaxNameLength = 60;
    public const int MaxTriggerLength = 80;
    public const int MaxGoalLength = 600;
    public const int MaxStepsCount = 12;
    public const int MaxStepLength = 200;

    private static readonly Regex WhitespaceCollapse = new(@"\s+", RegexOptions.Compiled);
    private static readonly Regex PunctuationStrip = new(@"[^\p{L}\p{N}\s]+", RegexOptions.Compiled);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly object _sync = new();
    private readonly string _storagePath;
    private readonly List<SavedRoutine> _routines = new();

    public event Action? RoutinesChanged;

    public RoutineService(string? customStoragePath = null)
    {
        _storagePath = !string.IsNullOrWhiteSpace(customStoragePath)
            ? customStoragePath
            : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Navigator",
                "routines.json");

        LoadFromDisk();
    }

    public IReadOnlyList<SavedRoutine> ListRoutines()
    {
        lock (_sync)
        {
            return _routines.ToList();
        }
    }

    private static readonly Regex SlugInvalidChars = new(@"[^a-z0-9\-_]+", RegexOptions.Compiled);

    public static string BuildRoutineId(string rawName)
    {
        if (!string.IsNullOrWhiteSpace(rawName))
        {
            string lower = rawName.Trim().ToLowerInvariant();
            string slug = SlugInvalidChars.Replace(lower, "-").Trim('-');
            if (slug.Length > 40)
            {
                slug = slug[..40].TrimEnd('-');
            }

            if (!string.IsNullOrWhiteSpace(slug))
            {
                return slug;
            }
        }

        // Deterministic hash fallback for non-ASCII names (never emits random "widget-" IDs).
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(rawName ?? string.Empty));
        return "routine-" + Convert.ToHexString(hash.AsSpan(0, 4)).ToLowerInvariant();
    }

    public SavedRoutine SaveRoutine(RoutineDraft draft)
    {
        var validated = ValidateAndSanitizeDraft(draft);
        string id = BuildRoutineId(validated.Name);

        SavedRoutine saved;
        lock (_sync)
        {
            int existingIdx = _routines.FindIndex(r =>
                r.Id.Equals(id, StringComparison.OrdinalIgnoreCase)
                || r.Name.Equals(validated.Name, StringComparison.OrdinalIgnoreCase));

            if (existingIdx >= 0)
            {
                var prev = _routines[existingIdx];
                saved = new SavedRoutine(
                    prev.Id,
                    validated.Name,
                    validated.TriggerPhrase,
                    validated.Goal,
                    validated.Steps,
                    prev.CreatedAtUtc,
                    prev.LastRunAtUtc);
                _routines[existingIdx] = saved;
            }
            else
            {
                if (_routines.Count >= MaxRoutines)
                {
                    throw new InvalidOperationException(
                        $"Routine limit reached ({MaxRoutines}). Delete an existing routine before saving a new one.");
                }

                saved = new SavedRoutine(
                    id,
                    validated.Name,
                    validated.TriggerPhrase,
                    validated.Goal,
                    validated.Steps,
                    DateTimeOffset.UtcNow);
                _routines.Add(saved);
            }

            PersistToDiskLocked();
        }

        RoutinesChanged?.Invoke();
        return saved;
    }

    public bool DeleteRoutine(string idOrName)
    {
        if (string.IsNullOrWhiteSpace(idOrName))
        {
            return false;
        }

        string needle = idOrName.Trim();
        string slug = BuildRoutineId(needle);
        bool removed;
        lock (_sync)
        {
            removed = _routines.RemoveAll(r =>
                r.Id.Equals(needle, StringComparison.OrdinalIgnoreCase)
                || r.Id.Equals(slug, StringComparison.OrdinalIgnoreCase)
                || r.Name.Equals(needle, StringComparison.OrdinalIgnoreCase)
                || r.TriggerPhrase.Equals(needle, StringComparison.OrdinalIgnoreCase)) > 0;

            if (removed)
            {
                PersistToDiskLocked();
            }
        }

        if (removed)
        {
            RoutinesChanged?.Invoke();
        }

        return removed;
    }

    public SavedRoutine? TryMatchVoiceTrigger(string? transcript)
    {
        string norm = NormalizePhrase(transcript);
        if (string.IsNullOrEmpty(norm))
        {
            return null;
        }

        // Strip common leading invocation prefixes ("run routine X", "run X", "start routine X").
        string candidate = norm;
        foreach (string prefix in new[] { "run routine ", "start routine ", "execute routine ", "run ", "start " })
        {
            if (candidate.StartsWith(prefix, StringComparison.Ordinal))
            {
                candidate = candidate[prefix.Length..].Trim();
                break;
            }
        }

        lock (_sync)
        {
            foreach (var r in _routines)
            {
                string triggerNorm = NormalizePhrase(r.TriggerPhrase);
                string nameNorm = NormalizePhrase(r.Name);

                if ((!string.IsNullOrEmpty(triggerNorm) && (norm == triggerNorm || candidate == triggerNorm))
                    || (!string.IsNullOrEmpty(nameNorm) && candidate == nameNorm && norm != nameNorm))
                {
                    return r;
                }
            }
        }

        return null;
    }

    public void MarkRoutineRun(string id)
    {
        lock (_sync)
        {
            int idx = _routines.FindIndex(r => r.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0)
            {
                _routines[idx] = _routines[idx] with { LastRunAtUtc = DateTimeOffset.UtcNow };
                PersistToDiskLocked();
            }
        }
    }

    public string BuildExecutionInstruction(SavedRoutine routine)
    {
        var sb = new StringBuilder();
        sb.Append($"Run saved routine \"{routine.Name}\": {routine.Goal}");
        if (routine.Steps.Count > 0)
        {
            sb.Append("\nFollow these plain-English steps (respecting all normal safety and approval rules):");
            for (int i = 0; i < routine.Steps.Count; i++)
            {
                sb.Append($"\n{i + 1}. {routine.Steps[i]}");
            }
        }

        return sb.ToString();
    }

    public static RoutineDraft ValidateAndSanitizeDraft(RoutineDraft draft)
    {
        string name = CleanSingleLine(draft.Name, MaxNameLength);
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("Routine name cannot be empty.");
        }

        string goal = CleanMultiLine(draft.Goal, MaxGoalLength);
        if (string.IsNullOrWhiteSpace(goal))
        {
            throw new ArgumentException("Routine goal cannot be empty.");
        }

        string trigger = CleanSingleLine(string.IsNullOrWhiteSpace(draft.TriggerPhrase) ? name : draft.TriggerPhrase, MaxTriggerLength);
        if (string.IsNullOrWhiteSpace(trigger))
        {
            trigger = name;
        }

        var steps = new List<string>();
        if (draft.Steps is not null)
        {
            foreach (string rawStep in draft.Steps)
            {
                if (steps.Count >= MaxStepsCount)
                {
                    break;
                }

                string clean = CleanSingleLine(rawStep, MaxStepLength);
                if (!string.IsNullOrWhiteSpace(clean))
                {
                    steps.Add(clean);
                }
            }
        }

        return new RoutineDraft(name, trigger, goal, steps);
    }

    private void LoadFromDisk()
    {
        if (!File.Exists(_storagePath))
        {
            return;
        }

        try
        {
            var info = new FileInfo(_storagePath);
            if (info.Length > 512_000)
            {
                BackupCorruptStoreFile();
                return;
            }

            string json = File.ReadAllText(_storagePath, Encoding.UTF8);
            var parsed = JsonSerializer.Deserialize<RoutineStoreFile>(json, JsonOptions);
            if (parsed is null || parsed.Version != 1 || parsed.Routines is null)
            {
                BackupCorruptStoreFile();
                return;
            }

            lock (_sync)
            {
                _routines.Clear();
                var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var entry in parsed.Routines)
                {
                    if (_routines.Count >= MaxRoutines || entry is null)
                    {
                        break;
                    }

                    try
                    {
                        var clean = ValidateAndSanitizeDraft(new RoutineDraft(
                            entry.Name ?? string.Empty,
                            entry.TriggerPhrase ?? string.Empty,
                            entry.Goal ?? string.Empty,
                            entry.Steps ?? Array.Empty<string>()));

                        string id = BuildRoutineId(string.IsNullOrWhiteSpace(entry.Id) ? clean.Name : entry.Id);
                        if (!seenIds.Add(id))
                        {
                            continue;
                        }

                        _routines.Add(new SavedRoutine(
                            id,
                            clean.Name,
                            clean.TriggerPhrase,
                            clean.Goal,
                            clean.Steps,
                            entry.CreatedAtUtc == default ? DateTimeOffset.UtcNow : entry.CreatedAtUtc,
                            entry.LastRunAtUtc));
                    }
                    catch
                    {
                        // Skip invalid entries while preserving valid routines.
                    }
                }
            }
        }
        catch
        {
            BackupCorruptStoreFile();
        }
    }

    private void BackupCorruptStoreFile()
    {
        try
        {
            if (File.Exists(_storagePath))
            {
                File.Move(_storagePath, _storagePath + ".corrupt", overwrite: true);
            }
        }
        catch
        {
            // Best-effort backup only.
        }
    }

    private void PersistToDiskLocked()
    {
        try
        {
            string? dir = Path.GetDirectoryName(_storagePath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var fileObj = new RoutineStoreFile
            {
                Version = 1,
                Routines = _routines.Select(r => new RoutineStoreEntry
                {
                    Id = r.Id,
                    Name = r.Name,
                    TriggerPhrase = r.TriggerPhrase,
                    Goal = r.Goal,
                    Steps = r.Steps.ToArray(),
                    CreatedAtUtc = r.CreatedAtUtc,
                    LastRunAtUtc = r.LastRunAtUtc
                }).ToList()
            };

            string json = JsonSerializer.Serialize(fileObj, JsonOptions);
            string tmpPath = _storagePath + ".tmp";
            File.WriteAllText(tmpPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tmpPath, _storagePath, overwrite: true);
        }
        catch
        {
            // Best-effort persistence.
        }
    }

    private static string NormalizePhrase(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        string stripped = PunctuationStrip.Replace(raw.Trim().ToLowerInvariant(), " ");
        return WhitespaceCollapse.Replace(stripped, " ").Trim();
    }

    private static string CleanSingleLine(string? raw, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(Math.Min(raw.Length, maxLen + 8));
        foreach (char c in raw)
        {
            if (c is '\r' or '\n' or '\t')
            {
                sb.Append(' ');
            }
            else if (!char.IsControl(c))
            {
                sb.Append(c);
            }
        }

        string collapsed = WhitespaceCollapse.Replace(sb.ToString(), " ").Trim();
        return collapsed.Length > maxLen ? collapsed[..maxLen].TrimEnd() : collapsed;
    }

    private static string CleanMultiLine(string? raw, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(Math.Min(raw.Length, maxLen + 8));
        foreach (char c in raw)
        {
            if (c == '\n')
            {
                sb.Append('\n');
            }
            else if (c is '\r' or '\t')
            {
                sb.Append(' ');
            }
            else if (!char.IsControl(c))
            {
                sb.Append(c);
            }
        }

        string trimmed = sb.ToString().Trim();
        return trimmed.Length > maxLen ? trimmed[..maxLen].TrimEnd() : trimmed;
    }

    private sealed class RoutineStoreFile
    {
        public int Version { get; set; }
        public List<RoutineStoreEntry>? Routines { get; set; }
    }

    private sealed class RoutineStoreEntry
    {
        public string? Id { get; set; }
        public string? Name { get; set; }
        public string? TriggerPhrase { get; set; }
        public string? Goal { get; set; }
        public string[]? Steps { get; set; }
        public DateTimeOffset CreatedAtUtc { get; set; }
        public DateTimeOffset? LastRunAtUtc { get; set; }
    }
}
