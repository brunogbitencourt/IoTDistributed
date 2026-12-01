
using IoTDistributed.Node.Gossip;
using IoTDistributed.Node.Sensors;
using Npgsql;

namespace IoTDistributed.Node.Persistence;

public sealed class GossipRepository
{
    private readonly NpgsqlDataSource _dataSource;
    private readonly int _nodeId;

    public GossipRepository(
        NpgsqlDataSource dataSource,
        IConfiguration configuration)
    {
        _dataSource = dataSource;
        _nodeId = configuration.GetValue<int>("NODE_ID");

        if (_nodeId is < 1 or > 3)
        {
            throw new InvalidOperationException(
                "NODE_ID deve estar entre 1 e 3.");
        }
    }

    public async Task InitializeAsync(
        CancellationToken cancellationToken = default)
    {
        const string sql = """
            INSERT INTO gossip_replica_state
                (singleton_id, node_id, applied_clock)
            VALUES
                (1, @nodeId, ARRAY[0, 0, 0]::BIGINT[])
            ON CONFLICT (singleton_id) DO NOTHING;
            """;

        await using var connection =
            await _dataSource.OpenConnectionAsync(
                cancellationToken);

        await using (var command =
            new NpgsqlCommand(sql, connection))
        {
            command.Parameters.AddWithValue(
                "nodeId", _nodeId);

            await command.ExecuteNonQueryAsync(
                cancellationToken);
        }

        // Verifica se o banco pertence ao NODE correto.
        const string checkSql = """
            SELECT node_id
            FROM gossip_replica_state
            WHERE singleton_id = 1;
            """;

        await using var checkCommand =
            new NpgsqlCommand(checkSql, connection);

        object? result = await checkCommand.ExecuteScalarAsync(
            cancellationToken);

        if (result is not int storedNodeId)
        {
            throw new InvalidOperationException(
                "Estado Gossip não encontrado.");
        }

        if (storedNodeId != _nodeId)
        {
            throw new InvalidOperationException(
                $"Banco pertence ao NODE {storedNodeId}, " +
                $"mas a aplicação está configurada como NODE {_nodeId}.");
        }
    }

    public async Task<VectorClock> GetClockAsync(
        CancellationToken cancellationToken = default)
    {
        const string sql = """
            SELECT applied_clock
            FROM gossip_replica_state
            WHERE singleton_id = 1
              AND node_id = @nodeId;
            """;

        await using var connection =
            await _dataSource.OpenConnectionAsync(
                cancellationToken);

        await using var command =
            new NpgsqlCommand(sql, connection);

        command.Parameters.AddWithValue(
            "nodeId", _nodeId);

        object? result = await command.ExecuteScalarAsync(
            cancellationToken);

        if (result is not long[] values)
        {
            throw new InvalidOperationException(
                "Relógio vetorial não inicializado.");
        }

        return VectorClock.FromValues(values);
    }



