
using Grpc.Core;
using IoTDistributed.Node.Gossip;
using Npgsql;
using IoTDistributed.Node.Grpc;
using IoTDistributed.Node.Persistence;
using IoTDistributed.Node.Sensors;


namespace IoTDistributed.Node.Services;

public class ClusterGrpcService : Cluster.ClusterBase
{

    private readonly ILogger<ClusterGrpcService> _logger;
    private readonly IConfiguration _configuration;
    private readonly SensorRepository _repository;
    private readonly SensorIngestionService _ingestionService;
    private readonly GossipRepository _gossipRepository;


    public ClusterGrpcService(
        ILogger<ClusterGrpcService> logger,
        IConfiguration configuration,
        SensorRepository repository,
        SensorIngestionService ingestionService,
        GossipRepository gossipRepository)
    {
        _logger = logger;
        _configuration = configuration;
        _repository = repository;
        _ingestionService = ingestionService;
        _gossipRepository = gossipRepository;
    }




    public override Task<PingReply> Ping(
        PingRequest request,
        ServerCallContext context)
    {
        int nodeId = _configuration.GetValue<int>("NODE_ID");

        _logger.LogInformation(
            "NODE {NodeId} recebeu PING do NODE {SenderId}",
            nodeId,
            request.SenderId);

        return Task.FromResult(new PingReply
        {
            ResponderId = nodeId,
            Success = true
        });
    }




    public override async Task<SensorReadingReply> SubmitReading(
        SensorReadingRequest request,
        ServerCallContext context)
    {
        int nodeId = _configuration.GetValue<int>("NODE_ID");

        if (!Guid.TryParse(request.EventId, out Guid eventId))
        {
            throw new RpcException(new Status(
                StatusCode.InvalidArgument,
                "EventId inválido."));
        }

        if (string.IsNullOrWhiteSpace(request.SensorId) ||
            !double.IsFinite(request.Value))
        {
            throw new RpcException(new Status(
                StatusCode.InvalidArgument,
                "Dados da medição inválidos."));
        }

        DateTime collectedAtUtc;

        try
        {
            collectedAtUtc = DateTimeOffset
                .FromUnixTimeMilliseconds(request.CollectedAtUnixMs)
                .UtcDateTime;
        }
        catch (ArgumentOutOfRangeException)
        {
            throw new RpcException(new Status(
                StatusCode.InvalidArgument,
                "Data da medição inválida."));
        }

        var reading = new SensorReading(
            EventId: eventId,
            SensorId: request.SensorId,
            Value: request.Value,
            CollectedAtUtc: collectedAtUtc,
            OriginNodeId: nodeId
        );

        try
        {
            bool inserted = await _ingestionService.ProcessAsync(
                reading,
                cancellationToken: context.CancellationToken);

            return new SensorReadingReply
            {
                EventId = eventId.ToString(),
                Inserted = inserted,
                NodeId = nodeId
            };
        }
        catch (KeyNotFoundException ex)
        {
            throw new RpcException(new Status(
                StatusCode.NotFound,
                ex.Message));
        }
        catch (ArgumentException ex)
        {
            throw new RpcException(new Status(
                StatusCode.InvalidArgument,
                ex.Message));
        }
        catch (InvalidOperationException ex)
        {
            throw new RpcException(new Status(
                StatusCode.FailedPrecondition,
                ex.Message));
        }
    }



    // Endpoint mantido no .proto para clientes antigos; proibimos
    // gravações diretas que ignorariam o log e o relógio Gossip.
    public override Task<ReplicateReadingReply> ReplicateReading(
        ReplicateReadingRequest request,
        ServerCallContext context)
    {
        throw new RpcException(new Status(
            StatusCode.FailedPrecondition,
            "ReplicateReading legado desativado. Use Gossip."));
    }

