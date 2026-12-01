using IoTDistributed.Node.Gossip;
using IoTDistributed.Node.Grpc;
using IoTDistributed.Node.Sensors;

namespace IoTDistributed.Node.Tests;

public sealed class GossipMessageMapperTests
{
    [Fact]
    public void VectorClock_DeveFazerRoundtripProtobuf()
    {
        var original = VectorClock.FromValues(3, 5, 2);

        var result = GossipMessageMapper.FromProto(
            GossipMessageMapper.ToProto(original));

        Assert.Equal(original.ToArray(), result.ToArray());
    }

    [Fact]
    public void Update_DevePreservarIdentidadeEClock()
    {
        var reading = new SensorReading(
            Guid.NewGuid(), "PRESS-001", 11.25,
            DateTimeOffset.FromUnixTimeMilliseconds(1733000000000).UtcDateTime,
            2);

        var update = new GossipUpdateRecord(
            reading, VectorClock.FromValues(1, 4, 2));

        GossipUpdate encoded = GossipMessageMapper.ToProto(update);
        GossipUpdateRecord decoded = GossipMessageMapper.FromProto(encoded);

        Assert.Equal(reading, decoded.Reading);
        Assert.Equal(update.Clock.ToArray(), decoded.Clock.ToArray());
    }

    [Fact]
    public void FromProto_DeveRejeitarClockInvalido()
    {
        var proto = new GossipVectorClock();
        proto.Values.AddRange(new long[] { 1, 2 });

        Assert.Throws<ArgumentException>(
            () => GossipMessageMapper.FromProto(proto));
    }
}
