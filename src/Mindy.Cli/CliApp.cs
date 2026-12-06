using System.CommandLine;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Console;
using Mindy.Cli.Rendering;
using Mindy.Core.Protocol;
using Mindy.Core.Session;
using Mindy.Core.Transport;

namespace Mindy.Cli;

/// <summary>Command line surface (design §6.1). Talks to the station only through <see cref="StationSession"/>.</summary>
public static class CliApp
{
    public static async Task<int> RunAsync(string[] args, TextReader stdin, TextWriter stdout, TextWriter stderr, CtrlCSignal signal, bool color)
    {
        var d = new StationOptions();
        var host = Opt("--host", "Ground station host", d.Host);
        var commandPort = Opt("--command-port", "Command channel TCP port", d.CommandPort);
        var ackPort = Opt("--ack-port", "ACK channel TCP port", d.AckPort);
        var responsePort = Opt("--response-port", "Response channel TCP port", d.ResponsePort);
        var connectMs = Opt("--connect-timeout-ms", "Budget for opening all three channels (ms)", Ms(d.ConnectTimeout));
        var writeMs = Opt("--write-timeout-ms", "Budget for writing one command frame (ms)", Ms(d.WriteTimeout));
        var ackMs = Opt("--ack-timeout-ms", "Wait for the station ACK after the write (ms)", Ms(d.AckTimeout));
        var responseMs = Opt("--response-timeout-ms", "Wait for the satellite reply after the write (ms)", Ms(d.ResponseTimeout));
        var shutdownMs = Opt("--shutdown-timeout-ms", "Wait for the channels to close on exit (ms)", Ms(d.ShutdownTimeout));
        var json = Opt("--json", "Print the result as one JSON object", false);
        var verbose = Opt("--verbose", "Write structured log events as JSON lines on stderr", false);

        var metricName = new Argument<string>("name") { Description = "Metric: temperature, battery, uptime, resets" };
        var ping = new Command("ping", "Send PING to the satellite and wait for PONG");
        var metric = new Command("metric", "Read one satellite metric") { metricName };
        var root = new RootCommand("Satellite ground station client. Without a command, starts an interactive session.")
        {
            host, commandPort, ackPort, responsePort, connectMs, writeMs, ackMs, responseMs, shutdownMs, json, verbose, ping, metric,
        };

        root.SetAction(async (pr, _) =>
        {
            if (Options(pr) is not { } options) return ExitCodes.Usage;
            using var loggers = Loggers(pr);
            await using var session = NewSession(options, loggers);
            return await new InteractiveShell(session, new HumanRenderer(color, options), stdin, stdout, stderr, signal).RunAsync();
        });
        ping.SetAction((pr, _) => OneShotAsync(pr, null));
        metric.SetAction((pr, _) => OneShotAsync(pr, pr.GetValue(metricName)));

        var parsed = root.Parse(args);
        if (parsed.Errors.Count > 0)
        {
            foreach (var e in parsed.Errors) stderr.WriteLine(e.Message);
            return ExitCodes.Usage;
        }
        try
        {
            return await parsed.InvokeAsync(new InvocationConfiguration
            {
                Output = stdout, Error = stderr, ProcessTerminationTimeout = null, EnableDefaultExceptionHandler = false,
            });
        }
        catch (Exception e)
        {
            stderr.WriteLine($"internal error: {e.Message}");
            return ExitCodes.Internal;
        }

        StationOptions? Options(ParseResult pr)
        {
            var options = new StationOptions
            {
                Host = pr.GetValue(host)!,
                CommandPort = pr.GetValue(commandPort),
                AckPort = pr.GetValue(ackPort),
                ResponsePort = pr.GetValue(responsePort),
                ConnectTimeout = TimeSpan.FromMilliseconds(pr.GetValue(connectMs)),
                WriteTimeout = TimeSpan.FromMilliseconds(pr.GetValue(writeMs)),
                AckTimeout = TimeSpan.FromMilliseconds(pr.GetValue(ackMs)),
                ResponseTimeout = TimeSpan.FromMilliseconds(pr.GetValue(responseMs)),
                ShutdownTimeout = TimeSpan.FromMilliseconds(pr.GetValue(shutdownMs)),
            };
            var errors = options.Validate();
            foreach (var e in errors) stderr.WriteLine(e);
            return errors.Count == 0 ? options : null;
        }

        ILoggerFactory Loggers(ParseResult pr) => pr.GetValue(verbose) ? JsonStderrLoggers() : NullLoggerFactory.Instance;

        async Task<int> OneShotAsync(ParseResult pr, string? metricText)
        {
            if (Options(pr) is not { } options) return ExitCodes.Usage;

            var asJson = pr.GetValue(json);
            var human = new HumanRenderer(color, options);
            void Print(CommandResult r) => stdout.WriteLine(asJson ? JsonRenderer.Render(r, metricText) : human.Render(r));

            SatelliteCommand command;
            if (metricText is null) command = new SatelliteCommand.Ping();
            else if (Metrics.TryParse(metricText, out var info)) command = new SatelliteCommand.GetMetric(info.Id);
            else
            {
                Print(UnknownMetric(metricText));
                return ExitCodes.Usage;
            }

            using var loggers = Loggers(pr);
            await using var session = NewSession(options, loggers);
            try
            {
                await session.ConnectAsync(signal.ShutdownToken);
            }
            catch (StationConnectException e)
            {
                stdout.WriteLine(asJson ? JsonRenderer.RenderConnectFailure(e) : human.RenderConnectFailure(e));
                return ExitCodes.Connection;
            }
            catch (OperationCanceledException)
            {
                Print(new CommandResult(Outcome.NotSent, command) { NotSentReason = NotSentReason.Cancelled });
                return ExitCodes.Interrupted;
            }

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
            Print(result);
            return ExitCode(result);
        }
    }

