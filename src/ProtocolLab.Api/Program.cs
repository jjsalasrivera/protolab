using ProtocolLab.Api;

static string? ResolveConfigPath(string[] args)
{
    var fromEnv = Environment.GetEnvironmentVariable("PROTOCOLLAB_CONFIG");
    if (!string.IsNullOrWhiteSpace(fromEnv)) return fromEnv;

    for (int i = 0; i < args.Length; i++)
    {
        if (args[i] == "--config" && i + 1 < args.Length) return args[i + 1];
        if (!args[i].StartsWith("-") && args[i].EndsWith(".yaml", StringComparison.OrdinalIgnoreCase)) return args[i];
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
    configPath = "built-in-demo";
    Console.WriteLine("ProtocolLab config: built-in demo (no config file found)");
}

// Environment overrides
var webUrl = Environment.GetEnvironmentVariable("PROTOCOLLAB_URL") ?? config.Server.WebUrl;
var modbusHost = Environment.GetEnvironmentVariable("PROTOCOLLAB_MODBUS_HOST") ?? config.Server.Modbus.Host;
var modbusPort = int.TryParse(Environment.GetEnvironmentVariable("PROTOCOLLAB_MODBUS_PORT"), out var p) ? p : config.Server.Modbus.Port;
config.Server.WebUrl = webUrl;
config.Server.Modbus.Host = modbusHost;
config.Server.Modbus.Port = modbusPort;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSingleton(config);
builder.Services.AddSingleton<SignalStore>();
builder.Services.AddHostedService<SimulationWorker>();
if (config.Server.Modbus.Enabled)
    builder.Services.AddHostedService<ModbusTcpHostedService>();
if (config.Server.Iec104.Enabled)
    builder.Services.AddHostedService<Iec104ServerHostedService>();

var app = builder.Build();

app.UseDefaultFiles();
app.UseStaticFiles();

app.MapGet("/api/health", (AppConfig cfg) => Results.Ok(new
{
    ok = true,
    name = "ProtocolLab",
    version = "0.4.0-dev",
    config = configPath,
    modbus = new { enabled = cfg.Server.Modbus.Enabled, host = cfg.Server.Modbus.Host, port = cfg.Server.Modbus.Port },
    iec104 = new { enabled = cfg.Server.Iec104.Enabled, host = cfg.Server.Iec104.Host, port = cfg.Server.Iec104.Port, commonAddress = cfg.Server.Iec104.CommonAddress }
}));

app.MapGet("/api/config", (AppConfig cfg) => Results.Ok(new
{
    server = cfg.Server,
    instances = cfg.Instances.Select(i => new { i.Name, i.Protocol, signalCount = i.Signals.Count })
}));

app.MapGet("/api/signals", (SignalStore store) => Results.Ok(store.GetAll()));
app.MapGet("/api/events", (SignalStore store) => Results.Ok(store.GetEvents()));

app.MapPost("/api/signals/{id}/force", (string id, ForceRequest req, SignalStore store) =>
{
    if (!store.TryForce(id, req.Value, req.Quality, "web"))
        return Results.NotFound(new { error = "Signal not found" });
    return Results.Ok(store.Get(id));
});

app.MapPost("/api/signals/{id}/set", (string id, ForceRequest req, SignalStore store) =>
{
    if (!store.TrySetOnce(id, req.Value, req.Quality, "web"))
        return Results.NotFound(new { error = "Signal not found" });
    return Results.Ok(store.Get(id));
});

app.MapPost("/api/signals/{id}/release", (string id, SignalStore store) =>
{
    if (!store.TryRelease(id))
        return Results.NotFound(new { error = "Signal not found" });
    return Results.Ok(store.Get(id));
});

app.Urls.Clear();
app.Urls.Add(webUrl);
Console.WriteLine($"ProtocolLab web: {webUrl}");
if (config.Server.Modbus.Enabled)
    Console.WriteLine($"ProtocolLab modbus: {modbusHost}:{modbusPort}");
app.Run();
