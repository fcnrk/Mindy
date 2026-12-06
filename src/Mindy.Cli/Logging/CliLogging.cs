using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Console;

namespace Mindy.Cli.Logging;

/// <summary>
/// The loggers of one run: the JSON-lines file (on by default) and, with <c>--verbose</c>, JSON on stderr.
/// Dispose after the session so its shutdown events are written; the file is flushed and closed last.
/// </summary>
internal sealed class CliLogging : IAsyncDisposable
{
    private CliLogging(ILoggerFactory factory, FileLogWriter? file)
    {
        Factory = factory;
        File = file;
        Cli = factory.CreateLogger("Mindy.Cli");
    }

    public ILoggerFactory Factory { get; }
    public FileLogWriter? File { get; }
    public ILogger Cli { get; }

    public static CliLogging Create(bool verbose, bool noLogFile, string? logFile, bool logFrames, TextWriter stderr)
    {
        FileLogWriter? file = null;
        if (!noLogFile)
        {
            if ((logFile ?? DefaultPath()) is { } path)
            {
                var writer = logFile is null ? FileLogWriter.ForDefaultPath(path, stderr) : new FileLogWriter(path, stderr);
                if (writer.IsEnabled) file = writer; // else it already warned on stderr
            }
            else stderr.WriteLine("warning: log file disabled: no local application data directory (use --log-file)");
        }
        if (!verbose && file is null) return new CliLogging(NullLoggerFactory.Instance, null);

        return new CliLogging(LoggerFactory.Create(b =>
        {
            b.SetMinimumLevel(LogLevel.Trace);
            if (verbose)
                b.AddJsonConsole(o =>
                {
                    o.UseUtcTimestamp = true;
                    o.TimestampFormat = "O";
                }).AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);
            if (file is not null) b.AddProvider(new JsonFileLoggerProvider(file, logFrames ? LogLevel.Trace : LogLevel.Debug));
        }), file);
    }

    /// <summary><c>&lt;LocalApplicationData&gt;/mindy/logs/mindy-&lt;yyyyMMdd UTC&gt;.log</c>; null when the OS reports no such folder.</summary>
    internal static string? DefaultPath()
    {
        // DoNotVerify: on Unix the default (verify) returns "" until ~/.local/share exists, e.g. for a fresh account.
        var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify);
        return string.IsNullOrEmpty(root) ? null
            : Path.Combine(root, "mindy", "logs", string.Create(CultureInfo.InvariantCulture, $"mindy-{DateTime.UtcNow:yyyyMMdd}.log"));
    }

    public async ValueTask DisposeAsync()
    {
        Factory.Dispose();
        if (File is not null) await File.DisposeAsync();
    }
}

/// <summary>CLI log events (category <c>Mindy.Cli</c>). EventIds are stable: never renumber.</summary>
internal static partial class CliLog
{
    [LoggerMessage(100, LogLevel.Information, "Mindy {Version} started ({Mode}), station {Host} ports {CommandPort}/{AckPort}/{ResponsePort}, " +
        "timeouts connect {ConnectTimeoutMs} write {WriteTimeoutMs} ack {AckTimeoutMs} response {ResponseTimeoutMs} shutdown {ShutdownTimeoutMs} ms")]
    public static partial void Started(ILogger logger, string version, string mode, string host, int commandPort, int ackPort,
        int responsePort, int connectTimeoutMs, int writeTimeoutMs, int ackTimeoutMs, int responseTimeoutMs, int shutdownTimeoutMs);

    /// <summary>The command word only: the rest of the line is never logged.</summary>
    [LoggerMessage(101, LogLevel.Debug, "Shell command {Verb}")]
    public static partial void ShellInput(ILogger logger, string verb);

    [LoggerMessage(102, LogLevel.Information, "Exiting with code {ExitCode}")]
    public static partial void Exiting(ILogger logger, int exitCode);

    [LoggerMessage(103, LogLevel.Information, "Log file {Path}")]
    public static partial void LogFileOpened(ILogger logger, string path);
}
