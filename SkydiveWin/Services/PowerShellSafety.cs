using System.Diagnostics;
using System.IO;
using System.Text;
using SkydiveWin.Interop;

namespace SkydiveWin.Services;

public sealed record PowerShellExecResult(
    int ExitCode,
    string Output,
    bool TimedOut,
    bool RejectedByPolicy = false);

public sealed record RecycleBatchResult(
    List<string> Recycled,
    List<string> Rejected,
    List<string> Failed);

/// <summary>
/// Enforces structured PowerShell safety:
/// 1) query_powershell runs inside a child-process PowerShell AST validator (exact cmdlet allowlist,
///    scriptblock-only ForEach-Object, no property/index assignments, no .NET/static calls, no redirection,
///    no Using/Function definitions) PLUS FileSystem-only runtime proxy cmdlets that filter every input
///    and output path against sensitive credential/secret locations.
/// 2) recycle_files enforces fixed local drives, protected system/AppData/ProgramData trees, size/item caps,
///    and SHFileOperation with FOF_ALLOWUNDO | FOF_WANTNUKEWARNING so items are never silently nuked.
/// 3) run_powershell_mutate executes only after explicit user approval, with separate stdout/stderr budgeting.
/// </summary>
public static class PowerShellSafety
{
    public const long MaxRecycleItemBytes = 256L * 1024L * 1024L; // 256 MB cap to stay safely within Recycle Bin quota
    public const int MaxRecycleDirectoryEntries = 2000;

    /// <summary>recycle_files asks first for more than this many items, or for any folder.</summary>
    public const int RecycleApprovalThreshold = 3;

    /// <summary>
    /// Decides whether recycle_files must ask first, and builds the list shown on the approval card. A folder always
    /// asks, because one path can hold thousands of files. The count runs across the user's whole request, so that
    /// several small batches cannot stay under the threshold.
    /// </summary>
    public static (bool NeedsApproval, string Listing) DescribeRecycleForApproval(
        IReadOnlyList<string> paths,
        int alreadyRecycledThisRequest = 0,
        Func<string, bool>? isDirectory = null)
    {
        isDirectory ??= Directory.Exists;
        bool anyFolder = false;
        var lines = new List<string>(paths.Count);
        foreach (string path in paths)
        {
            // Show the resolved path, not the string as the model wrote it, and test that same path for being a folder.
            string shown = path;
            try
            {
                shown = Path.GetFullPath(path.Trim());
            }
            catch
            {
                // Keep the raw string; validation rejects it later.
            }

            bool folder;
            try
            {
                folder = isDirectory(shown);
            }
            catch
            {
                folder = false;
            }

            anyFolder |= folder;
            lines.Add(folder ? $"{shown}  (folder and everything in it)" : shown);
        }

        return (anyFolder || alreadyRecycledThisRequest + paths.Count > RecycleApprovalThreshold, string.Join("\n", lines));
    }

    public static readonly string[] AllowedQueryCmdlets =
    [
        "Get-ChildItem",
        "Get-Item",
        "Get-ItemProperty",
        "Get-Content",
        "Select-String",
        "Test-Path",
        "Resolve-Path",
        "Split-Path",
        "Join-Path",
        "Measure-Object",
        "Select-Object",
        "Where-Object",
        "Sort-Object",
        "Group-Object",
        "Format-Table",
        "Format-List",
        "Out-String",
        "ConvertTo-Json",
        "Get-Process",
        "Get-Service",
        "Get-Date",
        "Get-Location",
        "Get-Volume",
        "Write-Output",
        "ForEach-Object",
        "Get-ShortcutInfo",
        "Get-DesktopShortcuts"
    ];

    /// <summary>
    /// Path segments or filenames that must never be read by query_powershell or recycled by recycle_files.
    /// Matched both as path segments and substrings so bare ".ssh" / Join-Path tricks are caught.
    /// </summary>
    public static readonly string[] BlockedSensitiveSegments =
    [
        ".ssh",
        ".aws",
        ".azure",
        ".kube",
        ".gnupg",
        ".claude",
        ".gemini",
        ".docker",
        ".env",
        ".npmrc",
        ".netrc",
        ".pypirc",
        ".git-credentials",
        "id_rsa",
        "id_ed25519",
        "id_ecdsa",
        "credentials",
        "login data",
        "web data",
        "local state",
        "cookies",
        "keychain",
        "wallet.dat",
        "ntds.dit",
        "token.json",
        "secrets.json",
        "consolehost_history.txt",
        "user-settings.json",
        "usage-ledger.jsonl",
        "appsettings.json"
    ];

    public static readonly string[] BlockedSensitiveExtensions =
    [
        ".pem",
        ".pfx",
        ".p12",
        ".ppk",
        ".kdbx",
        ".key"
    ];

    public static readonly string[] BlockedSensitivePathFragments =
    [
        @"\microsoft\protect",
        @"/microsoft/protect",
        @"\microsoft\credentials",
        @"/microsoft/credentials",
        @"\microsoft\vault",
        @"/microsoft/vault",
        @"\system32\config\sam",
        @"/system32/config/sam",
        @"\appdata\local\navigator",
        @"/appdata/local/navigator"
    ];

