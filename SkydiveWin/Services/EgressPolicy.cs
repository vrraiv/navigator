namespace SkydiveWin.Services;

/// <summary>
/// Names the apps through which typed text can leave this PC: browsers, and mail or chat apps. After a task has read
/// local files with query_powershell, typing into one of these asks the user first.
/// </summary>
public static class EgressPolicy
{
    /// <param name="appName">The app as the user would name it, such as "Chrome" or "Slack".</param>
    public static bool IsEgressSink(string? processName, out string appName)
    {
        string process = CommandSurfacePolicy.NormalizeProcessName(processName);
        if (SendGuardPolicy.IsBrowserProcess(process) || SendGuardPolicy.IsNativeMessagingProcess(process))
        {
            appName = UserFacingFormatter.FormatAppName(process);
            return true;
        }

        appName = string.Empty;
        return false;
    }
}
