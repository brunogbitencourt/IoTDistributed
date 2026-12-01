
using IoTDistributed.Node.Gossip;
using IoTDistributed.Node.Persistence;
using IoTDistributed.Node.Sensors;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace IoTDistributed.Node.Tests.Gossip;

public sealed class GossipDatabaseFactAttribute : FactAttribute
{
    public GossipDatabaseFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(
            Environment.GetEnvironmentVariable(
                "GOSSIP_TEST_CONNECTION_STRING")))
        {
            Skip = "Banco de integração não configurado.";
        }
    }
}

public sealed class GossipRepositoryIntegrationTests
{
    // ============================================================
    // MÉTODOS AUXILIARES
    // ============================================================

    private static NpgsqlDataSource CreateDataSource()
    {
        string connectionString =
            Environment.GetEnvironmentVariable(
                "GOSSIP_TEST_CONNECTION_STRING")
            ?? throw new InvalidOperationException(
                "Connection string de testes não configurada.");

        return NpgsqlDataSource.Create(connectionString);
    }

    private static GossipRepository CreateRepository(
        NpgsqlDataSource dataSource)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["NODE_ID"] = "1"
                })
            .Build();

        return new GossipRepository(
            dataSource,
            configuration);
    }

    // Consulta se um evento está:
    // - armazenado em sensor_readings;
    // - pendente no log Gossip;
    // - aplicado no log Gossip.
    private static async Task<(
        int Readings,
        int Pending,
        int Applied)> GetEventStatusAsync(
            NpgsqlDataSource dataSource,
            Guid eventId)
    {
        const string sql = """
            SELECT
                (
                    SELECT COUNT(*)::integer
                    FROM sensor_readings
                    WHERE event_id = @eventId
                ),
                (
                    SELECT COUNT(*)::integer
                    FROM gossip_update_log
                    WHERE event_id = @eventId
                      AND applied_at IS NULL
                ),
                (
                    SELECT COUNT(*)::integer
                    FROM gossip_update_log
                    WHERE event_id = @eventId
                      AND applied_at IS NOT NULL
                );
            """;

        await using var connection =
            await dataSource.OpenConnectionAsync();

        await using var command =
            new NpgsqlCommand(sql, connection);

        command.Parameters.AddWithValue(
            "eventId", eventId);

        await using var reader =
            await command.ExecuteReaderAsync();

        if (!await reader.ReadAsync())
        {
            throw new InvalidOperationException(
                "Não foi possível consultar o evento.");
        }

        return (
            reader.GetInt32(0),
            reader.GetInt32(1),
            reader.GetInt32(2));
    }

    // ============================================================
    // TESTE 1 — GRAVAÇÃO TRANSACIONAL LOCAL
    // ============================================================

    [GossipDatabaseFact]
    public async Task SaveLocalUpdate_DeveGravarTudoUmaVez()
    {
        await using var dataSource = CreateDataSource();

        var repository = CreateRepository(dataSource);

        await repository.InitializeAsync();

        var before = await repository.GetClockAsync();

        var reading = new SensorReading(
            EventId: Guid.NewGuid(),
            SensorId: "TEMP-001",
            Value: 26.5,
            CollectedAtUtc: DateTime.UtcNow,
            OriginNodeId: 1
        );

        // Primeira gravação.
        VectorClock? firstClock =
            await repository.SaveLocalUpdateAsync(reading);

        Assert.NotNull(firstClock);

        Assert.Equal(before[1] + 1, firstClock[1]);
        Assert.Equal(before[2], firstClock[2]);
        Assert.Equal(before[3], firstClock[3]);

        // Segunda gravação do mesmo evento.
        VectorClock? duplicateClock =
            await repository.SaveLocalUpdateAsync(reading);

        Assert.Null(duplicateClock);

        // O relógio não pode avançar novamente.
        var after = await repository.GetClockAsync();

        Assert.Equal(
            firstClock.ToArray(),
            after.ToArray());

        // Confirma a existência de uma medição
        // e de uma atualização Gossip.
        await using var connection =
            await dataSource.OpenConnectionAsync();

        const string sql = """
            SELECT
                (
                    SELECT COUNT(*)::integer
                    FROM sensor_readings
                    WHERE event_id = @eventId
                ),
                (
                    SELECT COUNT(*)::integer
                    FROM gossip_update_log
                    WHERE event_id = @eventId
                );
            """;

        await using var command =
            new NpgsqlCommand(sql, connection);

        command.Parameters.AddWithValue(
            "eventId",
            reading.EventId);

        await using var reader =
            await command.ExecuteReaderAsync();

        Assert.True(await reader.ReadAsync());

        Assert.Equal(1, reader.GetInt32(0));
        Assert.Equal(1, reader.GetInt32(1));
    }

    // ============================================================
    // TESTE 2 — ROLLBACK EM CASO DE FALHA
    // ============================================================

    [GossipDatabaseFact]
    public async Task SaveLocalUpdate_DeveReverterEmCasoDeFalha()
    {
        await using var dataSource = CreateDataSource();

        var repository = CreateRepository(dataSource);

        await repository.InitializeAsync();

        var before = await repository.GetClockAsync();

        // Sensor inexistente: viola a chave estrangeira.
        var invalidReading = new SensorReading(
            EventId: Guid.NewGuid(),
            SensorId: "SENSOR-INEXISTENTE",
            Value: 10,
            CollectedAtUtc: DateTime.UtcNow,
            OriginNodeId: 1
        );

        await Assert.ThrowsAsync<PostgresException>(
            () => repository.SaveLocalUpdateAsync(
                invalidReading));

        var after = await repository.GetClockAsync();

        // A falha não pode modificar o relógio.
        Assert.Equal(
            before.ToArray(),
            after.ToArray());

        // A operação não pode deixar
        // um registro parcial no log.
        await using var connection =
            await dataSource.OpenConnectionAsync();

        const string sql = """
            SELECT COUNT(*)::integer
            FROM gossip_update_log
            WHERE event_id = @eventId;
            """;

        await using var command =
            new NpgsqlCommand(sql, connection);

        command.Parameters.AddWithValue(
            "eventId",
            invalidReading.EventId);

        object? count =
            await command.ExecuteScalarAsync();

        Assert.Equal(0, (int)count!);
    }

    // ============================================================
    // TESTE 3 — RECEBIMENTO FORA DE ORDEM
    // ============================================================

    [GossipDatabaseFact]
    public async Task ReceiveUpdate_DeveAplicarEventosForaDeOrdem()
    {
        await using var dataSource = CreateDataSource();

        var repository = CreateRepository(dataSource);

        await repository.InitializeAsync();

        var initialClock = await repository.GetClockAsync();

        // As duas atualizações pertencem ao NODE 2.
        var firstClock = initialClock.Increment(2);
        var secondClock = firstClock.Increment(2);

        var firstReading = new SensorReading(
            Guid.NewGuid(),
            "PRESS-001",
            10.5,
            DateTime.UtcNow,
            2);

        var secondReading = new SensorReading(
            Guid.NewGuid(),
            "PRESS-001",
            11.5,
            DateTime.UtcNow,
            2);

        // A segunda atualização chega primeiro.
        bool secondApplied =
            await repository.ReceiveUpdateAsync(
                secondReading,
                secondClock);

        Assert.False(secondApplied);

        // Deve permanecer pendente.
        var pendingStatus = await GetEventStatusAsync(
            dataSource,
            secondReading.EventId);

        Assert.Equal(0, pendingStatus.Readings);
        Assert.Equal(1, pendingStatus.Pending);
        Assert.Equal(0, pendingStatus.Applied);

        // O relógio não pode avançar.
        var clockBefore = await repository.GetClockAsync();

        Assert.Equal(
            initialClock.ToArray(),
            clockBefore.ToArray());

        // Agora chega a primeira atualização.
        bool firstApplied =
            await repository.ReceiveUpdateAsync(
                firstReading,
                firstClock);

        Assert.True(firstApplied);

        // O método deve aplicar as duas atualizações.
        var finalClock = await repository.GetClockAsync();

        Assert.Equal(
            secondClock.ToArray(),
            finalClock.ToArray());

        var firstStatus = await GetEventStatusAsync(
            dataSource,
            firstReading.EventId);

        var secondStatus = await GetEventStatusAsync(
            dataSource,
            secondReading.EventId);

        Assert.Equal(1, firstStatus.Readings);
        Assert.Equal(1, firstStatus.Applied);
        Assert.Equal(0, firstStatus.Pending);

        Assert.Equal(1, secondStatus.Readings);
        Assert.Equal(1, secondStatus.Applied);
        Assert.Equal(0, secondStatus.Pending);
    }

    // ============================================================
    // TESTE 4 — IDEMPOTÊNCIA
    // ============================================================

    [GossipDatabaseFact]
    public async Task ReceiveUpdate_NaoDeveDuplicarEvento()
    {
        await using var dataSource = CreateDataSource();

        var repository = CreateRepository(dataSource);

        await repository.InitializeAsync();

        var initialClock = await repository.GetClockAsync();

        // Simulamos uma atualização originada no NODE 3.
        var incomingClock = initialClock.Increment(3);

        var reading = new SensorReading(
            Guid.NewGuid(),
            "LEVEL-001",
            80.5,
            DateTime.UtcNow,
            3);

        bool firstResult =
            await repository.ReceiveUpdateAsync(
                reading,
                incomingClock);

        Assert.True(firstResult);

        var clockAfterFirst = await repository.GetClockAsync();

        // Recebemos o mesmo evento novamente.
        bool secondResult =
            await repository.ReceiveUpdateAsync(
                reading,
                incomingClock);

        // True significa que o evento está aplicado,
        // não que ele foi inserido novamente.
        Assert.True(secondResult);

        var clockAfterSecond =
            await repository.GetClockAsync();

        // O relógio não deve mudar na segunda chamada.
        Assert.Equal(
            clockAfterFirst.ToArray(),
            clockAfterSecond.ToArray());

        Assert.Equal(
            incomingClock.ToArray(),
            clockAfterSecond.ToArray());

        // Somente uma medição e um log.
        var status = await GetEventStatusAsync(
            dataSource,
            reading.EventId);

        Assert.Equal(1, status.Readings);
        Assert.Equal(1, status.Applied);
        Assert.Equal(0, status.Pending);
    }

    // ============================================================
    // TESTE 5 — DEPENDÊNCIA CAUSAL ENTRE NÓS DIFERENTES
    // ============================================================

    [GossipDatabaseFact]
    public async Task ReceiveUpdate_DeveRespeitarDependenciaEntreNos()
    {
        await using var dataSource = CreateDataSource();

        var repository = CreateRepository(dataSource);

        await repository.InitializeAsync();

        var initialClock = await repository.GetClockAsync();

        // NODE 2 produz uma atualização.
        var clockNode2 = initialClock.Increment(2);

        // NODE 3 produz uma atualização depois
        // de conhecer a atualização do NODE 2.
        var clockNode3 = clockNode2.Increment(3);

        var readingNode2 = new SensorReading(
            Guid.NewGuid(),
            "PRESS-001",
            12.0,
            DateTime.UtcNow,
            2);

        var readingNode3 = new SensorReading(
            Guid.NewGuid(),
            "LEVEL-001",
            75.0,
            DateTime.UtcNow,
            3);

        // Recebemos primeiro o evento do NODE 3.
        bool appliedNode3 =
            await repository.ReceiveUpdateAsync(
                readingNode3,
                clockNode3);

        Assert.False(appliedNode3);

        // O evento permanece pendente.
        var pending = await GetEventStatusAsync(
            dataSource,
            readingNode3.EventId);

        Assert.Equal(1, pending.Pending);
        Assert.Equal(0, pending.Readings);
        Assert.Equal(0, pending.Applied);

        // Agora recebemos a dependência do NODE 2.
        bool appliedNode2 =
            await repository.ReceiveUpdateAsync(
                readingNode2,
                clockNode2);

        Assert.True(appliedNode2);

        // O evento do NODE 3 também deve ser aplicado.
        var finalStatus = await GetEventStatusAsync(
            dataSource,
            readingNode3.EventId);

        Assert.Equal(1, finalStatus.Readings);
        Assert.Equal(1, finalStatus.Applied);
        Assert.Equal(0, finalStatus.Pending);

        // O relógio final deve incluir
        // o conhecimento das duas atualizações.
        var finalClock = await repository.GetClockAsync();

        Assert.Equal(
            clockNode3.ToArray(),
            finalClock.ToArray());
    }

    // O log permite que um peer atrasado recupere atualizações.
    [GossipDatabaseFact]
    public async Task GetUpdatesSince_DeveExporEventoPosteriorAoClock()
    {
        await using var source = CreateDataSource();
        var repository = CreateRepository(source);
        await repository.InitializeAsync();

        VectorClock before = await repository.GetClockAsync();

        var reading = new SensorReading(
            Guid.NewGuid(), "TEMP-001", 23.75,
            DateTime.UtcNow, 1);

        VectorClock? newClock =
            await repository.SaveLocalUpdateAsync(reading);

        Assert.NotNull(newClock);

        var updates = await repository.GetUpdatesSinceAsync(before, 90);

        var match = Assert.Single(updates.Where(
            item => item.Reading.EventId == reading.EventId));

        Assert.Equal(newClock.ToArray(), match.Clock.ToArray());
        Assert.Equal(reading.Value, match.Reading.Value);
    }

    // Um GUID existente não pode passar a identificar outra medição.
    [GossipDatabaseFact]
    public async Task ReceiveUpdate_DeveRejeitarEventoComGuidConflitante()
    {
        await using var source = CreateDataSource();
        var repository = CreateRepository(source);
        await repository.InitializeAsync();

        VectorClock before = await repository.GetClockAsync();
        VectorClock incomingClock = before.Increment(2);

        var original = new SensorReading(
            Guid.NewGuid(), "PRESS-001", 3.5,
            DateTime.UtcNow, 2);

        Assert.True(await repository.ReceiveUpdateAsync(
            original, incomingClock));

        var modified = original with { Value = 999 };

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => repository.ReceiveUpdateAsync(
                modified, incomingClock));

        VectorClock after = await repository.GetClockAsync();
        Assert.Equal(incomingClock.ToArray(), after.ToArray());
    }

}