    public static bool ContainsBlockedSensitivePath(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        string lower = text.Trim().ToLowerInvariant();
        foreach (string fragment in BlockedSensitivePathFragments)
        {
            if (lower.Contains(fragment, StringComparison.Ordinal))
            {
                return true;
            }
        }

        // Tokenize on path separators, quotes, and whitespace to catch both full paths and bare segments like '.ssh' or '.env'.
        string[] tokens = lower.Split(
            ['\\', '/', '"', '\'', ' ', '\t', '\r', '\n', ';', ',', '(', ')'],
            StringSplitOptions.RemoveEmptyEntries);

        foreach (string token in tokens)
        {
            foreach (string seg in BlockedSensitiveSegments)
            {
                if (token.Equals(seg, StringComparison.Ordinal)
                    || token.StartsWith(seg + ".", StringComparison.Ordinal)
                    || token.EndsWith("." + seg, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            foreach (string ext in BlockedSensitiveExtensions)
            {
                if (token.EndsWith(ext, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        // Also catch multi-word filenames directly.
        return lower.Contains("login data", StringComparison.Ordinal)
            || lower.Contains("web data", StringComparison.Ordinal)
            || lower.Contains("local state", StringComparison.Ordinal);
    }

    /// <summary>
    /// Formats stdout and stderr into a single response string while reserving dedicated space for stderr
    /// so error messages are never truncated away behind verbose stdout.
    /// </summary>
    public static string FormatStdoutAndStderr(string stdout, string stderr, int maxTotalChars)
    {
        int budget = Math.Max(512, maxTotalChars);
        string cleanOut = (stdout ?? string.Empty).Trim();
        string cleanErr = (stderr ?? string.Empty).Trim();

        if (string.IsNullOrEmpty(cleanErr))
        {
            return cleanOut.Length <= budget
                ? cleanOut
                : cleanOut[..budget] + "\n...[stdout truncated]";
        }

        if (string.IsNullOrEmpty(cleanOut))
        {
            string prefix = "STDERR:\n";
            int errLimit = Math.Max(128, budget - prefix.Length);
            return cleanErr.Length <= errLimit
                ? prefix + cleanErr
                : prefix + cleanErr[..errLimit] + "\n...[stderr truncated]";
        }

        const string separator = "\nSTDERR:\n";
        int errReserve = Math.Min(cleanErr.Length, Math.Max(512, budget / 4));
        int outReserve = Math.Max(256, budget - separator.Length - errReserve);

        string outPart = cleanOut.Length <= outReserve
            ? cleanOut
            : cleanOut[..outReserve] + "\n...[stdout truncated]";

        int remainingForErr = Math.Max(errReserve, budget - outPart.Length - separator.Length);
        string errPart = cleanErr.Length <= remainingForErr
            ? cleanErr
            : cleanErr[..remainingForErr] + "\n...[stderr truncated]";

        return outPart + separator + errPart;
    }

    public static (bool Allowed, string? Reason) ValidateRecyclePath(
        string rawPath,
        long maxBytes = MaxRecycleItemBytes,
        int maxDirEntries = MaxRecycleDirectoryEntries)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return (false, "Empty path.");
        }

        string trimmed = rawPath.Trim();
        if (trimmed.StartsWith(@"\\", StringComparison.Ordinal) || trimmed.StartsWith("//", StringComparison.Ordinal))
        {
            return (false, $"Network/UNC paths cannot be safely recycled: {trimmed}");
        }

        string fullPath;
        try
        {
            if (!Path.IsPathRooted(trimmed))
            {
                return (false, $"Path must be absolute: {rawPath}");
            }

            fullPath = Path.GetFullPath(trimmed).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception ex)
        {
            return (false, $"Invalid path '{rawPath}': {ex.Message}");
        }

        if (ContainsBlockedSensitivePath(fullPath))
        {
            return (false, $"Blocked sensitive path: {fullPath}");
        }

        string rootWithSlash = Path.GetPathRoot(fullPath) ?? string.Empty;
        string root = rootWithSlash.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (fullPath.Equals(root, StringComparison.OrdinalIgnoreCase))
        {
            return (false, $"Cannot recycle drive root: {fullPath}");
        }

        // Only allow fixed local drives so Windows never permanently deletes removable/network items.
        try
        {
            var drive = new DriveInfo(rootWithSlash);
            if (drive.DriveType != DriveType.Fixed)
            {
                return (false, $"Cannot safely recycle from non-fixed drive ({drive.DriveType}): {fullPath}");
            }
        }
        catch
        {
            return (false, $"Unable to verify fixed local drive for path: {fullPath}");
        }

        // Exact directories that cannot themselves be recycled (user items inside Desktop/Documents are allowed).
        string[] protectedExactDirs =
        [
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            @"C:\Users"
        ];

        foreach (string exact in protectedExactDirs)
        {
            if (string.IsNullOrWhiteSpace(exact))
            {
                continue;
            }

            string norm = Path.GetFullPath(exact).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (fullPath.Equals(norm, StringComparison.OrdinalIgnoreCase))
            {
                return (false, $"Cannot recycle protected directory: {fullPath}");
            }
        }

        // Entire subtrees that must never be auto-recycled (OS, applications, and AppData/ProgramData state).
        string[] protectedSubtrees =
        [
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData)
        ];

        foreach (string tree in protectedSubtrees)
        {
            if (string.IsNullOrWhiteSpace(tree))
            {
                continue;
            }

            string normTree = Path.GetFullPath(tree).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (fullPath.Equals(normTree, StringComparison.OrdinalIgnoreCase)
                || fullPath.StartsWith(normTree + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                return (false, $"Cannot auto-recycle protected system/AppData path: {fullPath}");
            }
        }

        if (File.Exists(fullPath))
        {
            long len = new FileInfo(fullPath).Length;
            if (len > maxBytes)
            {
                return (false, $"File exceeds safe Recycle Bin size cap ({len / (1024 * 1024)} MB > {maxBytes / (1024 * 1024)} MB): {fullPath}");
            }

            return (true, null);
        }

        if (Directory.Exists(fullPath))
        {
            var (sizeOk, sizeReason) = CheckDirectoryRecycleBudget(fullPath, maxBytes, maxDirEntries);
            return sizeOk ? (true, null) : (false, sizeReason);
        }

        return (false, $"Path does not exist: {fullPath}");
    }

    private static (bool Ok, string? Reason) CheckDirectoryRecycleBudget(string dirPath, long maxBytes, int maxEntries)
    {
        long totalBytes = 0;
        int entryCount = 0;

        try
        {
            foreach (string entry in Directory.EnumerateFileSystemEntries(dirPath, "*", SearchOption.AllDirectories))
            {
                entryCount++;
                if (entryCount > maxEntries)
                {
                    return (false, $"Directory exceeds safe Recycle Bin item cap (> {maxEntries} entries): {dirPath}");
                }

                if (ContainsBlockedSensitivePath(entry))
                {
                    return (false, $"Directory contains blocked sensitive path: {entry}");
                }

                if (File.Exists(entry))
                {
                    totalBytes += new FileInfo(entry).Length;
                    if (totalBytes > maxBytes)
                    {
                        return (false, $"Directory exceeds safe Recycle Bin size cap (> {maxBytes / (1024 * 1024)} MB): {dirPath}");
                    }
                }
            }
        }
        catch (Exception ex)
        {
            return (false, $"Could not inspect directory before recycling: {ex.Message}");
        }

        return (true, null);
    }

    public static RecycleBatchResult RecyclePaths(IReadOnlyList<string> paths)
    {
        var recycled = new List<string>();
        var rejected = new List<string>();
        var failed = new List<string>();

        foreach (string raw in paths)
        {
            var (allowed, reason) = ValidateRecyclePath(raw);
            if (!allowed)
            {
                rejected.Add($"{raw} ({reason})");
                continue;
            }

            string fullPath = Path.GetFullPath(raw.Trim());
            var op = new NativeMethods.SHFILEOPSTRUCT
            {
                hwnd = IntPtr.Zero,
                wFunc = NativeMethods.FO_DELETE,
                pFrom = fullPath + "\0\0", // Double-null terminated per Win32 SHFileOperation spec
                pTo = null,
                // FOF_WANTNUKEWARNING partially overrides FOF_NOCONFIRMATION so Windows refuses to silently nuke
                // an item if the Recycle Bin quota is somehow exceeded despite our pre-checks.
                fFlags = (ushort)(NativeMethods.FOF_ALLOWUNDO
                                | NativeMethods.FOF_WANTNUKEWARNING
                                | NativeMethods.FOF_NOCONFIRMATION
                                | NativeMethods.FOF_SILENT
                                | NativeMethods.FOF_NOERRORUI)
            };

            int rc = NativeMethods.SHFileOperation(ref op);
            if (rc == 0 && !op.fAnyOperationsAborted)
            {
                recycled.Add(fullPath);
            }
            else
            {
                failed.Add($"{fullPath} (SHFileOperation error 0x{rc:X})");
            }
        }

        return new RecycleBatchResult(recycled, rejected, failed);
    }

    /// <summary>
    /// Executes a read-only PowerShell query inside a child process whose wrapper parses the payload
    /// via PowerShell's AST and wraps file/inspection cmdlets in FileSystem-only runtime proxies.
    /// </summary>
    public static async Task<PowerShellExecResult> ExecuteValidatedQueryAsync(
        string command,
        int timeoutSeconds,
        int maxOutputChars,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return new PowerShellExecResult(1, "Query command was empty.", false, RejectedByPolicy: true);
        }

        if (ContainsBlockedSensitivePath(command))
        {
            return new PowerShellExecResult(
                2,
                "POLICY_REJECTED: Query references a protected credential or secret path.",
                false,
                RejectedByPolicy: true);
        }

        string wrapperScript = BuildAstValidatedQueryWrapper();
        var result = await RunPowerShellProcessAsync(
            wrapperScript,
            stdinPayload: command,
            timeoutSeconds,
            maxOutputChars,
            scrubSecretEnv: true,
            ct);

        bool rejected = result.ExitCode == 2 && result.Output.Contains("POLICY_REJECTED:", StringComparison.Ordinal);
        return result with { RejectedByPolicy = rejected };
    }

    /// <summary>
    /// Executes an approved mutating PowerShell command with bounded timeout and separate stdout/stderr budgeting.
    /// </summary>
    public static Task<PowerShellExecResult> ExecuteApprovedMutateAsync(
        string command,
        int timeoutSeconds,
        int maxOutputChars,
        CancellationToken ct)
    {
        return RunPowerShellProcessAsync(
            command,
            stdinPayload: null,
            timeoutSeconds,
            maxOutputChars,
            scrubSecretEnv: false,
            ct);
    }

    public static string BuildAstValidatedQueryWrapper()
    {
        string allowedLiterals = string.Join(
            ", ",
            AllowedQueryCmdlets.Select(c => $"'{c}'"));

        string blockedSegLiterals = string.Join(
            ", ",
            BlockedSensitiveSegments.Select(f => $"'{f.Replace("'", "''")}'"));

        string blockedExtLiterals = string.Join(
            ", ",
            BlockedSensitiveExtensions.Select(f => $"'{f.Replace("'", "''")}'"));

        string blockedFragLiterals = string.Join(
            ", ",
            BlockedSensitivePathFragments.Select(f => $"'{f.Replace("'", "''")}'"));

        return $$"""
            $ErrorActionPreference = 'Stop'
            $payload = [Console]::In.ReadToEnd()
            if ([string]::IsNullOrWhiteSpace($payload)) {
                [Console]::Error.WriteLine('POLICY_REJECTED: Empty query payload.')
                exit 2
            }

            $allowed = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
            foreach ($name in @({{allowedLiterals}})) { [void]$allowed.Add($name) }
            $blockedSegments = @({{blockedSegLiterals}})
            $blockedExtensions = @({{blockedExtLiterals}})
            $blockedFragments = @({{blockedFragLiterals}})

            function Test-SensitiveText([string]$s) {
                if ([string]::IsNullOrWhiteSpace($s)) { return $false }
                $low = $s.Trim().ToLowerInvariant()
                foreach ($frag in $blockedFragments) {
                    if ($low.Contains($frag)) { return $true }
                }
                if ($low.Contains('login data') -or $low.Contains('web data') -or $low.Contains('local state')) { return $true }
                $parts = $low -split '[\\/"''\s;,()]+'
                foreach ($p in $parts) {
                    if ([string]::IsNullOrEmpty($p)) { continue }
                    foreach ($seg in $blockedSegments) {
                        if ($p -eq $seg -or $p.StartsWith("$seg.") -or $p.EndsWith(".$seg")) {
                            return $true
                        }
                    }
                    foreach ($ext in $blockedExtensions) {
                        if ($p.EndsWith($ext)) { return $true }
                    }
                }
                return $false
            }

            $tokens = $null
            $parseErrors = $null
            $ast = [System.Management.Automation.Language.Parser]::ParseInput($payload, [ref]$tokens, [ref]$parseErrors)
            if ($parseErrors -and $parseErrors.Count -gt 0) {
                [Console]::Error.WriteLine("POLICY_REJECTED: Parse error: $($parseErrors[0].Message)")
                exit 2
            }

            $allNodes = $ast.FindAll({ param($n) $true }, $true)
            foreach ($node in $allNodes) {
                if ($node -is [System.Management.Automation.Language.UsingStatementAst]) {
                    [Console]::Error.WriteLine("POLICY_REJECTED: 'using' statements are not allowed in query_powershell.")
                    exit 2
                }
                elseif ($node -is [System.Management.Automation.Language.FunctionDefinitionAst]) {
                    [Console]::Error.WriteLine("POLICY_REJECTED: Function definitions are not allowed in query_powershell.")
                    exit 2
                }
                elseif ($node -is [System.Management.Automation.Language.CommandAst]) {
                    if ($node.InvocationOperator -ne [System.Management.Automation.Language.TokenKind]::Unknown) {
                        [Console]::Error.WriteLine("POLICY_REJECTED: Call/dot-source operator '$($node.InvocationOperator)' is not allowed in query_powershell.")
                        exit 2
                    }
                    $cmdName = $node.GetCommandName()
                    if ([string]::IsNullOrWhiteSpace($cmdName) -or -not $allowed.Contains($cmdName)) {
                        [Console]::Error.WriteLine("POLICY_REJECTED: Command '$cmdName' is not in the read-only allowlist (aliases and external executables are blocked; use full cmdlet names or run_powershell_mutate).")
                        exit 2
                    }

                    $isForEach = $cmdName.Equals('ForEach-Object', [System.StringComparison]::OrdinalIgnoreCase)
                    $elements = $node.CommandElements
                    for ($i = 1; $i -lt $elements.Count; $i++) {
                        $el = $elements[$i]
                        if ($el -is [System.Management.Automation.Language.CommandParameterAst]) {
                            $pName = $el.ParameterName
                            if ($pName -match '^(?i)confirm') {
                                [Console]::Error.WriteLine('POLICY_REJECTED: -Confirm parameter is not allowed in query_powershell.')
                                exit 2
                            }
                            if ($isForEach) {
                                if ($pName -match '^(?i)(membername|argumentlist|parallel|throttlelimit)') {
                                    [Console]::Error.WriteLine("POLICY_REJECTED: ForEach-Object -$pName is not allowed in query_powershell.")
                                    exit 2
                                }
                                if ($pName -match '^(?i)(begin|process|end)') {
                                    $argNode = if ($el.Argument) { $el.Argument } elseif ($i + 1 -lt $elements.Count) { $elements[++$i] } else { $null }
                                    if ($argNode -isnot [System.Management.Automation.Language.ScriptBlockExpressionAst]) {
                                        [Console]::Error.WriteLine('POLICY_REJECTED: ForEach-Object requires script block arguments only.')
                                        exit 2
                                    }
                                }
                            }
                        }
                        elseif ($isForEach -and $el -isnot [System.Management.Automation.Language.ScriptBlockExpressionAst]) {
                            # Reject bare member-name invocations like "ForEach-Object Delete" or "ForEach-Object Kill".
                            [Console]::Error.WriteLine("POLICY_REJECTED: ForEach-Object only accepts script blocks in query_powershell (member invocation '$($el.Extent.Text)' is blocked).")
                            exit 2
                        }
                    }
                }
                elseif ($node -is [System.Management.Automation.Language.AssignmentStatementAst]) {
                    $lhs = $node.Left
                    if ($lhs -is [System.Management.Automation.Language.MemberExpressionAst] -or
                        $lhs -is [System.Management.Automation.Language.IndexExpressionAst] -or
                        $lhs -is [System.Management.Automation.Language.ConvertExpressionAst]) {
                        [Console]::Error.WriteLine("POLICY_REJECTED: Property or index assignment '$($node.Extent.Text)' is not allowed in query_powershell.")
                        exit 2
                    }
                    if ($lhs -is [System.Management.Automation.Language.VariableExpressionAst]) {
                        $lhsVar = $lhs.VariablePath.UserPath
                        if ($lhsVar -match '^(?i)(DesktopPath|PublicDesktopPath|DocumentsPath|DownloadsPath|allowed|blockedSegments|blockedFragments)$') {
                            [Console]::Error.WriteLine("POLICY_REJECTED: Reassigning reserved variable '$lhsVar' is not allowed.")
                            exit 2
                        }
                    }
                }
                elseif ($node -is [System.Management.Automation.Language.InvokeMemberExpressionAst]) {
                    [Console]::Error.WriteLine("POLICY_REJECTED: .NET method invocation '$($node.Extent.Text)' is not allowed in query_powershell.")
                    exit 2
                }
                elseif ($node -is [System.Management.Automation.Language.TypeExpressionAst]) {
                    [Console]::Error.WriteLine("POLICY_REJECTED: Direct .NET type expression '$($node.Extent.Text)' is not allowed in query_powershell.")
                    exit 2
                }
                elseif ($node -is [System.Management.Automation.Language.RedirectionAst]) {
                    [Console]::Error.WriteLine("POLICY_REJECTED: Output redirection '$($node.Extent.Text)' is not allowed in query_powershell.")
                    exit 2
                }
                elseif ($node -is [System.Management.Automation.Language.VariableExpressionAst]) {
                    $vPath = $node.VariablePath.UserPath
                    if ($vPath -match '^(?i)(env:|global:|script:|function:|variable:|alias:|hkcu:|hklm:|cert:|executioncontext|psdefaultparametervalues)') {
                        [Console]::Error.WriteLine("POLICY_REJECTED: Access to variable '$vPath' is not allowed in query_powershell.")
                        exit 2
                    }
                }
                elseif ($node -is [System.Management.Automation.Language.StringConstantExpressionAst]) {
                    if (Test-SensitiveText $node.Value) {
                        [Console]::Error.WriteLine('POLICY_REJECTED: Reading protected credential/secret path is blocked.')
                        exit 2
                    }
                }
                elseif ($node -is [System.Management.Automation.Language.ExpandableStringExpressionAst]) {
                    if (Test-SensitiveText $node.Value) {
                        [Console]::Error.WriteLine('POLICY_REJECTED: Reading protected credential/secret path is blocked.')
                        exit 2
                    }
                }
            }

            # Runtime FileSystem-only path guard helper used by proxy functions below.
            function Assert-SafeFileSystemPath([string]$rawPath) {
                if ([string]::IsNullOrWhiteSpace($rawPath)) { return }
                if ($rawPath -match '^[A-Za-z][A-Za-z0-9_+.-]{1,}:' -and $rawPath -notmatch '^[A-Za-z]:') {
                    # Non-drive provider prefix like Env:, Function:, Variable:, HKLM:, Cert:, Microsoft.PowerShell.Core\FileSystem::
                    [Console]::Error.WriteLine("POLICY_REJECTED: Non-FileSystem provider path '$rawPath' is blocked.")
                    exit 2
                }
                if (Test-SensitiveText $rawPath) {
                    [Console]::Error.WriteLine("POLICY_REJECTED: Access to protected credential/secret path '$rawPath' is blocked.")
                    exit 2
                }
                try {
                    $resolved = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($rawPath)
                    if (Test-SensitiveText $resolved) {
                        [Console]::Error.WriteLine("POLICY_REJECTED: Access to protected credential/secret path '$resolved' is blocked.")
                        exit 2
                    }
                } catch {
                    # Unresolvable wildcards are still checked item-by-item on output.
                }
            }

            function Test-SafeOutputObject($obj) {
                if ($null -eq $obj) { return $true }
                if ($obj -is [System.Management.Automation.PathInfo]) {
                    if ($obj.Provider.Name -ne 'FileSystem') { return $false }
                    return -not (Test-SensitiveText $obj.ProviderPath)
                }
                if ($obj -is [System.IO.FileSystemInfo]) {
                    return -not (Test-SensitiveText $obj.FullName)
                }
                $propPath = $null
                if ($obj.PSObject.Properties['PSProvider'] -and $obj.PSProvider -and $obj.PSProvider.Name -ne 'FileSystem') {
                    return $false
                }
                if ($obj.PSObject.Properties['FullName']) { $propPath = [string]$obj.FullName }
                elseif ($obj.PSObject.Properties['Path']) { $propPath = [string]$obj.Path }
                elseif ($obj.PSObject.Properties['PSPath']) { $propPath = [string]$obj.PSPath }
                if (-not [string]::IsNullOrWhiteSpace($propPath) -and (Test-SensitiveText $propPath)) {
                    return $false
                }
                return $true
            }

            function Assert-SafeParams([hashtable]$boundParams, [object[]]$remainingArgs) {
                foreach ($k in @('Path', 'LiteralPath')) {
                    if ($boundParams.ContainsKey($k)) {
                        foreach ($v in @($boundParams[$k])) { Assert-SafeFileSystemPath ([string]$v) }
                    }
                }
                foreach ($a in @($remainingArgs)) {
                    if ($a -is [string] -and -not $a.StartsWith('-')) { Assert-SafeFileSystemPath $a }
                }
            }

            # Expands wildcards via module-qualified Resolve-Path and validates every concrete FileSystem target
            # before delegating with -LiteralPath, closing wildcard bypasses like '.s*\id_*'.
            function Resolve-SafeLiteralPaths([string[]]$rawPaths, [bool]$isLiteral) {
                $safe = New-Object System.Collections.Generic.List[string]
                foreach ($raw in $rawPaths) {
                    Assert-SafeFileSystemPath $raw
                    if ($isLiteral) {
                        $resolved = Microsoft.PowerShell.Management\Resolve-Path -LiteralPath $raw -ErrorAction Stop
                    } else {
                        $resolved = Microsoft.PowerShell.Management\Resolve-Path -Path $raw -ErrorAction Stop
                    }
                    foreach ($pi in $resolved) {
                        if ($pi.Provider.Name -ne 'FileSystem') {
                            [Console]::Error.WriteLine("POLICY_REJECTED: Non-FileSystem provider '$($pi.Provider.Name)' is blocked.")
                            exit 2
                        }
                        if (Test-SensitiveText $pi.ProviderPath) {
                            [Console]::Error.WriteLine("POLICY_REJECTED: Wildcard/path resolved to protected credential/secret path '$($pi.ProviderPath)'.")
                            exit 2
                        }
                        [void]$safe.Add($pi.ProviderPath)
                    }
                }
                return $safe.ToArray()
            }

            # Runtime proxy cmdlets bind standard named parameters, expand wildcards safely, and splat @PSBoundParameters
            # while enforcing FileSystem-only provider and filtering sensitive paths on both input & output.
            function Get-ChildItem {
                [CmdletBinding(DefaultParameterSetName='Items')]
                param(
                    [Parameter(ParameterSetName='Items', Position=0, ValueFromPipeline=$true, ValueFromPipelineByPropertyName=$true)][string[]]$Path,
                    [Parameter(ParameterSetName='LiteralItems', Mandatory=$true, ValueFromPipelineByPropertyName=$true)][Alias('PSPath')][string[]]$LiteralPath,
                    [Parameter(Position=1)][string]$Filter,
                    [string[]]$Include,
                    [string[]]$Exclude,
                    [switch]$Recurse,
                    [uint32]$Depth,
                    [switch]$Force,
                    [switch]$Name,
                    [switch]$File,
                    [switch]$Directory
                )
                process {
                    $params = @{}
                    foreach ($kv in $PSBoundParameters.GetEnumerator()) { $params[$kv.Key] = $kv.Value }
                    if ($Path) {
                        $safePaths = Resolve-SafeLiteralPaths $Path $false
                        $params.Remove('Path')
                        $params['LiteralPath'] = $safePaths
                    } elseif ($LiteralPath) {
                        $safePaths = Resolve-SafeLiteralPaths $LiteralPath $true
                        $params['LiteralPath'] = $safePaths
                    }
                    $items = Microsoft.PowerShell.Management\Get-ChildItem @params
                    foreach ($item in $items) {
                        if ($item -is [string]) {
                            if (-not (Test-SensitiveText $item)) { $item }
                        } elseif (Test-SafeOutputObject $item) {
                            $item
                        }
                    }
                }
            }

            function Get-Item {
                [CmdletBinding(DefaultParameterSetName='Path')]
                param(
                    [Parameter(ParameterSetName='Path', Position=0, Mandatory=$true, ValueFromPipeline=$true, ValueFromPipelineByPropertyName=$true)][string[]]$Path,
                    [Parameter(ParameterSetName='LiteralPath', Mandatory=$true, ValueFromPipelineByPropertyName=$true)][Alias('PSPath')][string[]]$LiteralPath,
                    [string]$Filter,
                    [string[]]$Include,
                    [string[]]$Exclude,
                    [switch]$Force
                )
                process {
                    $params = @{}
                    foreach ($kv in $PSBoundParameters.GetEnumerator()) { $params[$kv.Key] = $kv.Value }
                    if ($Path) {
                        $safePaths = Resolve-SafeLiteralPaths $Path $false
                        $params.Remove('Path')
                        $params['LiteralPath'] = $safePaths
                    } elseif ($LiteralPath) {
                        $safePaths = Resolve-SafeLiteralPaths $LiteralPath $true
                        $params['LiteralPath'] = $safePaths
                    }
                    $items = Microsoft.PowerShell.Management\Get-Item @params
                    foreach ($item in $items) {
                        if (Test-SafeOutputObject $item) { $item }
                    }
                }
            }

            function Get-ItemProperty {
                [CmdletBinding(DefaultParameterSetName='Path')]
                param(
                    [Parameter(ParameterSetName='Path', Position=0, Mandatory=$true, ValueFromPipeline=$true, ValueFromPipelineByPropertyName=$true)][string[]]$Path,
                    [Parameter(ParameterSetName='LiteralPath', Mandatory=$true, ValueFromPipelineByPropertyName=$true)][Alias('PSPath')][string[]]$LiteralPath,
                    [Parameter(Position=1)][string[]]$Name,
                    [string]$Filter,
                    [string[]]$Include,
                    [string[]]$Exclude
                )
                process {
                    $params = @{}
                    foreach ($kv in $PSBoundParameters.GetEnumerator()) { $params[$kv.Key] = $kv.Value }
                    if ($Path) {
                        $safePaths = Resolve-SafeLiteralPaths $Path $false
                        $params.Remove('Path')
                        $params['LiteralPath'] = $safePaths
                    } elseif ($LiteralPath) {
                        $safePaths = Resolve-SafeLiteralPaths $LiteralPath $true
                        $params['LiteralPath'] = $safePaths
                    }
                    $items = Microsoft.PowerShell.Management\Get-ItemProperty @params
                    foreach ($item in $items) {
                        if (Test-SafeOutputObject $item) { $item }
                    }
                }
            }

            function Get-Content {
                [CmdletBinding(DefaultParameterSetName='Path')]
                param(
                    [Parameter(ParameterSetName='Path', Position=0, Mandatory=$true, ValueFromPipelineByPropertyName=$true)][string[]]$Path,
                    [Parameter(ParameterSetName='LiteralPath', Mandatory=$true, ValueFromPipelineByPropertyName=$true)][Alias('PSPath')][string[]]$LiteralPath,
                    [long]$TotalCount = -1,
                    [int]$Tail = -1,
                    [switch]$Raw,
                    [string]$Encoding
                )
                process {
                    $params = @{}
                    foreach ($kv in $PSBoundParameters.GetEnumerator()) { $params[$kv.Key] = $kv.Value }
                    if ($Path) {
                        $safePaths = Resolve-SafeLiteralPaths $Path $false
                        $params.Remove('Path')
                        $params['LiteralPath'] = $safePaths
                    } elseif ($LiteralPath) {
                        $safePaths = Resolve-SafeLiteralPaths $LiteralPath $true
                        $params['LiteralPath'] = $safePaths
                    }
                    Microsoft.PowerShell.Management\Get-Content @params
                }
            }

            function Select-String {
                [CmdletBinding(DefaultParameterSetName='File')]
                param(
                    [Parameter(Mandatory=$true, Position=0)][string[]]$Pattern,
                    [Parameter(ParameterSetName='File', Position=1, ValueFromPipelineByPropertyName=$true)][string[]]$Path,
                    [Parameter(ParameterSetName='LiteralFile', Mandatory=$true, ValueFromPipelineByPropertyName=$true)][Alias('PSPath')][string[]]$LiteralPath,
                    [Parameter(ParameterSetName='Object', ValueFromPipeline=$true)][psobject]$InputObject,
                    [switch]$SimpleMatch,
                    [switch]$CaseSensitive,
                    [switch]$Quiet,
                    [switch]$AllMatches,
                    [int[]]$Context
                )
                process {
                    $params = @{}
                    foreach ($kv in $PSBoundParameters.GetEnumerator()) { $params[$kv.Key] = $kv.Value }
                    if ($Path) {
                        $safePaths = Resolve-SafeLiteralPaths $Path $false
                        $params.Remove('Path')
                        $params['LiteralPath'] = $safePaths
                    } elseif ($LiteralPath) {
                        $safePaths = Resolve-SafeLiteralPaths $LiteralPath $true
                        $params['LiteralPath'] = $safePaths
                    }
                    if ($params.ContainsKey('InputObject') -and -not (Test-SafeOutputObject $InputObject)) { return }
                    $matchesOut = Microsoft.PowerShell.Utility\Select-String @params
                    foreach ($m in $matchesOut) {
                        if (Test-SafeOutputObject $m) { $m }
                    }
                }
            }

            function Resolve-Path {
                [CmdletBinding(DefaultParameterSetName='Path')]
                param(
                    [Parameter(ParameterSetName='Path', Position=0, Mandatory=$true, ValueFromPipeline=$true, ValueFromPipelineByPropertyName=$true)][string[]]$Path,
                    [Parameter(ParameterSetName='LiteralPath', Mandatory=$true, ValueFromPipelineByPropertyName=$true)][Alias('PSPath')][string[]]$LiteralPath,
                    [switch]$Relative
                )
                process {
                    if ($Path) { [void](Resolve-SafeLiteralPaths $Path $false) }
                    if ($LiteralPath) { [void](Resolve-SafeLiteralPaths $LiteralPath $true) }
                    $items = Microsoft.PowerShell.Management\Resolve-Path @PSBoundParameters
                    foreach ($item in $items) {
                        if (Test-SafeOutputObject $item) { $item }
                    }
                }
            }

            # Provide safe pre-bound convenience paths and read-only shortcut inspection helpers.
            $DesktopPath = [Environment]::GetFolderPath('Desktop')
            $PublicDesktopPath = [Environment]::GetFolderPath('CommonDesktopDirectory')
            $DocumentsPath = [Environment]::GetFolderPath('MyDocuments')
            $DownloadsPath = Join-Path ([Environment]::GetFolderPath('UserProfile')) 'Downloads'

            function Get-ShortcutInfo {
                param([Parameter(Mandatory=$true, ValueFromPipeline=$true, ValueFromPipelineByPropertyName=$true)][Alias('FullName')][string]$Path)
                begin { $ws = New-Object -ComObject WScript.Shell }
                process {
                    Assert-SafeFileSystemPath $Path
                    if (-not (Test-Path -LiteralPath $Path)) { return }
                    $ext = [System.IO.Path]::GetExtension($Path).ToLowerInvariant()
                    $target = ''
                    $exists = $null
                    if ($ext -eq '.lnk') {
                        try {
                            $sc = $ws.CreateShortcut($Path)
                            $target = [string]$sc.TargetPath
                            if (-not [string]::IsNullOrWhiteSpace($target)) {
                                $exists = Test-Path -LiteralPath $target
                            }
                        } catch { $target = '<error>' }
                    } elseif ($ext -eq '.url') {
                        try {
                            $line = Microsoft.PowerShell.Utility\Select-String -LiteralPath $Path -Pattern '^URL=(.+)$' | Select-Object -First 1
                            if ($line) { $target = $line.Matches[0].Groups[1].Value.Trim() }
                        } catch { $target = '<error>' }
                    }
                    [PSCustomObject]@{
                        Name = [System.IO.Path]::GetFileName($Path)
                        FullName = $Path
                        Extension = $ext
                        Target = $target
                        TargetExists = $exists
                    }
                }
            }

            function Get-DesktopShortcuts {
                $dirs = @($DesktopPath, $PublicDesktopPath) | Where-Object { -not [string]::IsNullOrWhiteSpace($_) -and (Test-Path -LiteralPath $_) }
                foreach ($d in $dirs) {
                    Microsoft.PowerShell.Management\Get-ChildItem -LiteralPath $d -File -ErrorAction SilentlyContinue |
                        Where-Object { $_.Extension -in @('.lnk', '.url') } |
                        ForEach-Object { Get-ShortcutInfo -Path $_.FullName }
                }
            }

            $sb = [scriptblock]::Create($payload)
            & $sb
            """;
    }

    private static async Task<PowerShellExecResult> RunPowerShellProcessAsync(
        string script,
        string? stdinPayload,
        int timeoutSeconds,
        int maxOutputChars,
        bool scrubSecretEnv,
        CancellationToken ct)
    {
        int readCap = Math.Max(4000, maxOutputChars * 2);
        string? tempScriptPath = null;
        string arguments;

        // Avoid Windows CreateProcess's 32,767-char command-line limit for the AST+proxy wrapper or large scripts.
        if (script.Length > 4000)
        {
            tempScriptPath = Path.Combine(Path.GetTempPath(), $"navigator_ps_{Guid.NewGuid():N}.ps1");
            await File.WriteAllTextAsync(tempScriptPath, script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), ct);
            arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{tempScriptPath}\"";
        }
        else
        {
            string encodedCommand = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
            arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand {encodedCommand}";
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = stdinPayload is not null,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };

            if (scrubSecretEnv)
            {
                // Strip API keys, tokens, secrets, and passwords so Get-Process StartInfo.EnvironmentVariables cannot leak them.
                var keysToRemove = psi.Environment.Keys
                    .Where(k => k.Contains("KEY", StringComparison.OrdinalIgnoreCase)
                             || k.Contains("TOKEN", StringComparison.OrdinalIgnoreCase)
                             || k.Contains("SECRET", StringComparison.OrdinalIgnoreCase)
                             || k.Contains("PASSWORD", StringComparison.OrdinalIgnoreCase)
                             || k.Contains("PASSWD", StringComparison.OrdinalIgnoreCase)
                             || k.Contains("CREDENTIAL", StringComparison.OrdinalIgnoreCase))
                    .ToList();
                foreach (string k in keysToRemove)
                {
                    psi.Environment.Remove(k);
                }
            }

            using var process = new Process { StartInfo = psi };
            var stdout = new StringBuilder();
            var stderr = new StringBuilder();

            process.OutputDataReceived += (_, e) =>
            {
                if (e.Data is not null && stdout.Length < readCap)
                {
                    stdout.AppendLine(e.Data);
                }
            };
            process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is not null && stderr.Length < readCap)
                {
                    stderr.AppendLine(e.Data);
                }
            };

            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            if (stdinPayload is not null)
            {
                await process.StandardInput.WriteAsync(stdinPayload);
                await process.StandardInput.FlushAsync();
                process.StandardInput.Close();
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 3, 60)));

            bool timedOut = false;
            try
            {
                await process.WaitForExitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                timedOut = true;
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch
                {
                    // Ignore kill errors if process already exited.
                }
            }
            catch (OperationCanceledException)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch
                {
                    // Ignore kill errors on user cancellation.
                }

                throw;
            }

            string formatted = FormatStdoutAndStderr(stdout.ToString(), stderr.ToString(), maxOutputChars);
            int exitCode = timedOut ? -1 : process.ExitCode;
            return new PowerShellExecResult(exitCode, formatted, timedOut);
        }
        finally
        {
            if (tempScriptPath is not null)
            {
                try
                {
                    if (File.Exists(tempScriptPath))
                    {
                        File.Delete(tempScriptPath);
                    }
                }
                catch
                {
                    // Ignore temp script cleanup errors.
                }
            }
        }
    }
}
