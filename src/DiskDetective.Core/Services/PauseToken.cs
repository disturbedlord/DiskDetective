namespace DiskDetective.Core.Services;

public sealed class PauseToken : IDisposable
{
    private readonly ManualResetEventSlim _unpausedEvent = new(initialState: true);
    private bool _disposed;

    public bool IsPaused => !_unpausedEvent.IsSet;

    public event EventHandler<bool>? PauseStateChanged;

    public void Pause()
    {
        if (_disposed || !_unpausedEvent.IsSet)
        {
            return;
        }

        _unpausedEvent.Reset();
        PauseStateChanged?.Invoke(this, true);
    }

    public void Resume()
    {
        if (_disposed || _unpausedEvent.IsSet)
        {
            return;
        }

        _unpausedEvent.Set();
        PauseStateChanged?.Invoke(this, false);
    }

    public void WaitIfPaused(CancellationToken ct)
    {
        if (!_unpausedEvent.IsSet)
        {
            _unpausedEvent.Wait(ct);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _unpausedEvent.Set();
        _unpausedEvent.Dispose();
    }
}
