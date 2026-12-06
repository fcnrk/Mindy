using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Mindy.Cli.Logging;
using Mindy.Cli.Rendering;
using Mindy.Core.Protocol;
using Mindy.Core.Session;

namespace Mindy.Cli;

/// <summary>
/// The <c>mindy&gt;</c> loop (README "Interactive session"): one command at a time over one <see cref="StationSession"/>. Ctrl+C goes to the
/// command in flight (via <see cref="CtrlCSignal"/>), otherwise it ends the shell. Always stops the session on exit.
/// </summary>
public sealed class InteractiveShell(StationSession session, HumanRenderer renderer, TextReader stdin, TextWriter stdout,
                                     TextWriter stderr, CtrlCSignal signal, ILogger? logger = null)
{
    private readonly ILogger _logger = logger ?? NullLogger.Instance;

    private const string Help = """
        commands:
          ping                 send PING, wait for PONG
          metric <name>        read a metric: temperature, battery, uptime, resets
          status               session counters and reply times
          connect              open the session again after it was lost
          help                 this list
          quit | exit          leave (Ctrl+C when idle also leaves)
        """;

    private static readonly HashSet<string> KnownVerbs = ["ping", "metric", "status", "connect", "help", "quit", "exit"];

    private readonly Lock _gate = new();
    private bool _inFlight;
    private string? _deferredNotice; // a session lost during a command prints after its result

    public async Task<int> RunAsync()
    {
        session.SessionLost += OnSessionLost;
        try
        {
            await ConnectAsync(startup: true);
            while (!signal.ShutdownToken.IsCancellationRequested)
            {
                stdout.Write("mindy> ");
                string? line;
                try
                {
                    // Console reads cannot be cancelled: an idle Ctrl+C abandons the read instead.
                    line = await Task.Run(stdin.ReadLine).WaitAsync(signal.ShutdownToken);
                }
                catch (OperationCanceledException)
                {
                    stdout.WriteLine();
                    break;
                }
                if (line is null) break; // EOF
                var words = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (words.Length == 0) continue;
                var verb = words[0].ToLowerInvariant();
                CliLog.ShellInput(_logger, KnownVerbs.Contains(verb) ? verb : "unknown"); // never typed text
                switch (verb)
                {
                    case "quit" or "exit": return 0;
                    case "ping": await SendAsync(new SatelliteCommand.Ping()); break;
                    case "metric" when words.Length < 2: stdout.WriteLine("usage: metric <temperature|battery|uptime|resets>"); break;
                    case "metric" when Metrics.TryParse(words[1], out var info): await SendAsync(new SatelliteCommand.GetMetric(info.Id)); break;
                    case "metric": stdout.WriteLine(renderer.Render(CliApp.UnknownMetric(words[1]))); break;
                    case "status": stdout.WriteLine(renderer.RenderStatus(session.GetStats(), session.State)); break;
                    case "connect": await ConnectAsync(startup: false); break;
                    case "help": stdout.WriteLine(Help); break;
                    default: stdout.WriteLine($"unknown command '{words[0]}' — type 'help'"); break;
                }
            }
            return 0;
        }
        finally
        {
            session.SessionLost -= OnSessionLost;
            await session.StopAsync();
        }
    }

    private async Task ConnectAsync(bool startup)
    {
        try
        {
            if (await session.ConnectAsync(signal.ShutdownToken)) stdout.WriteLine($"connected (session {session.SessionId})");
            else if (!startup) stdout.WriteLine("already connected");
        }
        catch (StationConnectException e)
        {
            stdout.WriteLine(renderer.RenderConnectFailure(e));
            stdout.WriteLine("  type 'connect' to retry");
        }
        catch (OperationCanceledException)
        {
            // Ctrl+C while connecting: the loop sees the shutdown token and exits.
        }
    }

    private async Task SendAsync(SatelliteCommand command)
    {
        lock (_gate) _inFlight = true;
        try
        {
            CommandResult result;
            var ct = signal.BeginCommand();
            try
            {
                result = await session.SendAsync(command, ct);
            }
            finally
            {
                signal.EndCommand();
            }
            stdout.WriteLine(renderer.Render(result));
        }
        finally
        {
            string? notice;
            lock (_gate)
            {
                _inFlight = false;
                notice = _deferredNotice;
                _deferredNotice = null;
            }
            if (notice is not null) stderr.WriteLine(notice);
        }
    }

    /// <summary>Raised on a reader thread (or the sending thread when a write fails); idle losses print at once.</summary>
    private void OnSessionLost(SessionLostInfo info)
    {
        var notice = $"session lost: {info.Role.ToString().ToLowerInvariant()} channel {info.Cause} — type 'connect'";
        lock (_gate)
        {
            if (_inFlight)
            {
                _deferredNotice = notice;
                return;
            }
        }
        stderr.WriteLine(notice);
    }
}
