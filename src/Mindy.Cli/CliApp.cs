using System.CommandLine;
using System.Reflection;
using Microsoft.Extensions.Logging;
using Mindy.Cli.Logging;
using Mindy.Cli.Rendering;
using Mindy.Core.Protocol;
using Mindy.Core.Session;
using Mindy.Core.Transport;

namespace Mindy.Cli;

/// <summary>Command line surface (README "Run the client"). Talks to the station only through <see cref="StationSession"/>.</summary>
public static class CliApp
{
    /// <param name="environment">Source of MINDY_* variables; null reads the process environment.</param>
    public static async Task<int> RunAsync(string[] args, TextReader stdin, TextWriter stdout, TextWriter stderr, CtrlCSignal signal, bool color,
                                           IReadOnlyDictionary<string, string>? environment = null)
    {
        // Every option falls back to MINDY_<FLAG> (e.g. --ack-port → MINDY_ACK_PORT); a flag on the command line wins.
        var envErrors = new List<string>();
        Option<T> Opt<T>(string name, string description, T defaultValue)
        {
            var variable = EnvName(name);
            var text = environment is null ? Environment.GetEnvironmentVariable(variable) : environment.GetValueOrDefault(variable);
            var value = defaultValue;
            if (!string.IsNullOrEmpty(text))
            {
                if (TryParse<T>(text, out var parsed)) value = parsed!;
                else envErrors.Add($"{variable} must be {Expected<T>()} (got '{text}').");
            }
            return new Option<T>(name)
            {
                Description = $"{description} [env: {variable}]",
                DefaultValueFactory = _ => value,
                Recursive = true,
            };
        }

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
        var logFile = Opt<string?>("--log-file",
            "JSON-lines log file (default: <local app data>/mindy/logs/mindy-<yyyyMMdd>.log, UTC date)", null);
        var noLogFile = Opt("--no-log-file", "Do not write a log file", false);
        var logFrames = Opt("--log-frames", "Also log every frame sent and received as hex (Trace level)", false);

        var metricName = new Argument<string>("name") { Description = "Metric: temperature, battery, uptime, resets" };
        var ping = new Command("ping", "Send PING to the satellite and wait for PONG");
        var metric = new Command("metric", "Read one satellite metric") { metricName };
        var root = new RootCommand("Satellite ground station client. Without a command, starts an interactive session.")
        {
            host, commandPort, ackPort, responsePort, connectMs, writeMs, ackMs, responseMs, shutdownMs, json, verbose,
            logFile, noLogFile, logFrames, ping, metric,
        };

        root.SetAction(async (pr, _) =>
        {
            if (Options(pr) is not { } options) return ExitCodes.Usage;
            return await LoggedAsync(pr, options, "interactive", async logs =>
            {
                await using var session = NewSession(options, logs.Factory);
                return await new InteractiveShell(session, new HumanRenderer(color, options), stdin, stdout, stderr, signal,
                    logs.Cli).RunAsync();
            });
        });
        ping.SetAction((pr, _) => OneShotAsync(pr, null));
        metric.SetAction((pr, _) => OneShotAsync(pr, pr.GetValue(metricName)));

        var parsed = root.Parse(args);
        if (parsed.Errors.Count > 0 || envErrors.Count > 0)
        {
            foreach (var e in envErrors) stderr.WriteLine(e);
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
                LogFrameBytes = pr.GetValue(logFrames),
            };
            var errors = options.Validate();
            foreach (var e in errors) stderr.WriteLine(FlagMessage(e));
            return errors.Count == 0 ? options : null;
        }

