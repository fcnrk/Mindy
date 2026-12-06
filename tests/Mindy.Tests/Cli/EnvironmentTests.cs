using System.Text.Json;
using Mindy.Cli;
using Mindy.Tests.Support;
using Xunit;

namespace Mindy.Tests.Cli;

/// <summary>MINDY_* environment variables as option defaults: flag beats variable beats built-in default.</summary>
public class EnvironmentTests
{
    private readonly CancellationToken ct = TestContext.Current.CancellationToken;

    private async Task<(int Code, string Out, string Err)> RunAsync(Dictionary<string, string> env, params string[] args)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var code = await CliApp.RunAsync(args, TextReader.Null, stdout, stderr, new CtrlCSignal(), color: false, env)
            .WaitAsync(TimeSpan.FromSeconds(30), ct);
        return (code, stdout.ToString(), stderr.ToString());
    }

    private static Dictionary<string, string> PortEnv(LoopbackStation s) => new()
    {
        ["MINDY_COMMAND_PORT"] = s.CommandPort.ToString(),
        ["MINDY_ACK_PORT"] = s.AckPort.ToString(),
        ["MINDY_RESPONSE_PORT"] = s.ResponsePort.ToString(),
        ["MINDY_NO_LOG_FILE"] = "true",
    };

    [Fact]
    public async Task EnvVars_SetPorts_WhenNoFlags()
    {
        await using var station = await LoopbackStation.StartAsync();
        var (code, stdout, _) = await RunAsync(PortEnv(station), "ping");
        Assert.Equal(ExitCodes.Success, code);
        Assert.StartsWith("✔ PONG", stdout);
    }

    [Fact]
    public async Task Flag_BeatsEnvVar()
    {
        await using var station = await LoopbackStation.StartAsync();
        var env = PortEnv(station);
        env["MINDY_ACK_PORT"] = "1"; // nothing listens there; the flag must win
        var (code, _, _) = await RunAsync(env, "ping", "--ack-port", station.AckPort.ToString());
        Assert.Equal(ExitCodes.Success, code);
    }

    [Fact]
    public async Task BoolEnvVar_Json()
    {
        await using var station = await LoopbackStation.StartAsync();
        var env = PortEnv(station);
        env["MINDY_JSON"] = "1";
        var (code, stdout, _) = await RunAsync(env, "ping");
        Assert.Equal(ExitCodes.Success, code);
        Assert.Equal("success", JsonDocument.Parse(stdout).RootElement.GetProperty("outcome").GetString());
    }

    [Theory]
    [InlineData("MINDY_ACK_PORT", "abc")]
    [InlineData("MINDY_RESPONSE_TIMEOUT_MS", "5s")]
    [InlineData("MINDY_VERBOSE", "maybe")]
    public async Task BadEnvValue_Exit2_NamesVariable_NoConnection(string name, string value)
    {
        await using var station = await LoopbackStation.StartAsync();
        var env = PortEnv(station);
        env[name] = value;
        var (code, stdout, stderr) = await RunAsync(env, "ping");
        Assert.Equal(ExitCodes.Usage, code);
        Assert.Contains(name, stderr);
        Assert.Equal("", stdout);
        Assert.Equal(0, station.ConnectionsAccepted);
    }

    [Fact]
    public async Task EmptyEnvVar_IsIgnored()
    {
        await using var station = await LoopbackStation.StartAsync();
        var env = PortEnv(station);
        env["MINDY_HOST"] = "";
        var (code, _, _) = await RunAsync(env, "ping");
        Assert.Equal(ExitCodes.Success, code);
    }

    [Fact]
    public async Task Help_ShowsEnvVarNames()
    {
        var (code, stdout, _) = await RunAsync([], "--help");
        Assert.Equal(ExitCodes.Success, code);
        Assert.Contains("MINDY_ACK_PORT", stdout);
        Assert.Contains("MINDY_LOG_FILE", stdout);
    }
}
