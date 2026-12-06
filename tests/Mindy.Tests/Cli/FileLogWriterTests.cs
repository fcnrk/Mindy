using System.Text.Json;
using Mindy.Cli.Logging;
using Xunit;

namespace Mindy.Tests.Cli;

/// <summary>The log file's safety contract: never blocks or throws into the program, degrades to one stderr warning.</summary>
public sealed class FileLogWriterTests : IDisposable
{
    private readonly DirectoryInfo dir = Directory.CreateTempSubdirectory("mindy-log-");
    private readonly StringWriter warnings = new();

    public void Dispose() => dir.Delete(recursive: true);

    private string LogPath => Path.Combine(dir.FullName, "logs", "mindy.log");

    private static string Line(int i) => $$"""{"n":{{i}}}""";

    private static int N(string line) => JsonDocument.Parse(line).RootElement.GetProperty("n").GetInt32();

    [Fact]
    public async Task WritesOneJsonObjectPerLine()
    {
        await using (var w = new FileLogWriter(LogPath, warnings))
            for (var i = 0; i < 3; i++) w.Write(Line(i));

        var lines = File.ReadAllLines(LogPath);
        Assert.Equal([0, 1, 2], lines.Select(l => JsonDocument.Parse(l).RootElement.GetProperty("n").GetInt32()));
        Assert.NotEqual(0xEF, File.ReadAllBytes(LogPath)[0]); // no UTF-8 BOM
        Assert.Equal("", warnings.ToString());
    }

    [Fact]
    public async Task ConcurrentWriters_LinesIntact()
    {
        await using (var w = new FileLogWriter(LogPath, warnings))
            await Task.WhenAll(Enumerable.Range(0, 8).Select(t => Task.Run(() =>
            {
                for (var i = 0; i < 500; i++) w.Write(Line(t * 1000 + i));
            }, TestContext.Current.CancellationToken)));

        var lines = File.ReadAllLines(LogPath);
        Assert.Equal(4000, lines.Length);
        Assert.Equal(4000, lines.Select(l => JsonDocument.Parse(l).RootElement.GetProperty("n").GetInt32()).Distinct().Count());
    }

    [Fact]
    public async Task UnwritablePath_WarnsOnce_NoThrow()
    {
        var file = Path.Combine(dir.FullName, "not-a-dir");
        await File.WriteAllTextAsync(file, "x", TestContext.Current.CancellationToken);
        var w = new FileLogWriter(Path.Combine(file, "mindy.log"), warnings);
        for (var i = 0; i < 100; i++) w.Write(Line(i));
        await w.DisposeAsync();
        await w.DisposeAsync();

        var lines = warnings.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.StartsWith("warning: log file disabled: ", Assert.Single(lines));
    }

    [Fact]
    public async Task RotatesAtMaxBytes()
    {
        await using (var w = new FileLogWriter(LogPath, warnings, maxBytes: 1_000))
            for (var i = 0; i < 200; i++) w.Write(Line(i));

        Assert.True(File.Exists(LogPath + ".1"));
        Assert.True(new FileInfo(LogPath).Length <= 1_000);
        Assert.True(new FileInfo(LogPath + ".1").Length <= 1_000);
        // The newest line is in the current file; every line in both files still parses.
        Assert.Equal(199, JsonDocument.Parse(File.ReadAllLines(LogPath)[^1]).RootElement.GetProperty("n").GetInt32());
        foreach (var l in File.ReadAllLines(LogPath + ".1")) JsonDocument.Parse(l).Dispose();
        Assert.Equal("", warnings.ToString());
    }

    [Fact]
    public async Task FullQueue_DropsAndReportsCount()
    {
        var gate = new TaskCompletionSource();
        var w = new FileLogWriter(LogPath, warnings, maxBytes: 10_000_000, capacity: 1, startGate: gate.Task, pidFallback: false);
        for (var i = 0; i < 10; i++) w.Write(Line(i)); // the writer is held at the gate: 1 queued, 9 dropped
        gate.SetResult();
        await w.DisposeAsync();

        var lines = File.ReadAllLines(LogPath);
        Assert.Equal(0, JsonDocument.Parse(lines[0]).RootElement.GetProperty("n").GetInt32());
        var dropped = JsonDocument.Parse(lines[^1]).RootElement;
        Assert.Equal("LogLinesDropped", dropped.GetProperty("event").GetString());
        Assert.Equal(9, dropped.GetProperty("count").GetInt64());
    }

    [Fact]
    public async Task DefaultPathInUse_SecondWriterFallsBackToPidName()
    {
        var first = FileLogWriter.ForDefaultPath(LogPath, warnings);
        var second = FileLogWriter.ForDefaultPath(LogPath, warnings); // as a second run on the same day
        Assert.True(second.IsEnabled, warnings.ToString());
        Assert.Equal(Path.Combine(dir.FullName, "logs", $"mindy-{Environment.ProcessId}.log"), second.Path);
        for (var i = 0; i < 100; i++)
        {
            first.Write(Line(i));
            second.Write(Line(1000 + i));
        }
        await first.DisposeAsync();
        await second.DisposeAsync();

        Assert.Equal(Enumerable.Range(0, 100), File.ReadAllLines(first.Path).Select(N));
        Assert.Equal(Enumerable.Range(1000, 100), File.ReadAllLines(second.Path).Select(N));
        Assert.Equal("", warnings.ToString());
    }

    [Fact]
    public async Task ExplicitPathInUse_WarnsOnce_NoThrow()
    {
        await using var first = new FileLogWriter(LogPath, warnings);
        await using var second = new FileLogWriter(LogPath, warnings);
        second.Write(Line(0));

        Assert.True(first.IsEnabled);
        Assert.False(second.IsEnabled);
        var lines = warnings.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.StartsWith("warning: log file disabled: ", Assert.Single(lines));
    }

    [Fact]
    public void DefaultPath_ExistsEvenWithoutDataFolder()
    {
        // On Unix GetFolderPath returns "" unless ~/.local/share already exists (a fresh account, a container).
        var path = CliLogging.DefaultPath();
        Assert.NotNull(path);
        Assert.Matches(@"[\\/]mindy[\\/]logs[\\/]mindy-\d{8}\.log$", path);
    }

    [Fact]
    public async Task Dispose_FlushesEverything()
    {
        var w = new FileLogWriter(LogPath, warnings);
        for (var i = 0; i < 1000; i++) w.Write(Line(i));
        await w.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.Equal(1000, File.ReadAllLines(LogPath).Length);
        w.Write(Line(1000)); // after dispose: ignored, no throw
    }

    [Fact]
    public async Task UnixFileMode_Is0600()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix file modes only");
        await using (var w = new FileLogWriter(LogPath, warnings))
            w.Write(Line(0));
        if (OperatingSystem.IsWindows()) return; // unreachable; satisfies the platform analyzer
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(LogPath));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
            File.GetUnixFileMode(Path.GetDirectoryName(LogPath)!)); // the "logs" directory the writer created
    }
}
