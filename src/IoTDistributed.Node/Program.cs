
using IoTDistributed.Node.Gossip;
using IoTDistributed.Node.Persistence;
using IoTDistributed.Node.Services;
using IoTDistributed.Node.Workers;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

int port = builder.Configuration.GetValue<int>(
    "GRPC_PORT", 8080);

builder.WebHost.ConfigureKestrel(options =>
{
    options.ListenAnyIP(port, listen =>
    {
        listen.Protocols = HttpProtocols.Http2;
    });
});

builder.Services.AddGrpc();

string connectionString =
    builder.Configuration.GetConnectionString("Default")
    ?? throw new InvalidOperationException(
        "Connection string não configurada.");

builder.Services.AddSingleton(
    _ => NpgsqlDataSource.Create(connectionString));


builder.Services.AddHostedService<DatabaseConnectionWorker>();
builder.Services.AddScoped<SensorRepository>();
// builder.Services.AddHostedService<SensorReadingTestWorker>();
// A replicação antiga é substituída pelo log causal Gossip.
builder.Services.AddHostedService<MqttSensorWorker>();
builder.Services.AddScoped<SensorIngestionService>();
builder.Services.AddScoped<GossipRepository>();
builder.Services.AddHostedService<GossipWorker>();


var app = builder.Build();

app.MapGrpcService<ClusterGrpcService>();

// Inicializa o estado Gossip deste nó.
using (var scope = app.Services.CreateScope())
{
    var gossipRepository =
        scope.ServiceProvider
            .GetRequiredService<GossipRepository>();

    await gossipRepository.InitializeAsync();

    VectorClock clock =
        await gossipRepository.GetClockAsync();

    app.Logger.LogInformation(
        "NODE {NodeId}: Gossip inicializado. Clock: {Clock}",
        builder.Configuration.GetValue<int>("NODE_ID"),
        clock);
}

app.Run();

