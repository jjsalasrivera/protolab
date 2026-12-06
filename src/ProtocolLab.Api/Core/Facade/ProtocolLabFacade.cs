using ProtocolLab.Api.Core.Configuration;
using ProtocolLab.Api.Core.Models;
using ProtocolLab.Api.Core.Signals;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace ProtocolLab.Api.Core.Facade;

public sealed class ProtocolLabFacade(AppConfig config, ISignalStore store, string configPath) : IProtocolLabFacade
{
    public object GetHealth() => new
    {
        ok = true,
        name = "ProtocolLab",
        version = "0.2.0",
        config = configPath,
        modbus = new { enabled = config.Server.Modbus.Enabled, host = config.Server.Modbus.Host, port = config.Server.Modbus.Port },
        iec104 = new { enabled = config.Server.Iec104.Enabled, host = config.Server.Iec104.Host, port = config.Server.Iec104.Port, commonAddress = config.Server.Iec104.CommonAddress },
        dnp3 = new { enabled = config.Server.Dnp3.Enabled, host = config.Server.Dnp3.Host, port = config.Server.Dnp3.Port, masterAddress = config.Server.Dnp3.MasterAddress, outstationAddress = config.Server.Dnp3.OutstationAddress },
        opcua = new { enabled = config.Server.OpcUa.Enabled, endpointUrl = config.Server.OpcUa.EndpointUrl },
        mqtt = new { enabled = config.Server.Mqtt.Enabled, host = config.Server.Mqtt.Host, port = config.Server.Mqtt.Port, topicPrefix = config.Server.Mqtt.TopicPrefix }
    };

    public object GetConfigSummary() => new
    {
        server = config.Server,
        instances = config.Instances.Select(i => new { i.Name, i.Protocol, signalCount = i.Signals.Count })
    };

    public IEnumerable<SignalPoint> GetSignals() => store.GetAll();
    public IEnumerable<EventLogEntry> GetEvents() => store.GetEvents();

    public SignalPoint? ForceSignal(string id, double value, string? quality)
        => store.TryForce(id, value, quality, "web") ? store.Get(id) : null;

    public SignalPoint? SetSignalOnce(string id, double value, string? quality)
        => store.TrySetOnce(id, value, quality, "web") ? store.Get(id) : null;

    public SignalPoint? ReleaseSignal(string id)
        => store.TryRelease(id) ? store.Get(id) : null;

    public (bool Ok, string? Error, SignalPoint? Signal, bool Created) UpsertSignal(AddSignalRequest request)
    {
        var cfg = new SignalConfig
        {
            Id = request.Id?.Trim() ?? "",
            Name = request.Name?.Trim() ?? "",
            Address = request.Address?.Trim() ?? "",
            DataType = string.IsNullOrWhiteSpace(request.DataType) ? "uint16" : request.DataType.Trim(),
            Value = request.Value,
            Quality = string.IsNullOrWhiteSpace(request.Quality) ? "GOOD" : request.Quality.Trim(),
            Simulation = request.Simulation ?? new SimulationConfig(),
            Modbus = request.Modbus,
            Dnp3 = request.Dnp3,
            OpcUa = request.OpcUa,
            Mqtt = request.Mqtt
        };
        if (string.IsNullOrWhiteSpace(cfg.Name)) cfg.Name = cfg.Id;
        if (string.IsNullOrWhiteSpace(cfg.Address)) return (false, "address is required", null, false);
        return store.UpsertSignal(cfg, request.Protocol?.Trim() ?? "", request.Instance?.Trim() ?? "");
    }

    public (bool Ok, string? Error) RemoveSignal(string id)
        => store.RemoveSignal(id) ? (true, null) : (false, "signal not found");

    public (bool Ok, string? Error, object? Result) ImportYaml(string yaml)
    {
        try
        {
            var deserializer = new DeserializerBuilder()
                .WithNamingConvention(CamelCaseNamingConvention.Instance)
                .IgnoreUnmatchedProperties()
                .Build();
            var imported = deserializer.Deserialize<AppConfig>(yaml);
            if (imported is null) return (false, "invalid YAML", null);
            imported.Server ??= config.Server;
            imported.Instances ??= [];

            // Replace runtime signals. Server/protocol listeners keep current host/port (restart required for server changes).
            store.ReplaceAll(imported);

            config.Server = imported.Server;
            config.Instances = imported.Instances;

            return (true, null, new { ok = true, instances = config.Instances.Count, signals = config.Instances.Sum(i => i.Signals.Count), note = "Signals replaced at runtime. Server host/port changes require restart." });
        }
        catch (Exception ex)
        {
            return (false, ex.Message, null);
        }
    }

