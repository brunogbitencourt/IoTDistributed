using Grpc.Core;
using Grpc.Net.Client;
using IoTDistributed.Node.Gossip;
using IoTDistributed.Node.Grpc;
using IoTDistributed.Node.Persistence;

namespace IoTDistributed.Node.Workers;

/// <summary>
/// Anti-entropia periódica Gossip: consulta o relógio dos peers,
/// busca atualizações que faltam localmente e envia as que faltam no peer.
/// O log persistido permite retomar a sincronização após reinicializações.
/// </summary>
public sealed class GossipWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<GossipWorker> _logger;
    private readonly IReadOnlyList<(int Id, Uri Address)> _peers;
    private readonly int _nodeId;
    private readonly int _batchSize;
    private readonly TimeSpan _interval;
    private readonly TimeSpan _deadline;
    private readonly bool?[] _online = new bool?[4];

    public GossipWorker(
        IServiceScopeFactory scopeFactory,
        IConfiguration configuration,
        ILogger<GossipWorker> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _nodeId = configuration.GetValue<int>("NODE_ID");
        _batchSize = configuration.GetValue("Gossip:BatchSize", 90);
        int intervalSeconds = configuration.GetValue(
            "Gossip:IntervalSeconds", 5);
        int deadlineSeconds = configuration.GetValue(
            "Gossip:DeadlineSeconds", 20);

        if (_nodeId is < 1 or > 3 ||
            _batchSize is < 3 or > 300 ||
            intervalSeconds <= 0 ||
            deadlineSeconds <= 0)
        {
            throw new InvalidOperationException(
                "Configuração do Gossip inválida.");
        }

        _interval = TimeSpan.FromSeconds(intervalSeconds);
        _deadline = TimeSpan.FromSeconds(deadlineSeconds);
        _peers = ParsePeers(configuration["PEERS"], _nodeId);
    }

    protected override async Task ExecuteAsync(
        CancellationToken stoppingToken)
    {
        _logger.LogInformation(
            "NODE {NodeId}: Gossip ativo, {Peers} peers, " +
            "intervalo {Seconds}s e lote de {Batch} atualizações",
            _nodeId, _peers.Count, _interval.TotalSeconds, _batchSize);

        while (!stoppingToken.IsCancellationRequested)
        {
            foreach (var peer in _peers)
            {
                try
                {
                    await SynchronizeAsync(peer, stoppingToken);
                    ReportPeerState(peer.Id, online: true);
                }
                catch (OperationCanceledException)
                    when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
                catch (RpcException ex)
                {
                    ReportPeerState(peer.Id, online: false);
                    _logger.LogDebug(
                        "NODE {NodeId}: gRPC do NODE {PeerId}: {Code}",
                        _nodeId, peer.Id, ex.StatusCode);
                }
                catch (Exception ex)
                {
                    ReportPeerState(peer.Id, online: false);
                    _logger.LogWarning(ex,
                        "NODE {NodeId}: ciclo Gossip com NODE {PeerId} falhou",
                        _nodeId, peer.Id);
                }
            }

            try
            {
                await Task.Delay(_interval, stoppingToken);
            }
            catch (OperationCanceledException)
                when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    private async Task SynchronizeAsync(
        (int Id, Uri Address) peer,
        CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var repository = scope.ServiceProvider
            .GetRequiredService<GossipRepository>();

        // O canal gRPC é HTTP/2; deadline impede esperar indefinidamente.
        using var channel = GrpcChannel.ForAddress(peer.Address);
        var client = new Cluster.ClusterClient(channel);

        var state = await client.GetGossipStateAsync(
            new GetGossipStateRequest { RequesterNodeId = _nodeId },
            deadline: DateTime.UtcNow.Add(_deadline),
            cancellationToken: cancellationToken);

        if (state.ResponderNodeId != peer.Id)
            throw new InvalidOperationException(
                "Identidade do peer Gossip divergente.");

        VectorClock peerClock =
            GossipMessageMapper.FromProto(state.AppliedClock);

        await repository.SavePeerKnowledgeAsync(
            peer.Id, peerClock, cancellationToken);

        // PULL: recupera atualizações ausentes deste nó.
        VectorClock localClock =
            await repository.GetClockAsync(cancellationToken);

        var pulled = await client.GetGossipUpdatesAsync(
            new GetGossipUpdatesRequest
            {
                RequesterNodeId = _nodeId,
                AppliedClock = GossipMessageMapper.ToProto(localClock),
                MaxUpdates = _batchSize
            },
            deadline: DateTime.UtcNow.Add(_deadline),
            cancellationToken: cancellationToken);

        if (pulled.ResponderNodeId != peer.Id ||
            pulled.Updates.Count > _batchSize)
        {
            throw new InvalidOperationException(
                "Resposta de atualizações Gossip inválida.");
        }

        int received = 0;
        foreach (var message in pulled.Updates)
        {
            var update = GossipMessageMapper.FromProto(message);

            await repository.ReceiveUpdateAsync(
                update.Reading, update.Clock, cancellationToken);

            received++;
        }

        // PUSH: envia as atualizações ainda não aplicadas pelo peer.
        // Calculamos após o pull para aproveitar novas informações.
        var missing = await repository.GetUpdatesSinceAsync(
            peerClock, _batchSize, cancellationToken);

        int sent = 0;
        if (missing.Count > 0)
        {
            var request = new PushGossipUpdatesRequest
            {
                SenderNodeId = _nodeId
            };
            request.Updates.AddRange(
                missing.Select(GossipMessageMapper.ToProto));

            var reply = await client.PushGossipUpdatesAsync(
                request,
                deadline: DateTime.UtcNow.Add(_deadline),
                cancellationToken: cancellationToken);

            if (reply.ReceiverNodeId != peer.Id ||
                reply.ReceivedCount != missing.Count)
            {
                throw new InvalidOperationException(
                    "Confirmação de Gossip inválida.");
            }

            sent = missing.Count;
        }

        if (received > 0 || sent > 0)
        {
            _logger.LogInformation(
                "NODE {NodeId} ↔ NODE {PeerId}: Gossip pull={Received}, push={Sent}",
                _nodeId, peer.Id, received, sent);
        }
    }

    private void ReportPeerState(int peerId, bool online)
    {
        if (_online[peerId] == online)
            return;

        _online[peerId] = online;

        if (online)
        {
            _logger.LogInformation(
                "NODE {NodeId}: NODE {PeerId} disponível para Gossip",
                _nodeId, peerId);
        }
        else
        {
            _logger.LogWarning(
                "NODE {NodeId}: NODE {PeerId} indisponível; " +
                "sincronização será retomada após recuperação",
                _nodeId, peerId);
        }
    }

    private static IReadOnlyList<(int Id, Uri Address)> ParsePeers(
        string? configuredPeers,
        int localNodeId)
    {
        var peers = new List<(int Id, Uri Address)>();
        var seen = new HashSet<int>();

        foreach (string entry in (configuredPeers ?? "").Split(
            ';', StringSplitOptions.RemoveEmptyEntries |
                 StringSplitOptions.TrimEntries))
        {
            var parts = entry.Split('=', 2);

            if (parts.Length != 2 ||
                !int.TryParse(parts[0], out int id) ||
                id is < 1 or > 3 ||
                id == localNodeId ||
                !seen.Add(id) ||
                !Uri.TryCreate(parts[1], UriKind.Absolute, out Uri? uri) ||
                (uri.Scheme != "http" && uri.Scheme != "https"))
            {
                throw new InvalidOperationException(
                    $"Peer Gossip inválido: {entry}");
            }

            peers.Add((id, uri));
        }

        if (peers.Count == 0)
            throw new InvalidOperationException(
                "Nenhum peer Gossip configurado.");

        return peers;
    }
}