    // Um vetor aplicado não garante que não haja atualizações pendentes.
    // Selecionamos pelo número de sequência e distribuímos o lote por origem,
    // impedindo que muitas atualizações de um nó causem starvation dos outros.
    public async Task<IReadOnlyList<GossipUpdateRecord>> GetUpdatesSinceAsync(
        VectorClock peerAppliedClock,
        int maxUpdates = 90,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(peerAppliedClock);
        if (peerAppliedClock.NodeCount != 3 ||
            maxUpdates is < 3 or > 300)
        {
            throw new ArgumentException(
                "Relógio ou tamanho de lote Gossip inválido.");
        }

        const string sql = """
            WITH candidates AS (
                SELECT event_id, sensor_id, value, collected_at,
                       origin_node_id, origin_sequence, vector_clock,
                       ROW_NUMBER() OVER (
                           PARTITION BY origin_node_id
                           ORDER BY origin_sequence
                       ) AS position_in_origin
                FROM gossip_update_log
                WHERE origin_sequence > CASE origin_node_id
                    WHEN 1 THEN @after1
                    WHEN 2 THEN @after2
                    ELSE @after3
                END
            )
            SELECT event_id, sensor_id, value, collected_at,
                   origin_node_id, vector_clock
            FROM candidates
            WHERE position_in_origin <= @perOrigin
            ORDER BY position_in_origin, origin_node_id
            LIMIT @maxUpdates;
            """;

        var updates = new List<GossipUpdateRecord>();

        await using var connection =
            await _dataSource.OpenConnectionAsync(cancellationToken);

        await using var command = new NpgsqlCommand(sql, connection);
        for (int id = 1; id <= 3; id++)
            command.Parameters.AddWithValue($"after{id}", peerAppliedClock[id]);

        command.Parameters.AddWithValue("perOrigin", maxUpdates / 3);
        command.Parameters.AddWithValue("maxUpdates", maxUpdates);

        await using var reader =
            await command.ExecuteReaderAsync(cancellationToken);

        while (await reader.ReadAsync(cancellationToken))
        {
            var reading = new SensorReading(
                EventId: reader.GetGuid(0),
                SensorId: reader.GetString(1),
                Value: reader.GetDouble(2),
                CollectedAtUtc: reader.GetDateTime(3),
                OriginNodeId: reader.GetInt32(4));

            var clock = VectorClock.FromValues(
                reader.GetFieldValue<long[]>(5));

            updates.Add(new GossipUpdateRecord(reading, clock));
        }

        return updates;
    }

    public async Task SavePeerKnowledgeAsync(
        int peerNodeId,
        VectorClock peerAppliedClock,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(peerAppliedClock);

        if (peerNodeId is < 1 or > 3 ||
            peerNodeId == _nodeId ||
            peerAppliedClock.NodeCount != 3)
        {
            throw new ArgumentException("Estado de peer Gossip inválido.");
        }

        const string sql = """
            INSERT INTO gossip_peer_knowledge
                (peer_node_id, known_clock, last_seen_at)
            VALUES (@peerId, @clock, NOW())
            ON CONFLICT (peer_node_id)
            DO UPDATE SET known_clock = EXCLUDED.known_clock,
                          last_seen_at = NOW();
            """;

        await using var connection =
            await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);

