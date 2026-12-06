using Microsoft.Extensions.Logging.Testing;

namespace Mindy.Tests.Support;

internal static class LogWait
{
    /// <summary>Polls every 1 ms (5 s real-time cap) until <paramref name="count"/> records with the event id exist.</summary>
    public static async Task ForEventAsync(FakeLogCollector logs, int eventId, int count = 1)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (logs.GetSnapshot().Count(r => r.Id.Id == eventId) < count)
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException($"Log event {eventId} x{count} not seen within 5 s.");
            await Task.Delay(1);
        }
    }
}
