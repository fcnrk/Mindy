using System.Collections.Concurrent;

namespace Mindy.Tests.Support;

/// <summary>Stdin that blocks until the test releases lines with <see cref="Send"/>; <see cref="Dispose"/> means EOF.</summary>
internal sealed class ScriptedReader : TextReader
{
    private readonly BlockingCollection<string> _lines = [];

    public void Send(params string[] lines)
    {
        foreach (var l in lines) _lines.Add(l);
    }

    public override string? ReadLine() => _lines.TryTake(out var line, Timeout.Infinite) ? line : null;

    protected override void Dispose(bool disposing)
    {
        if (disposing) _lines.CompleteAdding(); // releases a reader the shell abandoned
        base.Dispose(disposing);
    }
}
