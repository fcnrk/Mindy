using Microsoft.Extensions.Logging.Testing;

namespace Mindy.Tests.Support;

internal static class LogWait
{
    /// <summary>Polls every 1 ms (5 s real-time cap) until <paramref name="count"/> records with the event id exist.</summary>
    public static Task ForEventAsync(FakeLogCollector logs, int eventId, int count = 1) =>
        UntilAsync(() => logs.GetSnapshot().Count(r => r.Id.Id == eventId) >= count, $"log event {eventId} x{count}");

    /// <summary>Polls every 1 ms (5 s real-time cap) until <paramref name="condition"/> holds.</summary>
    public static async Task UntilAsync(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException($"{what} not seen within 5 s.");
            await Task.Delay(1);
        }
    }
}