        command.Parameters.AddWithValue("peerId", peerNodeId);
        command.Parameters.AddWithValue("clock", peerAppliedClock.ToArray());

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<VectorClock?> SaveLocalUpdateAsync(
        SensorReading reading,
        CancellationToken cancellationToken = default)
    {
        if (reading.OriginNodeId != _nodeId)
            throw new InvalidOperationException(
                "A atualização não pertence a este nó.");

        if (reading.EventId == Guid.Empty ||
            string.IsNullOrWhiteSpace(reading.SensorId) ||
            !double.IsFinite(reading.Value) ||
            reading.CollectedAtUtc.Kind != DateTimeKind.Utc)
        {
            throw new ArgumentException("Medição inválida.");
        }

        // O contrato gRPC transporta milissegundos. Normalizamos na
        // origem para que todas as réplicas guardem a mesma precisão.
        reading = reading with
        {
            CollectedAtUtc = DateTimeOffset
                .FromUnixTimeMilliseconds(
                    new DateTimeOffset(reading.CollectedAtUtc)
                        .ToUnixTimeMilliseconds())
                .UtcDateTime
        };

        await using var connection =
            await _dataSource.OpenConnectionAsync(cancellationToken);

        await using var transaction =
            await connection.BeginTransactionAsync(cancellationToken);

        // 1. Bloqueia o relógio local até o fim da transação.
        const string clockSql = """
        SELECT applied_clock
        FROM gossip_replica_state
        WHERE singleton_id = 1
          AND node_id = @nodeId
        FOR UPDATE;
        """;

        long[] currentValues;

        await using (var command =
            new NpgsqlCommand(clockSql, connection, transaction))
        {
            command.Parameters.AddWithValue("nodeId", _nodeId);

            object? result = await command.ExecuteScalarAsync(
                cancellationToken);

            if (result is not long[] values)
                throw new InvalidOperationException(
                    "Relógio Gossip não inicializado.");

            currentValues = values;
        }

        // 2. Calcula o próximo relógio vetorial.
        var nextClock = VectorClock
            .FromValues(currentValues)
            .Increment(_nodeId);

        long[] nextValues = nextClock.ToArray();

        // 3. Persiste a medição.
        const string readingSql = """
        INSERT INTO sensor_readings
        (
            event_id,
            sensor_id,
            value,
            collected_at,
            origin_node_id
        )
        VALUES
        (
            @eventId,
            @sensorId,
            @value,
            @collectedAt,
            @originNodeId
        )
        ON CONFLICT (event_id) DO NOTHING;
        """;

        int insertedRows;

        await using (var command =
            new NpgsqlCommand(readingSql, connection, transaction))
        {
            command.Parameters.AddWithValue("eventId", reading.EventId);
            command.Parameters.AddWithValue("sensorId", reading.SensorId);
            command.Parameters.AddWithValue("value", reading.Value);
            command.Parameters.AddWithValue(
                "collectedAt", reading.CollectedAtUtc);
            command.Parameters.AddWithValue(
                "originNodeId", reading.OriginNodeId);

            insertedRows = await command.ExecuteNonQueryAsync(
                cancellationToken);
        }

        // Se o evento já existe, não avançamos o relógio.
        // Também não aceitamos reutilizar um GUID com dados diferentes.
        if (insertedRows == 0)
        {
            await ValidateStoredReadingAsync(
                connection, transaction, reading, cancellationToken);
            await transaction.RollbackAsync(cancellationToken);
            return null;
        }

        // 4. Registra a atualização e seu carimbo vetorial.
        const string logSql = """
        INSERT INTO gossip_update_log
        (
            event_id,
            sensor_id,
            value,
            collected_at,
            origin_node_id,
            origin_sequence,
            vector_clock,
            applied_at
        )
        VALUES
        (
            @eventId,
            @sensorId,
            @value,
            @collectedAt,
            @originNodeId,
            @originSequence,
            @vectorClock,
            NOW()
        );
        """;

        await using (var command =
            new NpgsqlCommand(logSql, connection, transaction))
        {
            command.Parameters.AddWithValue("eventId", reading.EventId);
            command.Parameters.AddWithValue("sensorId", reading.SensorId);
            command.Parameters.AddWithValue("value", reading.Value);
            command.Parameters.AddWithValue(
                "collectedAt", reading.CollectedAtUtc);
            command.Parameters.AddWithValue(
                "originNodeId", reading.OriginNodeId);
            command.Parameters.AddWithValue(
                "originSequence", nextClock[_nodeId]);
            command.Parameters.AddWithValue(
                "vectorClock", nextValues);

            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        // 5. Atualiza o relógio persistido.
        const string updateClockSql = """
        UPDATE gossip_replica_state
        SET applied_clock = @vectorClock,
            updated_at = NOW()
        WHERE singleton_id = 1
          AND node_id = @nodeId;
        """;

        await using (var command =
            new NpgsqlCommand(
                updateClockSql, connection, transaction))
        {
            command.Parameters.AddWithValue(
                "vectorClock", nextValues);
            command.Parameters.AddWithValue("nodeId", _nodeId);

            int affectedRows = await command.ExecuteNonQueryAsync(
                cancellationToken);

            if (affectedRows != 1)
                throw new InvalidOperationException(
                    "Falha ao atualizar o relógio Gossip.");
        }

        // 6. Confirma todas as operações juntas.
        await transaction.CommitAsync(cancellationToken);

        return nextClock;
    }


    public async Task<bool> ReceiveUpdateAsync(
        SensorReading reading,
        VectorClock incomingClock,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reading);
        ArgumentNullException.ThrowIfNull(incomingClock);

        if (incomingClock.NodeCount != 3 ||
            reading.OriginNodeId is < 1 or > 3 ||
            incomingClock[reading.OriginNodeId] == 0)
        {
            throw new ArgumentException(
                "Metadados causais inválidos.");
        }

        if (reading.EventId == Guid.Empty ||
            string.IsNullOrWhiteSpace(reading.SensorId) ||
            !double.IsFinite(reading.Value) ||
            reading.CollectedAtUtc.Kind != DateTimeKind.Utc)
        {
            throw new ArgumentException(
                "Dados da medição inválidos.");
        }

        await using var connection =
            await _dataSource.OpenConnectionAsync(cancellationToken);

        await using var transaction =
            await connection.BeginTransactionAsync(cancellationToken);

        // 1. Bloqueia o estado local para serializar
        // a aplicação de atualizações.
        const string clockSql = """
        SELECT applied_clock
        FROM gossip_replica_state
        WHERE singleton_id = 1
          AND node_id = @nodeId
        FOR UPDATE;
        """;

        VectorClock currentClock;

        await using (var command =
            new NpgsqlCommand(clockSql, connection, transaction))
        {
            command.Parameters.AddWithValue("nodeId", _nodeId);

            object? result = await command.ExecuteScalarAsync(
                cancellationToken);

            if (result is not long[] values)
                throw new InvalidOperationException(
                    "Relógio Gossip não inicializado.");

            currentClock = VectorClock.FromValues(values);
        }

        // A origem lógica permanece vinculada ao proprietário do sensor.
        // Esta verificação também protege o caminho PULL (que é local).
        const string ownerSql = """
            SELECT owner_node_id FROM sensors WHERE sensor_id = @sensorId;
            """;
        await using (var ownerCommand =
            new NpgsqlCommand(ownerSql, connection, transaction))
        {
            ownerCommand.Parameters.AddWithValue(
                "sensorId", reading.SensorId);
            object? owner = await ownerCommand.ExecuteScalarAsync(
                cancellationToken);

            if (owner is not int ownerNodeId ||
                ownerNodeId != reading.OriginNodeId)
            {
                throw new InvalidOperationException(
                    "Sensor ou origem Gossip inválida.");
            }
        }

        // 2. Registra a atualização recebida,
        // mesmo que ainda não possa aplicá-la.
        const string insertLogSql = """
        INSERT INTO gossip_update_log
        (
            event_id,
            sensor_id,
            value,
            collected_at,
            origin_node_id,
            origin_sequence,
            vector_clock
        )
        VALUES
        (
            @eventId,
            @sensorId,
            @value,
            @collectedAt,
            @originNodeId,
            @originSequence,
            @vectorClock
        )
        ON CONFLICT (event_id) DO NOTHING;
        """;

        await using (var command =
            new NpgsqlCommand(insertLogSql, connection, transaction))
        {
            command.Parameters.AddWithValue(
                "eventId", reading.EventId);
            command.Parameters.AddWithValue(
                "sensorId", reading.SensorId);
            command.Parameters.AddWithValue(
                "value", reading.Value);
            command.Parameters.AddWithValue(
                "collectedAt", reading.CollectedAtUtc);
            command.Parameters.AddWithValue(
                "originNodeId", reading.OriginNodeId);
            command.Parameters.AddWithValue(
                "originSequence",
                incomingClock[reading.OriginNodeId]);
            command.Parameters.AddWithValue(
                "vectorClock", incomingClock.ToArray());

            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        // Um event_id repetido é aceitável somente se todo o conteúdo
        // e os metadados causais coincidirem com o registro original.
        await ValidateStoredUpdateAsync(
            connection, transaction, reading, incomingClock,
            cancellationToken);

        // 3. Tenta aplicar as atualizações
        // cujas dependências já foram satisfeitas.
        VectorClock updatedClock =
            await ApplyPendingUpdatesAsync(
                connection,
                transaction,
                currentClock,
                cancellationToken);

        // 4. Persiste o relógio resultante.
        const string updateClockSql = """
        UPDATE gossip_replica_state
        SET applied_clock = @clock,
            updated_at = NOW()
        WHERE singleton_id = 1
          AND node_id = @nodeId;
        """;

        await using (var command =
            new NpgsqlCommand(
                updateClockSql, connection, transaction))
        {
            command.Parameters.AddWithValue(
                "clock", updatedClock.ToArray());
            command.Parameters.AddWithValue("nodeId", _nodeId);

            int rows = await command.ExecuteNonQueryAsync(
                cancellationToken);

            if (rows != 1)
                throw new InvalidOperationException(
                    "Falha ao persistir o relógio Gossip.");
        }

        // 5. Verifica se a atualização recebida foi aplicada.
        const string statusSql = """
        SELECT applied_at IS NOT NULL
        FROM gossip_update_log
        WHERE event_id = @eventId;
        """;

        bool applied;

        await using (var command =
            new NpgsqlCommand(statusSql, connection, transaction))
        {
            command.Parameters.AddWithValue(
                "eventId", reading.EventId);

            object? result = await command.ExecuteScalarAsync(
                cancellationToken);

            if (result is not bool status)
                throw new InvalidOperationException(
                    "Atualização Gossip não encontrada.");

            applied = status;
        }

        await transaction.CommitAsync(cancellationToken);

        return applied;
    }


    private static async Task ValidateStoredReadingAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        SensorReading reading,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT sensor_id, value, collected_at, origin_node_id
            FROM sensor_readings
            WHERE event_id = @eventId;
            """;

        await using var command =
            new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("eventId", reading.EventId);

        await using var reader =
            await command.ExecuteReaderAsync(cancellationToken);

        if (!await reader.ReadAsync(cancellationToken) ||
            reader.GetString(0) != reading.SensorId ||
            reader.GetDouble(1) != reading.Value ||
            new DateTimeOffset(reader.GetDateTime(2))
                .ToUnixTimeMilliseconds() !=
            new DateTimeOffset(reading.CollectedAtUtc)
                .ToUnixTimeMilliseconds() ||
            reader.GetInt32(3) != reading.OriginNodeId)
        {
            throw new InvalidOperationException(
                "Mesmo event_id com dados de medição divergentes.");
        }
    }

    private static async Task ValidateStoredUpdateAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        SensorReading reading,
        VectorClock clock,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT sensor_id, value, collected_at,
                   origin_node_id, vector_clock
            FROM gossip_update_log
            WHERE event_id = @eventId;
            """;

        await using var command =
            new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("eventId", reading.EventId);

        await using var reader =
            await command.ExecuteReaderAsync(cancellationToken);

        if (!await reader.ReadAsync(cancellationToken))
            throw new InvalidOperationException("Atualização não registrada.");

        var storedClock = reader.GetFieldValue<long[]>(4);
        long storedMs = new DateTimeOffset(
            reader.GetDateTime(2)).ToUnixTimeMilliseconds();
        long incomingMs = new DateTimeOffset(
            reading.CollectedAtUtc).ToUnixTimeMilliseconds();

        if (reader.GetString(0) != reading.SensorId ||
            reader.GetDouble(1) != reading.Value ||
            storedMs != incomingMs ||
            reader.GetInt32(3) != reading.OriginNodeId ||
            !storedClock.SequenceEqual(clock.ToArray()))
        {
            throw new InvalidOperationException(
                "Mesmo event_id com dados ou relógio vetorial divergentes.");
        }
    }

