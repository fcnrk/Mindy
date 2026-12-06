using System.Globalization;
using System.Text;
using System.Threading.Channels;

namespace Mindy.Cli.Logging;

/// <summary>
/// Appends log lines to a file from one background task, so callers never wait on disk I/O. Lines go through a bounded
/// queue; when it is full new lines are dropped and counted, and a <c>LogLinesDropped</c> line reports the count once the
/// writer catches up. Each drained batch is flushed. The file rotates to <c>&lt;path&gt;.1</c> before it would exceed
/// <c>maxBytes</c>. The file is held exclusively, so two runs never interleave writes in one file. Any I/O failure prints
/// one warning and turns the writer off; nothing ever throws to the caller.
/// </summary>
public sealed class FileLogWriter : IAsyncDisposable
{
    private static readonly TimeSpan DisposeBudget = TimeSpan.FromSeconds(2);

    private readonly string _path;
    private readonly TextWriter _warnings;
    private readonly long _maxBytes;
    private readonly Channel<string> _queue;
    private readonly Task _pump;
    private FileStream? _file; // owned by the pump once it starts
    private long _size;
    private long _dropped;
    private int _failed;

    public FileLogWriter(string path, TextWriter warnings, long maxBytes = 10_000_000, int capacity = 10_000)
        : this(path, warnings, maxBytes, capacity, Task.CompletedTask, pidFallback: false) { }

    /// <summary>
    /// For the default (shared, per-day) path: when another run holds it, writes to <c>&lt;name&gt;-&lt;pid&gt;&lt;ext&gt;</c>
    /// in the same directory instead. An explicit path that is in use gets the usual single warning.
    /// </summary>
    internal static FileLogWriter ForDefaultPath(string path, TextWriter warnings) =>
        new(path, warnings, 10_000_000, 10_000, Task.CompletedTask, pidFallback: true);

    /// <param name="startGate">Tests only: the pump waits for it before reading, so the queue can be filled first.</param>
    internal FileLogWriter(string path, TextWriter warnings, long maxBytes, int capacity, Task startGate, bool pidFallback)
    {
        _path = path;
        _warnings = warnings;
        _maxBytes = maxBytes;
        _queue = Channel.CreateBounded<string>(
            new BoundedChannelOptions(capacity) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true },
            _ => Interlocked.Increment(ref _dropped));
        try
        {
            _path = System.IO.Path.GetFullPath(path);
            try
            {
                _file = Open();
            }
            catch (IOException) when (pidFallback)
            {
                // Typically another run (an interactive shell, say) holds today's file: one retry under a per-process name.
                _path = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(_path)!, string.Create(CultureInfo.InvariantCulture,
                    $"{System.IO.Path.GetFileNameWithoutExtension(_path)}-{Environment.ProcessId}{System.IO.Path.GetExtension(_path)}"));
                _file = Open();
            }
        }
        catch (Exception e)
        {
            Fail(e);
            _pump = Task.CompletedTask;
            return;
        }
        _pump = Task.Run(() => PumpAsync(startGate));
    }

    public string Path => _path;

    /// <summary>False once a failure turned the writer off (the warning is already printed).</summary>
    public bool IsEnabled => Volatile.Read(ref _failed) == 0;

    /// <summary>Queues one line (no newline). Never blocks, never throws; ignored once disabled or disposed.</summary>
    public void Write(string line)
    {
        if (Volatile.Read(ref _failed) == 0) _queue.Writer.TryWrite(line);
    }

    /// <summary>Stops accepting lines, writes what is queued, flushes and closes (within 2 s). Safe to call twice.</summary>
    public async ValueTask DisposeAsync()
    {
        _queue.Writer.TryComplete();
        try
        {
            await _pump.WaitAsync(DisposeBudget);
        }
        catch (TimeoutException)
        {
            // ponytail: the pump is abandoned (process is exiting); a disk stalled > 2 s loses its unwritten tail.
            Warn($"warning: log file not fully flushed within {DisposeBudget.TotalSeconds} s");
        }
    }

    private FileStream Open()
    {
        var dir = System.IO.Path.GetDirectoryName(_path)!;
        // Exclusive per writer. On Unix FileMode.Append is a single seek to the end (no O_APPEND), so two processes sharing
        // the file would overwrite each other's lines; FileShare.None takes an advisory flock(LOCK_EX), which readers such
        // as tail -f ignore. On Windows FileShare.Read already refuses a second writer and keeps readers working.
        var options = new FileStreamOptions { Mode = FileMode.Append, Access = FileAccess.Write, Share = FileShare.Read };
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(dir);
        else
        {
            options.Share = FileShare.None;
            Directory.CreateDirectory(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite; // 0600, applies when created
        }
        var file = new FileStream(_path, options);
        _size = file.Length;
        return file;
    }

    private async Task PumpAsync(Task startGate)
    {
        try
        {
            await startGate;
            var reader = _queue.Reader;
            while (await reader.WaitToReadAsync())
            {
                while (reader.TryRead(out var line)) Append(line);
                ReportDrops();
                _file!.Flush(flushToDisk: false);
            }
            ReportDrops();
            _file!.Flush(flushToDisk: false);
        }
        catch (Exception e)
        {
            Fail(e);
        }
        finally
        {
            try { _file?.Dispose(); }
            catch (Exception) { /* already failed or closing; nothing left to report */ }
        }
    }

    private void ReportDrops()
    {
        var n = Interlocked.Exchange(ref _dropped, 0);
        if (n > 0)
            Append($$"""{"ts":"{{DateTimeOffset.UtcNow:O}}","level":"Warning","event":"LogLinesDropped","count":{{n}}}""");
    }

    private void Append(string line)
    {
        var bytes = Encoding.UTF8.GetBytes(line + "\n"); // Encoding.UTF8 only emits a BOM via GetPreamble
        if (_size > 0 && _size + bytes.Length > _maxBytes) Rotate();
        _file!.Write(bytes);
        _size += bytes.Length;
    }

    private void Rotate()
    {
        _file!.Dispose();
        _file = null;
        File.Move(_path, _path + ".1", overwrite: true);
        _file = Open();
    }

    /// <summary>Turns the writer off with exactly one warning, whatever fails and however often.</summary>
    private void Fail(Exception e)
    {
        if (Interlocked.Exchange(ref _failed, 1) != 0) return;
        _queue.Writer.TryComplete();
        Warn($"warning: log file disabled: {e.Message}");
    }

    private void Warn(string message)
    {
        try { _warnings.WriteLine(message); }
        catch (Exception) { /* stderr itself is gone; logging must never take the program down */ }
    }
}