        // Logging wraps the whole run: Started first, Exiting last (also on an internal error), the file closed after both.
        async Task<int> LoggedAsync(ParseResult pr, StationOptions options, string mode, Func<CliLogging, Task<int>> run)
        {
            await using var logs = CliLogging.Create(pr.GetValue(verbose), pr.GetValue(noLogFile), pr.GetValue(logFile),
                pr.GetValue(logFrames), stderr);
            CliLog.Started(logs.Cli, Version, mode, options.Host, options.CommandPort, options.AckPort, options.ResponsePort,
                Ms(options.ConnectTimeout), Ms(options.WriteTimeout), Ms(options.AckTimeout), Ms(options.ResponseTimeout),
                Ms(options.ShutdownTimeout));
            if (logs.File is { } file) CliLog.LogFileOpened(logs.Cli, file.Path);
            var code = ExitCodes.Internal;
            try
            {
                code = await run(logs);
                return code;
            }
            finally
            {
                CliLog.Exiting(logs.Cli, code);
            }
        }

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

            return await LoggedAsync(pr, options, metricText is null ? "ping" : "metric",
                logs => SendOneAsync(options, logs.Factory, command, asJson, human, Print));
        }

        async Task<int> SendOneAsync(StationOptions options, ILoggerFactory loggers, SatelliteCommand command, bool asJson,
                                     HumanRenderer human, Action<CommandResult> print)
        {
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
                print(new CommandResult(Outcome.NotSent, command) { NotSentReason = NotSentReason.Cancelled });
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
            print(result);
            return ExitCode(result);
        }
    }

    /// <summary>ARC-003: a metric name the client cannot resolve is rejected locally; nothing is sent.</summary>
    internal static CommandResult UnknownMetric(string text) => new(Outcome.NotSent, new SatelliteCommand.GetMetric(default))
    {
        NotSentReason = NotSentReason.InvalidCommand,
        Detail = $"unknown metric '{text}' (use {string.Join(", ", Metrics.All.Select(m => m.CliName))})",
    };

    private static readonly string Version =
        typeof(CliApp).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";

    // Created inside the logging scope so the session is disposed (StopAsync) first and shutdown events are written too.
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

    private static readonly (string Property, string Flag)[] FlagNames =
    [
        ("ConnectTimeout", "--connect-timeout-ms"), ("WriteTimeout", "--write-timeout-ms"), ("AckTimeout", "--ack-timeout-ms"),
        ("ResponseTimeout", "--response-timeout-ms"), ("ShutdownTimeout", "--shutdown-timeout-ms"),
        ("CommandPort", "--command-port"), ("AckPort", "--ack-port"), ("ResponsePort", "--response-port"), ("Host", "--host"),
    ];

    /// <summary>Library validation messages name properties and print TimeSpans; the user typed flags in milliseconds.</summary>
    private static string FlagMessage(string message)
    {
        foreach (var (property, flag) in FlagNames) message = message.Replace(property, flag);
        return System.Text.RegularExpressions.Regex.Replace(message, @"\d+(\.\d+)?:\d\d:\d\d(\.\d+)?",
            m => $"{TimeSpan.Parse(m.Value, System.Globalization.CultureInfo.InvariantCulture).TotalMilliseconds:0.###} ms");
    }

    private static string EnvName(string flag) => "MINDY_" + flag.TrimStart('-').Replace('-', '_').ToUpperInvariant();

    private static bool TryParse<T>(string text, out T value)
    {
        object? parsed = null;
        if (typeof(T) == typeof(int))
        {
            if (int.TryParse(text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var i))
                parsed = i;
        }
        else if (typeof(T) == typeof(bool))
        {
            parsed = text.ToLowerInvariant() switch { "1" or "true" or "yes" => true, "0" or "false" or "no" => false, _ => null };
        }
        else parsed = text; // string options

        value = parsed is T t ? t : default!;
        return parsed is not null;
    }

    private static string Expected<T>() =>
        typeof(T) == typeof(int) ? "a whole number" : typeof(T) == typeof(bool) ? "true/false, 1/0 or yes/no" : "text";

    private static int Ms(TimeSpan t) => (int)t.TotalMilliseconds;
}
