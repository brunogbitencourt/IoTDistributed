using IoTDistributed.Node.Grpc;
using IoTDistributed.Node.Sensors;

namespace IoTDistributed.Node.Gossip;

// Conversões entre as entidades do domínio e o contrato gRPC.
public static class GossipMessageMapper
{
    public static GossipVectorClock ToProto(VectorClock clock)
    {
        ArgumentNullException.ThrowIfNull(clock);

        var message = new GossipVectorClock();
        message.Values.AddRange(clock.ToArray());
        return message;
    }

    public static VectorClock FromProto(GossipVectorClock? message)
    {
        if (message is null || message.Values.Count != 3)
            throw new ArgumentException(
                "O relógio Gossip deve conter exatamente três posições.");

        return VectorClock.FromValues(message.Values.ToArray());
    }

    public static GossipUpdate ToProto(GossipUpdateRecord update)
    {
        return new GossipUpdate
        {
            EventId = update.Reading.EventId.ToString(),
            SensorId = update.Reading.SensorId,
            Value = update.Reading.Value,
            CollectedAtUnixMs = new DateTimeOffset(
                update.Reading.CollectedAtUtc).ToUnixTimeMilliseconds(),
            OriginNodeId = update.Reading.OriginNodeId,
            VectorClock = ToProto(update.Clock)
        };
    }

    public static GossipUpdateRecord FromProto(GossipUpdate message)
    {
        ArgumentNullException.ThrowIfNull(message);

        if (!Guid.TryParse(message.EventId, out Guid eventId) ||
            eventId == Guid.Empty ||
            string.IsNullOrWhiteSpace(message.SensorId) ||
            !double.IsFinite(message.Value) ||
            message.OriginNodeId is < 1 or > 3)
        {
            throw new ArgumentException("Atualização Gossip inválida.");
        }

        var clock = FromProto(message.VectorClock);
        if (clock[message.OriginNodeId] <= 0)
            throw new ArgumentException("Sequência Gossip inválida.");

        DateTime collectedAtUtc = DateTimeOffset
            .FromUnixTimeMilliseconds(message.CollectedAtUnixMs)
            .UtcDateTime;

        var reading = new SensorReading(
            eventId, message.SensorId, message.Value,
            collectedAtUtc, message.OriginNodeId);

        return new GossipUpdateRecord(reading, clock);
    }
}