    /// <summary>ARC-003: a metric name the client cannot resolve is rejected locally; nothing is sent.</summary>
    internal static CommandResult UnknownMetric(string text) => new(Outcome.NotSent, new SatelliteCommand.GetMetric(default))
    {
        NotSentReason = NotSentReason.InvalidCommand,
        Detail = $"unknown metric '{text}' (use {string.Join(", ", Metrics.All.Select(m => m.CliName))})",
    };

    // Declare after the logger factory so the session is disposed (StopAsync) first and shutdown events are flushed too.
    private static StationSession NewSession(StationOptions options, ILoggerFactory loggers) => new(options,
        new TcpStationConnector(options), TimeProvider.System, loggers.CreateLogger<StationSession>(), IdAllocator.CreateRandom());

    private static int ExitCode(CommandResult r) => r.Outcome switch
    {
        Outcome.Success => ExitCodes.Success,
        Outcome.SatelliteError => ExitCodes.SatelliteError,
        Outcome.OutcomeUnknown => r.UnknownCause == UnknownCause.Cancelled ? ExitCodes.Interrupted : ExitCodes.Unknown,
        Outcome.NotSent => r.NotSentReason switch
        {
            NotSentReason.InvalidCommand => ExitCodes.Usage,
            NotSentReason.Cancelled => ExitCodes.Interrupted,
            _ => ExitCodes.Connection, // NotConnected: session lost before the write
        },
        _ => ExitCodes.Internal, // Busy: impossible with one command per process
    };

    private static ILoggerFactory JsonStderrLoggers() => LoggerFactory.Create(b => b
        .AddJsonConsole(o =>
        {
            o.UseUtcTimestamp = true;
            o.TimestampFormat = "O";
        })
        .AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace)
        .SetMinimumLevel(LogLevel.Trace));

    private static Option<T> Opt<T>(string name, string description, T defaultValue) => new(name)
    {
        Description = description,
        DefaultValueFactory = _ => defaultValue,
        Recursive = true,
    };

    private static int Ms(TimeSpan t) => (int)t.TotalMilliseconds;
}
