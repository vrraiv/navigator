namespace SkydiveWin.Services;

/// <summary>
/// Names the apps through which typed text can leave this PC: browsers, and mail or chat apps. After a task has read
/// local files with query_powershell, typing into one of these asks the user first.
/// </summary>
public static class EgressPolicy
{
    public static bool IsEgressSink(string? processName, out string description)
    {
        string process = CommandSurfacePolicy.NormalizeProcessName(processName);
        if (SendGuardPolicy.IsBrowserProcess(process))
        {
            description = $"a browser ({process})";
            return true;
        }

        if (SendGuardPolicy.IsNativeMessagingProcess(process))
        {
            description = $"a mail or chat app ({process})";
            return true;
        }

        description = string.Empty;
        return false;
    }
}
