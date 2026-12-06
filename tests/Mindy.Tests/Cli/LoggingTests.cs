using System.Text.Json;
using Mindy.Cli;
using Mindy.Tests.Support;
using Xunit;

namespace Mindy.Tests.Cli;

/// <summary>The JSON-lines log file written by one-shot runs against <see cref="LoopbackStation"/>.</summary>
public sealed class LoggingTests : IDisposable
{
    private readonly CancellationToken ct = TestContext.Current.CancellationToken;
    private static readonly Dictionary<string, string> NoEnvironment = []; // ignore MINDY_* set on the dev machine
    private readonly DirectoryInfo dir = Directory.CreateTempSubdirectory("mindy-log-");

    public void Dispose() => dir.Delete(recursive: true);

    private string LogPath => Path.Combine(dir.FullName, "m.log");

    private async Task<(int Code, string Out, string Err)> RunAsync(params string[] args)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var code = await CliApp.RunAsync(args, TextReader.Null, stdout, stderr, new CtrlCSignal(), color: false, NoEnvironment)
            .WaitAsync(TimeSpan.FromSeconds(30), ct);
        return (code, stdout.ToString(), stderr.ToString());
    }

    private List<JsonElement> ReadLog() =>
        [.. File.ReadAllLines(LogPath).Select(l => JsonDocument.Parse(l).RootElement)];

    private static int Id(JsonElement e) => e.TryGetProperty("eventId", out var id) ? id.GetInt32() : -1;

    [Fact]
    public async Task OneShot_WritesLogFileWithEveryStep()
    {
        await using var station = await LoopbackStation.StartAsync();
        var (code, _, err) = await RunAsync(["ping", "--log-file", LogPath, .. station.Args]);
        Assert.Equal(ExitCodes.Success, code);
        Assert.Equal("", err);

        var log = ReadLog();
        var ids = log.Select(Id).ToList();
        foreach (var (id, count) in new[]
        {
            (100, 1), (103, 1), (30, 3), (1, 3), (3, 1), (32, 1), (35, 1), (10, 1), (31, 2), (11, 1), (37, 1), (13, 1),
            (5, 1), (36, 1), (102, 1),
        })
            Assert.True(ids.Count(i => i == id) >= count, $"event {id}: {ids.Count(i => i == id)} < {count}");
        Assert.DoesNotContain(39, ids);

        var sessionIds = log.Where(e => e.GetProperty("props").TryGetProperty("SessionId", out _))
            .Select(e => e.GetProperty("props").GetProperty("SessionId").GetString()).Distinct().ToList();
        Assert.Matches("^[0-9a-f]{8}$", Assert.Single(sessionIds));

        var frame = log.First(e => Id(e) == 31);
        Assert.Equal("Debug", frame.GetProperty("level").GetString());
        Assert.Equal("FrameReceived", frame.GetProperty("event").GetString());
        Assert.Equal("Mindy.Core.Session.StationSession", frame.GetProperty("category").GetString());
        Assert.True(DateTimeOffset.TryParse(frame.GetProperty("ts").GetString(), out _));
        Assert.Contains("frame", frame.GetProperty("message").GetString());
        Assert.False(frame.GetProperty("props").TryGetProperty("{OriginalFormat}", out _));
        Assert.Equal(0, log.Single(e => Id(e) == 102).GetProperty("props").GetProperty("ExitCode").GetInt32());
    }

    [Fact]
    public async Task LogFrames_AddsHexLines()
    {
        await using var station = await LoopbackStation.StartAsync();
        var (code, _, _) = await RunAsync(["ping", "--log-file", LogPath, "--log-frames", .. station.Args]);
        Assert.Equal(ExitCodes.Success, code);

        var hex = ReadLog().Where(e => Id(e) == 39).ToList();
        Assert.True(hex.Count >= 3, $"{hex.Count} frame lines"); // command out, ACK in, response in
        Assert.All(hex, e =>
        {
            Assert.Equal("Trace", e.GetProperty("level").GetString());
            Assert.Matches("^475301([0-9A-F]{2})+$", e.GetProperty("props").GetProperty("Hex").GetString()!); // magic, version
        });
        Assert.Contains(hex, e => e.GetProperty("props").GetProperty("Direction").GetString() == "out");
        Assert.Contains(hex, e => e.GetProperty("props").GetProperty("Direction").GetString() == "in");
    }

    [Fact]
    public async Task NoLogFile_WritesNothing()
    {
        await using var station = await LoopbackStation.StartAsync();
        var (code, _, err) = await RunAsync(["ping", "--log-file", LogPath, "--no-log-file", .. station.Args]);
        Assert.Equal(ExitCodes.Success, code);
        Assert.Equal("", err);
        Assert.Empty(dir.GetFileSystemInfos());
    }

    [Fact]
    public async Task UnwritableLogFile_CommandStillSucceeds()
    {
        await using var station = await LoopbackStation.StartAsync();
        var file = Path.Combine(dir.FullName, "not-a-dir");
        await File.WriteAllTextAsync(file, "x", ct);
        var (code, stdout, err) = await RunAsync(["ping", "--log-file", Path.Combine(file, "m.log"), .. station.Args]);
        Assert.Equal(ExitCodes.Success, code);
        Assert.StartsWith("✔ PONG", stdout);
        var lines = err.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.StartsWith("warning: log file disabled: ", Assert.Single(lines));
    }
}
