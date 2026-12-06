using ProtocolLab.Api.Core.Configuration;
using ProtocolLab.Api.Core.Facade;
using ProtocolLab.Api.Core.Models;
using ProtocolLab.Api.Core.Signals;
using ProtocolLab.Api.Core.Simulation;
using ProtocolLab.Api.Protocols.Dnp3;
using ProtocolLab.Api.Protocols.Iec104;
using ProtocolLab.Api.Protocols.Modbus;
using ProtocolLab.Api.Protocols.Mqtt;
using ProtocolLab.Api.Protocols.OpcUa;

static string? ResolveConfigPath(string[] args)
{
    static string? TryResolve(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        if (Path.IsPathRooted(path)) return File.Exists(path) ? Path.GetFullPath(path) : null;
        var fromCwd = Path.Combine(Directory.GetCurrentDirectory(), path);
        if (File.Exists(fromCwd)) return Path.GetFullPath(fromCwd);
        foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            var dir = new DirectoryInfo(start);
            for (int i = 0; i < 8 && dir != null; i++)
            {
                var candidate = Path.Combine(dir.FullName, path);
                if (File.Exists(candidate)) return Path.GetFullPath(candidate);
                dir = dir.Parent;
            }
        }
        return null;
    }

    var fromEnv = TryResolve(Environment.GetEnvironmentVariable("PROTOCOLLAB_CONFIG"));
    if (fromEnv != null) return fromEnv;

    for (int i = 0; i < args.Length; i++)
    {
        if (args[i] == "--config" && i + 1 < args.Length)
        {
            var r = TryResolve(args[i + 1]);
            if (r != null) return r;
            return args[i + 1]; // return as-is so caller reports intended path
        }
        if (!args[i].StartsWith('-') && args[i].EndsWith(".yaml", StringComparison.OrdinalIgnoreCase))
        {
            var r = TryResolve(args[i]);
            if (r != null) return r;
        }
    }

    var cwdDefault = TryResolve(Path.Combine("config", "demo.yaml"));
    if (cwdDefault != null) return cwdDefault;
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
if (config.Server.Dnp3.Enabled)
    builder.Services.AddHostedService<Dnp3Server>();
if (config.Server.OpcUa.Enabled)
    builder.Services.AddHostedService<OpcUaServer>();
if (config.Server.Mqtt.Enabled)
    builder.Services.AddHostedService<MqttBridgeService>();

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

app.MapPost("/api/signals", (AddSignalRequest req, IProtocolLabFacade facade) =>
{
    var (ok, error, signal, created) = facade.UpsertSignal(req);
    return ok ? Results.Ok(new { ok = true, created, signal }) : Results.BadRequest(new { error });
});

app.MapDelete("/api/signals/{id}", (string id, IProtocolLabFacade facade) =>
{
    var (ok, error) = facade.RemoveSignal(id);
    return ok ? Results.Ok(new { ok = true }) : Results.NotFound(new { error });
});

app.MapGet("/api/config/export", (IProtocolLabFacade facade) =>
    Results.Text(facade.ExportYaml(), "application/x-yaml"));

app.MapPost("/api/config/import", (ImportYamlRequest req, IProtocolLabFacade facade) =>
{
    if (string.IsNullOrWhiteSpace(req.Yaml)) return Results.BadRequest(new { error = "yaml is required" });
    var (ok, error, result) = facade.ImportYaml(req.Yaml);
    return ok ? Results.Ok(result) : Results.BadRequest(new { error });
});

app.MapPost("/api/config/save", (SaveConfigRequest req, IProtocolLabFacade facade) =>
{
    var (ok, error, path) = facade.SaveConfig(req.Path);
    return ok ? Results.Ok(new { ok = true, path }) : Results.BadRequest(new { error });
});

Console.WriteLine($"ProtocolLab web: {config.Server.WebUrl}");
app.Run();
