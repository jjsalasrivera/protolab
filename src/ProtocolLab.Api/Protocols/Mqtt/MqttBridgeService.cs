using System.Globalization;
using System.Text;
using MQTTnet;
using MQTTnet.Client;
using MQTTnet.Server;
using ProtocolLab.Api.Core.Configuration;
using ProtocolLab.Api.Core.Signals;

namespace ProtocolLab.Api.Protocols.Mqtt;

/// <summary>
/// MQTT bridge for ProtocolLab signals.
/// Modes:
/// - embedded broker (default when Host is 127.0.0.1/localhost and no external broker is required): starts a local MQTT broker.
/// - external publisher/client mode: connects to configured broker.
/// Publishes signal values as JSON on {prefix}/{instance}/{signalId} and accepts commands on {topic}/set (or configured commandTopic).
/// </summary>
public sealed class MqttBridgeService(ISignalStore store, AppConfig config, ILogger<MqttBridgeService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var cfg = config.Server.Mqtt;
        if (!cfg.Enabled)
        {
            logger.LogInformation("MQTT disabled");
            return;
        }

        // Embedded broker for local simulation
        var mqttFactory = new MqttFactory();
        var optionsBuilder = mqttFactory.CreateServerOptionsBuilder()
            .WithDefaultEndpoint()
            .WithDefaultEndpointPort(cfg.Port);
        var serverOptions = optionsBuilder.Build();
        var mqttServer = mqttFactory.CreateMqttServer(serverOptions);

        mqttServer.ValidatingConnectionAsync += args =>
        {
            if (string.IsNullOrEmpty(cfg.Username)) return Task.CompletedTask;
            var ok = string.Equals(args.UserName, cfg.Username, StringComparison.Ordinal) && string.Equals(args.Password, cfg.Password ?? string.Empty, StringComparison.Ordinal);
            if (!ok) args.ReasonCode = MQTTnet.Protocol.MqttConnectReasonCode.BadUserNameOrPassword;
            return Task.CompletedTask;
        };

        mqttServer.InterceptingPublishAsync += async args =>
        {
            try
            {
                if (!cfg.AcceptCommands) return;
                var topic = args.ApplicationMessage.Topic ?? string.Empty;
                var payload = args.ApplicationMessage.ConvertPayloadToString() ?? string.Empty;
                await HandleIncomingAsync(topic, payload);
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "MQTT publish intercept error");
            }
        };

        await mqttServer.StartAsync();
        logger.LogInformation("MQTT broker listening on {Host}:{Port} (prefix={Prefix})", cfg.Host, cfg.Port, cfg.TopicPrefix);
        store.Log("mqtt", "LISTEN", "mqtt.broker", $"{cfg.Host}:{cfg.Port} prefix={cfg.TopicPrefix}");

        try
        {
            var last = new Dictionary<string, double>();
            while (!stoppingToken.IsCancellationRequested)
            {
                if (cfg.PublishChanges)
                {
                    foreach (var s in store.GetAll())
                    {
                        if (!last.TryGetValue(s.Id, out var prev) || Math.Abs(prev - s.Value) > 0.0001)
                        {
                            last[s.Id] = s.Value;
                            var topic = ResolvePublishTopic(cfg.TopicPrefix, s);
                            var json = $"{{\"id\":\"{Escape(s.Id)}\",\"name\":\"{Escape(s.Name)}\",\"address\":\"{Escape(s.Address)}\",\"protocol\":\"{Escape(s.Protocol)}\",\"value\":{s.Value.ToString(CultureInfo.InvariantCulture)},\"quality\":\"{Escape(s.Quality)}\",\"ts\":\"{DateTimeOffset.Now:O}\"}}";
                            var msg = new MqttApplicationMessageBuilder()
                                .WithTopic(topic)
                                .WithPayload(json)
                                .WithQualityOfServiceLevel(MQTTnet.Protocol.MqttQualityOfServiceLevel.AtLeastOnce)
                                .Build();
                            await mqttServer.InjectApplicationMessage(new InjectedMqttApplicationMessage(msg) { SenderClientId = "protolab" });
                        }
                    }
                }
                await Task.Delay(1000, stoppingToken);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            await mqttServer.StopAsync();
            store.Log("mqtt", "STOP", "mqtt.broker", "stopped");
        }
    }

    private Task HandleIncomingAsync(string topic, string payload)
    {
        // Accept either configured command topic or {prefix}/.../set with payload number or {"value":x}
        if (string.IsNullOrWhiteSpace(topic)) return Task.CompletedTask;
        bool isSet = topic.EndsWith("/set", StringComparison.OrdinalIgnoreCase);
        if (!isSet)
        {
            // also allow exact configured command topics
            var match = store.GetAll().FirstOrDefault(s => !string.IsNullOrWhiteSpace(s.Mqtt?.CommandTopic) && string.Equals(s.Mqtt!.CommandTopic, topic, StringComparison.OrdinalIgnoreCase));
            if (match == null) return Task.CompletedTask;
            if (TryParseValue(payload, out var v)) store.TryWriteByAddress(match.Protocol, match.Address, v, "mqtt");
            return Task.CompletedTask;
        }

        // topic: prefix/instance/signalId/set
        var parts = topic.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 3) return Task.CompletedTask;
        var signalId = parts[^2];
        if (TryParseValue(payload, out var value))
        {
            // Try exact id, else by address tail
            var signal = store.Get(signalId) ?? store.GetAll().FirstOrDefault(s => s.Id.EndsWith(signalId, StringComparison.OrdinalIgnoreCase));
            if (signal != null)
            {
                store.TryWriteByAddress(signal.Protocol, signal.Address, value, "mqtt");
            }
        }
        return Task.CompletedTask;
    }

    private static string ResolvePublishTopic(string prefix, ProtocolLab.Api.Core.Models.SignalPoint s)
    {
        if (!string.IsNullOrWhiteSpace(s.Mqtt?.Topic)) return s.Mqtt!.Topic!;
        var safeInstance = Sanitize(s.Instance);
        var safeId = Sanitize(s.Id);
        return $"{prefix.Trim('/')}/{safeInstance}/{safeId}";
    }

    private static string Sanitize(string s) => string.Concat(s.Select(c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '_'));
    private static string Escape(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"");
    private static bool TryParseValue(string payload, out double value)
    {
        payload = payload.Trim();
        if (double.TryParse(payload, NumberStyles.Any, CultureInfo.InvariantCulture, out value)) return true;
        // very small JSON parse: {"value":123}
        var m = System.Text.RegularExpressions.Regex.Match(payload, "\"value\"\\s*:\\s*(-?[0-9]+(\\.[0-9]+)?)");
        if (m.Success && double.TryParse(m.Groups[1].Value, NumberStyles.Any, CultureInfo.InvariantCulture, out value)) return true;
        value = 0; return false;
    }
}
