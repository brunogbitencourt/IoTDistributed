
namespace IoTDistributed.Node.Gossip;

public enum VectorClockRelation
{
    Before,
    After,
    Equal,
    Concurrent
}

public sealed class VectorClock
{
    private readonly long[] _values;

    public int NodeCount => _values.Length;

    public VectorClock(int nodeCount)
    {
        if (nodeCount <= 0)
            throw new ArgumentOutOfRangeException(
                nameof(nodeCount));

        _values = new long[nodeCount];
    }

    private VectorClock(long[] values)
    {
        ArgumentNullException.ThrowIfNull(values);

        if (values.Length == 0 || values.Any(v => v < 0))
            throw new ArgumentException(
                "Relógio vetorial inválido.",
                nameof(values));

        _values = (long[])values.Clone();
    }

    public static VectorClock FromValues(params long[] values)
    {
        return new VectorClock(values);
    }

    // NodeId começa em 1.
    public long this[int nodeId] => _values[GetIndex(nodeId)];

    public VectorClock Increment(int nodeId)
    {
        var updated = ToArray();

        checked
        {
            updated[GetIndex(nodeId)]++;
        }

        return new VectorClock(updated);
    }

    public VectorClock Merge(VectorClock other)
    {
        EnsureSameSize(other);

        var merged = new long[NodeCount];

        for (int i = 0; i < NodeCount; i++)
        {
            merged[i] = Math.Max(
                _values[i],
                other._values[i]);
        }

        return new VectorClock(merged);
    }

    public VectorClockRelation Compare(VectorClock other)
    {
        EnsureSameSize(other);

        bool less = false;
        bool greater = false;

        for (int i = 0; i < NodeCount; i++)
        {
            if (_values[i] < other._values[i])
                less = true;

            if (_values[i] > other._values[i])
                greater = true;
        }

        if (less && greater)
            return VectorClockRelation.Concurrent;

        if (less)
            return VectorClockRelation.Before;

        if (greater)
            return VectorClockRelation.After;

        return VectorClockRelation.Equal;
    }

    // Verifica se o evento recebido pode ser aplicado
    // preservando a ordem causal.
    public bool CanApply(
        VectorClock incoming,
        int originNodeId)
    {
        EnsureSameSize(incoming);

        int originIndex = GetIndex(originNodeId);

        // A próxima atualização da origem deve ser
        // exatamente a sucessora da última conhecida.
        if (_values[originIndex] == long.MaxValue ||
            incoming._values[originIndex] !=
                _values[originIndex] + 1)
        {
            return false;
        }

        // Todas as outras dependências causais
        // já devem estar disponíveis localmente.
        for (int i = 0; i < NodeCount; i++)
        {
            if (i == originIndex)
                continue;

            if (incoming._values[i] > _values[i])
                return false;
        }

        return true;
    }

    public long[] ToArray()
    {
        return (long[])_values.Clone();
    }

    public override string ToString()
    {
        return $"[{string.Join(", ", _values)}]";
    }

    private int GetIndex(int nodeId)
    {
        if (nodeId < 1 || nodeId > NodeCount)
            throw new ArgumentOutOfRangeException(
                nameof(nodeId));

        return nodeId - 1;
    }

    private void EnsureSameSize(VectorClock other)
    {
        ArgumentNullException.ThrowIfNull(other);

        if (NodeCount != other.NodeCount)
            throw new ArgumentException(
                "Os relógios possuem tamanhos diferentes.");
    }
}
