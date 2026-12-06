using System.Text;
using Mindy.Cli;

Console.OutputEncoding = Encoding.UTF8;
var signal = new CtrlCSignal();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    signal.Signal();
};
var color = !Console.IsOutputRedirected && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NO_COLOR"));
return await CliApp.RunAsync(args, Console.In, Console.Out, Console.Error, signal, color);
