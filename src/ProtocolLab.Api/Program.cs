using ProtocolLab.Api.Core.Configuration;
using ProtocolLab.Api.Core.Facade;
using ProtocolLab.Api.Core.Models;
using ProtocolLab.Api.Core.Signals;
using ProtocolLab.Api.Core.Simulation;
using ProtocolLab.Api.Protocols.Iec104;
using ProtocolLab.Api.Protocols.Modbus;

static string? ResolveConfigPath(string[] args)
{
    var fromEnv = Environment.GetEnvironmentVariable("PROTOCOLLAB_CONFIG");
    if (!string.IsNullOrWhiteSpace(fromEnv)) return fromEnv;

    for (int i = 0; i < args.Length; i++)
    {
        if (args[i] == "--config" && i + 1 < args.Length) return args[i + 1];
        if (!args[i].StartsWith('-') && args[i].EndsWith(".yaml", StringComparison.OrdinalIgnoreCase)) return args[i];
    }

    var cwdDefault = Path.Combine(Directory.GetCurrentDirectory(), "config", "demo.yaml");
    if (File.Exists(cwdDefault)) return cwdDefault;

    foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
    {
        var dir = new DirectoryInfo(start);
        for (int i = 0; i < 8 && dir != null; i++)
        {
            var candidate = Path.Combine(dir.FullName, "config", "demo.yaml");
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
    }
    return null;
}

var configPath = ResolveConfigPath(args);
AppConfig config;
if (configPath != null && File.Exists(configPath))
{
    config = AppConfig.Load(configPath);
    Console.WriteLine($"ProtocolLab config: {configPath}");
}
else
{
    config = AppConfig.DefaultDemo();
    Console.WriteLine("ProtocolLab config: built-in demo (no config file found)");
    configPath = "built-in-demo";
}

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls(config.Server.WebUrl);
builder.Services.AddSingleton(config);
builder.Services.AddSingleton<ISignalStore, SignalStore>();
builder.Services.AddSingleton<ISimulationEngine, SimulationEngine>();
builder.Services.AddSingleton<IProtocolLabFacade>(sp =>
    new ProtocolLabFacade(config, sp.GetRequiredService<ISignalStore>(), configPath!));
builder.Services.AddHostedService<SimulationWorker>();
if (config.Server.Modbus.Enabled)
    builder.Services.AddHostedService<ModbusTcpServer>();
if (config.Server.Iec104.Enabled)
    builder.Services.AddHostedService<Iec104Server>();

var app = builder.Build();
app.UseDefaultFiles();
app.UseStaticFiles();

app.MapGet("/api/health", (IProtocolLabFacade facade) => Results.Ok(facade.GetHealth()));
app.MapGet("/api/config", (IProtocolLabFacade facade) => Results.Ok(facade.GetConfigSummary()));
app.MapGet("/api/signals", (IProtocolLabFacade facade) => Results.Ok(facade.GetSignals()));
app.MapGet("/api/events", (IProtocolLabFacade facade) => Results.Ok(facade.GetEvents()));

app.MapPost("/api/signals/{id}/force", (string id, ForceRequest req, IProtocolLabFacade facade) =>
{
    var p = facade.ForceSignal(id, req.Value, req.Quality);
    return p is null ? Results.NotFound(new { error = "signal not found" }) : Results.Ok(p);
});

app.MapPost("/api/signals/{id}/set", (string id, ForceRequest req, IProtocolLabFacade facade) =>
{
    var p = facade.SetSignalOnce(id, req.Value, req.Quality);
    return p is null ? Results.NotFound(new { error = "signal not found" }) : Results.Ok(p);
});

app.MapPost("/api/signals/{id}/release", (string id, IProtocolLabFacade facade) =>
{
    var p = facade.ReleaseSignal(id);
    return p is null ? Results.NotFound(new { error = "signal not found" }) : Results.Ok(p);
});

Console.WriteLine($"ProtocolLab web: {config.Server.WebUrl}");
app.Run();