    private sealed record PendingUpdate(
        SensorReading Reading,
        VectorClock Clock);

    private static async Task<VectorClock> ApplyPendingUpdatesAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        VectorClock currentClock,
        CancellationToken cancellationToken)
    {
        const string pendingSql = """
        SELECT
            event_id,
            sensor_id,
            value,
            collected_at,
            origin_node_id,
            vector_clock
        FROM gossip_update_log
        WHERE applied_at IS NULL
          AND (
              (origin_node_id = 1 AND origin_sequence = @next1)
              OR
              (origin_node_id = 2 AND origin_sequence = @next2)
              OR
              (origin_node_id = 3 AND origin_sequence = @next3)
          )
        ORDER BY origin_node_id;
        """;

        const string saveReadingSql = """
        INSERT INTO sensor_readings
        (
            event_id,
            sensor_id,
            value,
            collected_at,
            origin_node_id
        )
        VALUES
        (
            @eventId,
            @sensorId,
            @value,
            @collectedAt,
            @originNodeId
        )
        ON CONFLICT (event_id) DO NOTHING;
        """;

        const string markAppliedSql = """
        UPDATE gossip_update_log
        SET applied_at = NOW()
        WHERE event_id = @eventId
          AND applied_at IS NULL;
        """;

        while (true)
        {
            var candidates = new List<PendingUpdate>();

            // Procura somente a próxima sequência esperada
            // de cada um dos três nós.
            await using (var command =
                new NpgsqlCommand(pendingSql, connection, transaction))
            {
                for (int nodeId = 1; nodeId <= 3; nodeId++)
                {
                    long current = currentClock[nodeId];

                    long next = current == long.MaxValue
                        ? 0
                        : current + 1;

                    command.Parameters.AddWithValue(
                        $"next{nodeId}", next);
                }

                await using var reader =
                    await command.ExecuteReaderAsync(cancellationToken);

                while (await reader.ReadAsync(cancellationToken))
                {
                    var reading = new SensorReading(
                        EventId: reader.GetGuid(0),
                        SensorId: reader.GetString(1),
                        Value: reader.GetDouble(2),
                        CollectedAtUtc: reader.GetDateTime(3),
                        OriginNodeId: reader.GetInt32(4));

                    var clock = VectorClock.FromValues(
                        reader.GetFieldValue<long[]>(5));

                    candidates.Add(new PendingUpdate(reading, clock));
                }
            }

            bool progress = false;

            foreach (var candidate in candidates)
            {
                SensorReading reading = candidate.Reading;

                if (!currentClock.CanApply(
                    candidate.Clock,
                    reading.OriginNodeId))
                {
                    continue;
                }

                // A dependência causal foi satisfeita.
                // Agora podemos gravar a medição.
                await using (var command =
                    new NpgsqlCommand(
                        saveReadingSql, connection, transaction))
                {
                    command.Parameters.AddWithValue(
                        "eventId", reading.EventId);
                    command.Parameters.AddWithValue(
                        "sensorId", reading.SensorId);
                    command.Parameters.AddWithValue(
                        "value", reading.Value);
                    command.Parameters.AddWithValue(
                        "collectedAt", reading.CollectedAtUtc);
                    command.Parameters.AddWithValue(
                        "originNodeId", reading.OriginNodeId);

                    int insertedRows = await command.ExecuteNonQueryAsync(
                        cancellationToken);
                    if (insertedRows == 0)
                    {
                        await ValidateStoredReadingAsync(
                            connection, transaction, reading, cancellationToken);
                    }
                }

                // Marca a atualização como aplicada.
                await using (var command =
                    new NpgsqlCommand(
                        markAppliedSql, connection, transaction))
                {
                    command.Parameters.AddWithValue(
                        "eventId", reading.EventId);

                    int rows = await command.ExecuteNonQueryAsync(
                        cancellationToken);

                    if (rows != 1)
                        throw new InvalidOperationException(
                            "Falha ao marcar atualização como aplicada.");
                }

                currentClock = currentClock.Merge(candidate.Clock);
                progress = true;
            }

            // Nenhuma atualização pôde ser aplicada.
            // As demais continuam aguardando suas dependências.
            if (!progress)
                break;
        }

        return currentClock;
    }



}
