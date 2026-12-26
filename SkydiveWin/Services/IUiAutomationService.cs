namespace SkydiveWin.Services;

public interface IUiAutomationService
{
    Task<ForegroundUiContext> ExtractForegroundContextAsync(
        ScreenScaleMap scaleMap,
        IntPtr preferredFallbackWindow,
        CancellationToken cancellationToken);
}
