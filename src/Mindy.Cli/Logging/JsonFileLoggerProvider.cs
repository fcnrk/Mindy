using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Mindy.Cli.Logging;

/// <summary>
/// Formats each log event as one JSON object per line into a <see cref="FileLogWriter"/>:
/// <c>{"ts","level","category","eventId","event","message","props":{…},"exception"?}</c>.
/// Does not own the writer; formatting errors are swallowed so logging can never change program behaviour.
/// </summary>
public sealed class JsonFileLoggerProvider(FileLogWriter writer, LogLevel minLevel) : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) => new Logger(writer, categoryName, minLevel);

    public void Dispose() { }

    private static string Format<TState>(string category, LogLevel level, EventId eventId, TState state, Exception? exception,
                                         Func<TState, Exception?, string> formatter)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        // Relaxed: '+' and '>' stay readable. Quotes, backslashes and control characters (newlines) are still escaped,
        // so a value can never break the one-object-per-line format. The output is a file, never embedded in HTML.
        using (var json = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            json.WriteStartObject();
            json.WriteString("ts", DateTimeOffset.UtcNow);
            json.WriteString("level", level.ToString());
            json.WriteString("category", category);
            json.WriteNumber("eventId", eventId.Id);
            if (eventId.Name is { } name) json.WriteString("event", name);
            json.WriteString("message", formatter(state, exception));
            json.WriteStartObject("props");
            if (state is IEnumerable<KeyValuePair<string, object?>> props)
                foreach (var (key, value) in props)
                    if (key != "{OriginalFormat}") WriteValue(json, key, value);
            json.WriteEndObject();
            if (exception is not null) json.WriteString("exception", exception.ToString());
            json.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static void WriteValue(Utf8JsonWriter json, string key, object? value)
    {
        switch (value)
        {
            case null: json.WriteNull(key); break;
            case bool b: json.WriteBoolean(key, b); break;
            case byte or sbyte or short or ushort or int or uint or long: json.WriteNumber(key, Convert.ToInt64(value)); break;
            case ulong u: json.WriteNumber(key, u); break;
            case float or double or decimal: json.WriteNumber(key, Convert.ToDouble(value)); break;
            default: json.WriteString(key, Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)); break;
        }
    }

    private sealed class Logger(FileLogWriter writer, string category, LogLevel minLevel) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= minLevel && logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                                Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            try
            {
                writer.Write(Format(category, logLevel, eventId, state, exception, formatter));
            }
            catch (Exception)
            {
                // A value whose ToString throws, say: lose this line, never the caller's operation.
            }
        }
    }
}
