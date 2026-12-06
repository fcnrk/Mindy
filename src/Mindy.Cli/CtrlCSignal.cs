namespace Mindy.Cli;

/// <summary>Routes Ctrl+C: to the command in flight if there is one, otherwise to shutdown.</summary>
public sealed class CtrlCSignal
{
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _shutdown = new();
    private CancellationTokenSource? _command;

    public CancellationToken ShutdownToken => _shutdown.Token;

    /// <summary>A token for the next command, linked to shutdown: cancelled by a Ctrl+C while it runs, or once shutdown was signalled.</summary>
    public CancellationToken BeginCommand()
    {
        lock (_gate)
        {
            _command = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
            return _command.Token;
        }
    }

    public void EndCommand()
    {
        CancellationTokenSource? ended;
        lock (_gate)
        {
            ended = _command;
            _command = null;
        }
        ended?.Dispose(); // unlinks it from shutdown, so a long interactive session does not accumulate registrations
    }

    public void Signal()
    {
        CancellationTokenSource target;
        lock (_gate) target = _command ?? _shutdown;
        try
        {
            target.Cancel(); // outside the lock: cancellation callbacks run inline
        }
        catch (ObjectDisposedException)
        {
            // The command ended between the lookup and the cancel; nothing is left to interrupt.
        }
    }
}
