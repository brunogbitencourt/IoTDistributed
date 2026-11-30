
using IoTDistributed.Node.Gossip;

namespace IoTDistributed.Node.Tests.Gossip;

public class VectorClockTests
{
    [Fact]
    public void Increment_DeveIncrementarApenasONoInformado()
    {
        var clock = VectorClock.FromValues(1, 2, 3);

        var result = clock.Increment(2);

        Assert.Equal(new long[] { 1, 3, 3 }, result.ToArray());

        // O relógio original não deve ser alterado.
        Assert.Equal(new long[] { 1, 2, 3 }, clock.ToArray());
    }

    [Fact]
    public void Merge_DeveManterOMaiorValorDeCadaPosicao()
    {
        var clock1 = VectorClock.FromValues(2, 1, 0);
        var clock2 = VectorClock.FromValues(1, 3, 2);

        var result = clock1.Merge(clock2);

        Assert.Equal(new long[] { 2, 3, 2 }, result.ToArray());
    }

    [Theory]
    [InlineData(
        1, 0, 0,
        2, 0, 0,
        VectorClockRelation.Before)]
    [InlineData(
        3, 1, 0,
        2, 1, 0,
        VectorClockRelation.After)]
    [InlineData(
        1, 2, 3,
        1, 2, 3,
        VectorClockRelation.Equal)]
    [InlineData(
        3, 1, 0,
        2, 2, 0,
        VectorClockRelation.Concurrent)]
    public void Compare_DeveIdentificarRelacaoCausal(
        long a1, long a2, long a3,
        long b1, long b2, long b3,
        VectorClockRelation expected)
    {
        var clockA = VectorClock.FromValues(a1, a2, a3);
        var clockB = VectorClock.FromValues(b1, b2, b3);

        var result = clockA.Compare(clockB);

        Assert.Equal(expected, result);
    }

    [Fact]
    public void CanApply_DeveAceitarProximaAtualizacao()
    {
        var current = VectorClock.FromValues(1, 1, 0);
        var incoming = VectorClock.FromValues(2, 1, 0);

        Assert.True(current.CanApply(incoming, originNodeId: 1));
    }

    [Fact]
    public void CanApply_DeveRejeitarDependenciaCausalAusente()
    {
        var current = VectorClock.FromValues(1, 0, 0);
        var incoming = VectorClock.FromValues(2, 1, 0);

        Assert.False(current.CanApply(incoming, originNodeId: 1));
    }
}
