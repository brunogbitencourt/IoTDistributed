using IoTDistributed.Node.Sensors;

namespace IoTDistributed.Node.Gossip;

public sealed record GossipUpdateRecord(
    SensorReading Reading,
    VectorClock Clock);