    public override async Task<GetGossipStateReply> GetGossipState(
        GetGossipStateRequest request,
        ServerCallContext context)
    {
        int nodeId = _configuration.GetValue<int>("NODE_ID");

        if (request.RequesterNodeId is < 1 or > 3 ||
            request.RequesterNodeId == nodeId)
        {
            throw new RpcException(new Status(
                StatusCode.InvalidArgument, "Requisitante Gossip inválido."));
        }

        var clock = await _gossipRepository.GetClockAsync(
            context.CancellationToken);

        return new GetGossipStateReply
        {
            ResponderNodeId = nodeId,
            AppliedClock = GossipMessageMapper.ToProto(clock)
        };
    }

    public override async Task<GetGossipUpdatesReply> GetGossipUpdates(
        GetGossipUpdatesRequest request,
        ServerCallContext context)
    {
        int nodeId = _configuration.GetValue<int>("NODE_ID");

        if (request.RequesterNodeId is < 1 or > 3 ||
            request.RequesterNodeId == nodeId ||
            request.MaxUpdates is < 3 or > 300)
        {
            throw new RpcException(new Status(
                StatusCode.InvalidArgument, "Parâmetros Gossip inválidos."));
        }

        VectorClock appliedClock;
        try
        {
            appliedClock = GossipMessageMapper.FromProto(request.AppliedClock);
        }
        catch (ArgumentException ex)
        {
            throw new RpcException(new Status(
                StatusCode.InvalidArgument, ex.Message));
        }

        var updates = await _gossipRepository.GetUpdatesSinceAsync(
            appliedClock,
            request.MaxUpdates,
            context.CancellationToken);

        var reply = new GetGossipUpdatesReply
        {
            ResponderNodeId = nodeId
        };

        reply.Updates.AddRange(updates.Select(GossipMessageMapper.ToProto));
        return reply;
    }

    public override async Task<PushGossipUpdatesReply> PushGossipUpdates(
        PushGossipUpdatesRequest request,
        ServerCallContext context)
    {
        int nodeId = _configuration.GetValue<int>("NODE_ID");

        if (request.SenderNodeId is < 1 or > 3 ||
            request.SenderNodeId == nodeId ||
            request.Updates.Count > 300)
        {
            throw new RpcException(new Status(
                StatusCode.InvalidArgument, "Lote Gossip inválido."));
        }

        int applied = 0;

        foreach (var message in request.Updates)
        {
            GossipUpdateRecord update;
            try
            {
                update = GossipMessageMapper.FromProto(message);
            }
            catch (ArgumentException ex)
            {
                throw new RpcException(new Status(
                    StatusCode.InvalidArgument, ex.Message));
            }

            // Impede replicar leitura com origem incompatível com
            // o sensor cadastrado. O sender pode ser intermediário.
            int? owner = await _repository.GetOwnerNodeIdAsync(
                update.Reading.SensorId, context.CancellationToken);

            if (owner != update.Reading.OriginNodeId)
            {
                throw new RpcException(new Status(
                    StatusCode.FailedPrecondition,
                    "Origem Gossip não corresponde ao sensor."));
            }

            try
            {
                if (await _gossipRepository.ReceiveUpdateAsync(
                    update.Reading, update.Clock,
                    context.CancellationToken))
                {
                    applied++;
                }
            }
            catch (InvalidOperationException ex)
            {
                throw new RpcException(new Status(
                    StatusCode.FailedPrecondition, ex.Message));
            }
            catch (PostgresException ex)
                when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
            {
                throw new RpcException(new Status(
                    StatusCode.FailedPrecondition,
                    "Sequência causal conflitante."));
            }
        }

        if (request.Updates.Count > 0)
        {
            _logger.LogInformation(
                "NODE {NodeId}: Gossip recebido do NODE {Sender}: " +
                "{Received} mensagens, {Applied} já aplicadas",
                nodeId, request.SenderNodeId, request.Updates.Count, applied);
        }

        return new PushGossipUpdatesReply
        {
            ReceiverNodeId = nodeId,
            ReceivedCount = request.Updates.Count,
            AppliedCount = applied
        };
    }
}