    public string ExportYaml()
    {
        var export = store.ExportConfig(config.Server);
        var serializer = new SerializerBuilder()
            .WithNamingConvention(CamelCaseNamingConvention.Instance)
            .ConfigureDefaultValuesHandling(DefaultValuesHandling.OmitNull)
            .Build();
        return serializer.Serialize(export);
    }

    public (bool Ok, string? Error, string? Path) SaveConfig(string? path)
    {
        try
        {
            var target = ResolveSavePath(path);
            var dir = Path.GetDirectoryName(target);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(target, ExportYaml());
            store.Log("web", "CONFIG_SAVED", "config", target);
            return (true, null, target);
        }
        catch (Exception ex)
        {
            return (false, ex.Message, null);
        }
    }

    private string ResolveSavePath(string? requested)
    {
        if (!string.IsNullOrWhiteSpace(requested))
        {
            if (Path.IsPathRooted(requested)) return Path.GetFullPath(requested);

            var req = requested.Trim();

            // If a real config file is loaded, resolve relative paths next to it.
            if (!string.IsNullOrWhiteSpace(configPath) && !string.Equals(configPath, "built-in-demo", StringComparison.OrdinalIgnoreCase))
            {
                var cfgDir = Path.GetDirectoryName(Path.GetFullPath(configPath));
                if (!string.IsNullOrWhiteSpace(cfgDir))
                {
                    var fileName = Path.GetFileName(req);
                    // Avoid config/config/local.yaml when user passes "config/local.yaml"
                    if (string.Equals(Path.GetFileName(cfgDir), "config", StringComparison.OrdinalIgnoreCase)
                        && req.Replace('\\','/').StartsWith("config/", StringComparison.OrdinalIgnoreCase))
                        return Path.GetFullPath(Path.Combine(cfgDir, fileName));
                    return Path.GetFullPath(Path.Combine(cfgDir, req));
                }
            }

            // No loaded config: prefer repo config dir (contains demo.yaml).
            foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
            {
                var dir = new DirectoryInfo(start);
                for (int i = 0; i < 10 && dir != null; i++)
                {
                    var candidateDir = Path.Combine(dir.FullName, "config");
                    if (File.Exists(Path.Combine(candidateDir, "demo.yaml")))
                    {
                        var fileName = Path.GetFileName(req);
                        if (req.Replace('\\','/').StartsWith("config/", StringComparison.OrdinalIgnoreCase))
                            return Path.GetFullPath(Path.Combine(candidateDir, fileName));
                        return Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), req));
                    }
                    dir = dir.Parent;
                }
            }

            return Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), req));
        }

        if (!string.IsNullOrWhiteSpace(configPath) && !string.Equals(configPath, "built-in-demo", StringComparison.OrdinalIgnoreCase))
            return Path.GetFullPath(configPath);

        // Prefer a config dir that already looks like the repo config (contains demo.yaml).
        foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            var dir = new DirectoryInfo(start);
            for (int i = 0; i < 10 && dir != null; i++)
            {
                var candidateDir = Path.Combine(dir.FullName, "config");
                if (File.Exists(Path.Combine(candidateDir, "demo.yaml")))
                    return Path.GetFullPath(Path.Combine(candidateDir, "local.yaml"));
                dir = dir.Parent;
            }
        }

        // Fallback: any existing config dir.
        foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            var dir = new DirectoryInfo(start);
            for (int i = 0; i < 10 && dir != null; i++)
            {
                var candidateDir = Path.Combine(dir.FullName, "config");
                if (Directory.Exists(candidateDir)) return Path.GetFullPath(Path.Combine(candidateDir, "local.yaml"));
                dir = dir.Parent;
            }
        }

        return Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "config", "local.yaml"));
    }
}
