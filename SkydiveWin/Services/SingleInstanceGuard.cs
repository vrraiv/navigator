namespace SkydiveWin.Services;

/// <summary>
/// Ensures only one interactive Navigator process runs per Windows user session so the daily spend limit
/// and usage-ledger run locks cannot be split across two instances. A second launch signals the running
/// instance to show/restore itself and exits cleanly.
/// </summary>
public sealed class SingleInstanceGuard : IDisposable
{
    public const string DefaultMutexName = @"Local\Navigator_SingleInstance_v1";
    public const string DefaultActivateEventName = @"Local\Navigator_Activate_v1";

    private readonly Mutex _mutex;
    private readonly EventWaitHandle? _activateEvent;
    private readonly CancellationTokenSource? _listenCts;
    private bool _disposed;

    public bool IsPrimaryInstance { get; }

    private SingleInstanceGuard(Mutex mutex, bool isPrimary, EventWaitHandle? activateEvent, CancellationTokenSource? listenCts)
    {
        _mutex = mutex;
        IsPrimaryInstance = isPrimary;
        _activateEvent = activateEvent;
        _listenCts = listenCts;
    }

    public static SingleInstanceGuard TryAcquire(
        string mutexName = DefaultMutexName,
        string activateEventName = DefaultActivateEventName,
        Action? onSecondInstanceSignaled = null)
    {
        var mutex = new Mutex(initiallyOwned: true, name: mutexName, out bool createdNew);
        if (!createdNew)
        {
            // Try once more in case a previous process crashed leaving an abandoned mutex.
            try
            {
                if (mutex.WaitOne(0, exitContext: false))
                {
                    createdNew = true;
                }
            }
            catch (AbandonedMutexException)
            {
                createdNew = true;
            }
        }

        if (!createdNew)
        {
            SignalExistingInstance(activateEventName);
            return new SingleInstanceGuard(mutex, isPrimary: false, activateEvent: null, listenCts: null);
        }

        EventWaitHandle? evt = null;
        CancellationTokenSource? cts = null;
        if (onSecondInstanceSignaled is not null)
        {
            evt = new EventWaitHandle(initialState: false, EventResetMode.AutoReset, name: activateEventName);
            cts = new CancellationTokenSource();
            StartActivationListener(evt, onSecondInstanceSignaled, cts.Token);
        }

        return new SingleInstanceGuard(mutex, isPrimary: true, activateEvent: evt, listenCts: cts);
    }

    public static bool SignalExistingInstance(string activateEventName = DefaultActivateEventName)
    {
        try
        {
            using var existing = EventWaitHandle.OpenExisting(activateEventName);
            return existing.Set();
        }
        catch
        {
            return false;
        }
    }

    private static void StartActivationListener(EventWaitHandle activateEvent, Action onSignaled, CancellationToken ct)
    {
        _ = Task.Run(() =>
        {
            WaitHandle[] handles = [activateEvent, ct.WaitHandle];
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    int idx = WaitHandle.WaitAny(handles);
                    if (idx != 0 || ct.IsCancellationRequested)
                    {
                        break;
                    }

                    try
                    {
                        onSignaled();
                    }
                    catch
                    {
                        // Never crash background listener if UI activation throws.
                    }
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch
                {
                    break;
                }
            }
        }, CancellationToken.None);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            _listenCts?.Cancel();
        }
        catch
        {
            // Ignore shutdown races.
        }

        try
        {
            _activateEvent?.Dispose();
        }
        catch
        {
            // Ignore.
        }

        try
        {
            _listenCts?.Dispose();
        }
        catch
        {
            // Ignore.
        }

        if (IsPrimaryInstance)
        {
            try
            {
                _mutex.ReleaseMutex();
            }
            catch
            {
                // Ignore if already released on another thread.
            }
        }

        _mutex.Dispose();
    }
}
