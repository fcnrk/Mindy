using System.Security.Cryptography;

namespace Mindy.Core.Session;

/// <summary>Hands out wire sequence numbers (wrap mod 2^32) and correlation ids (never 0).</summary>
public sealed class IdAllocator(uint firstSequence, uint firstCorrelationId)
{
    private readonly Lock _gate = new();
    private uint _sequence = firstSequence;
    private uint _correlation = firstCorrelationId;

    public static IdAllocator CreateRandom() => new(RandomUInt(), RandomUInt());

    private static uint RandomUInt() => BitConverter.ToUInt32(RandomNumberGenerator.GetBytes(4));

    public (uint Sequence, uint CorrelationId) Next()
    {
        lock (_gate)
        {
            if (_correlation == 0) _correlation = 1;
            return (_sequence++, _correlation++);
        }
    }
}
