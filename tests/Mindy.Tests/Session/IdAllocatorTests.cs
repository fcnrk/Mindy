using Xunit;
using Mindy.Core.Session;

namespace Mindy.Tests.Session;

public class IdAllocatorTests
{
    [Fact]
    public void Sequence_WrapsModulo2Pow32()
    {
        var a = new IdAllocator(uint.MaxValue, 1);
        Assert.Equal(uint.MaxValue, a.Next().Sequence);
        Assert.Equal(0u, a.Next().Sequence);
    }

    [Fact]
    public void Correlation_SkipsZero()
    {
        var a = new IdAllocator(1, uint.MaxValue);
        Assert.Equal(uint.MaxValue, a.Next().CorrelationId);
        Assert.Equal(1u, a.Next().CorrelationId);
    }

    [Fact] public void Correlation_StartingAtZero_SkipsIt() => Assert.Equal(1u, new IdAllocator(1, 0).Next().CorrelationId);

    [Fact] public void CreateRandom_NeverYieldsZeroCorrelation() => Assert.NotEqual(0u, IdAllocator.CreateRandom().Next().CorrelationId);
}
