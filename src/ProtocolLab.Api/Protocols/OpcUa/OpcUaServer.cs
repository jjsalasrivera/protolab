using Opc.Ua;
using Opc.Ua.Configuration;
using Opc.Ua.Server;
using ProtocolLab.Api.Core.Configuration;
using ProtocolLab.Api.Core.Signals;

namespace ProtocolLab.Api.Protocols.OpcUa;

/// <summary>
/// OPC UA server exposing ProtocolLab signals as variables.
/// Supports Browse/Read/Write/Subscribe (value updates) for configured signals.
/// Intended for local simulation/testing (no security hardening/cert management beyond defaults).
/// </summary>
public sealed class OpcUaServer(ISignalStore store, AppConfig config, ILogger<OpcUaServer> logger) : BackgroundService
{
    private static UserTokenPolicyCollection BuildUserTokenPolicies(OpcUaServerConfig cfg)
    {
        var policies = new UserTokenPolicyCollection();
        // Local-sim default: anonymous. (Username/password fields reserved for future hardened mode.)
        policies.Add(new UserTokenPolicy(UserTokenType.Anonymous));
        return policies;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var cfg = config.Server.OpcUa;
        if (!cfg.Enabled) { logger.LogInformation("OPC UA server disabled"); return; }

        try
        {
            var appConfig = new ApplicationConfiguration
            {
                ApplicationName = cfg.ApplicationName,
                ApplicationUri = Utils.Format(@"urn:{0}:ProtocolLab", System.Net.Dns.GetHostName()),
                ApplicationType = ApplicationType.Server,
                SecurityConfiguration = new SecurityConfiguration
                {
                    ApplicationCertificate = new CertificateIdentifier
                    {
                        StoreType = CertificateStoreType.Directory,
                        StorePath = "pki/own",
                        SubjectName = "CN=ProtocolLab OPC UA, O=ProtocolLab, DC=" + System.Net.Dns.GetHostName()
                    },
                    TrustedPeerCertificates = new CertificateTrustList { StoreType = CertificateStoreType.Directory, StorePath = "pki/trusted" },
                    TrustedIssuerCertificates = new CertificateTrustList { StoreType = CertificateStoreType.Directory, StorePath = "pki/issuers" },
                    RejectedCertificateStore = new CertificateTrustList { StoreType = CertificateStoreType.Directory, StorePath = "pki/rejected" },
                    AutoAcceptUntrustedCertificates = true,
                    RejectSHA1SignedCertificates = false,
                    MinimumCertificateKeySize = 1024,
                    AddAppCertToTrustedStore = false
                },
                ServerConfiguration = new ServerConfiguration
                {
                    BaseAddresses = { cfg.EndpointUrl },
                    SecurityPolicies =
                    {
                        new ServerSecurityPolicy { SecurityMode = MessageSecurityMode.None, SecurityPolicyUri = SecurityPolicies.None },
                    },
                    UserTokenPolicies = BuildUserTokenPolicies(cfg)
                },
                TransportQuotas = new TransportQuotas { OperationTimeout = 15000 },
                ClientConfiguration = new ClientConfiguration { DefaultSessionTimeout = 60000 }
            };

            await appConfig.Validate(ApplicationType.Server);

            // Ensure application certificate exists (required by SDK even for SecurityPolicy=None).
            bool haveCert = appConfig.SecurityConfiguration.ApplicationCertificate.Certificate != null;
            if (!haveCert)
            {
                var cert = await appConfig.SecurityConfiguration.ApplicationCertificate.Find(true);
                if (cert == null)
                {
                    cert = CertificateFactory.CreateCertificate(
                        appConfig.ApplicationUri,
                        appConfig.ApplicationName,
                        appConfig.SecurityConfiguration.ApplicationCertificate.SubjectName,
                        null)
                        .SetLifeTime(25 * 12)
                        .SetRSAKeySize(2048)
                        .CreateForRSA();
                }
                appConfig.SecurityConfiguration.ApplicationCertificate.Certificate = cert;
            }

            appConfig.CertificateValidator = new CertificateValidator();
            appConfig.CertificateValidator.CertificateValidation += (_, e) => { if (cfg.AllowAnonymous) e.Accept = true; };

            var server = new ProtocolLabUaServer(store, config);
            server.Start(appConfig);

            logger.LogInformation("OPC UA listening on {Endpoint}", cfg.EndpointUrl);
            store.Log("opcua", "LISTEN", "opcua.server", cfg.EndpointUrl);

            while (!stoppingToken.IsCancellationRequested)
            {
                server.RefreshValues();
                await Task.Delay(1000, stoppingToken);
            }

            server.Stop();
            store.Log("opcua", "STOP", "opcua.server", "stopped");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            // Do not crash the whole host; OPC UA is optional.
            logger.LogWarning(ex, "OPC UA server failed to start/run. Other protocols remain available.");
            store.Log("opcua", "ERROR", "opcua.server", ex.Message);
        }
    }
}

internal sealed class ProtocolLabUaServer(ISignalStore store, AppConfig config) : StandardServer
{
    private ProtocolLabNodeManager? _nodeManager;
    protected override MasterNodeManager CreateMasterNodeManager(IServerInternal server, ApplicationConfiguration configuration)
    {
        _nodeManager = new ProtocolLabNodeManager(server, configuration, store, config);
        return new MasterNodeManager(server, configuration, null, new INodeManager[] { _nodeManager });
    }

    public void RefreshValues() => _nodeManager?.RefreshValues();
}

internal sealed class ProtocolLabNodeManager : CustomNodeManager2
{
    private readonly ISignalStore _store;
    private readonly AppConfig _config;
    private readonly Dictionary<string, BaseDataVariableState> _nodes = new(StringComparer.OrdinalIgnoreCase);

    public ProtocolLabNodeManager(IServerInternal server, ApplicationConfiguration configuration, ISignalStore store, AppConfig config)
        : base(server, configuration, "http://protolab.local/UA/")
    {
        _store = store;
        _config = config;
        SystemContext.NodeIdFactory = this;
    }

    public override void CreateAddressSpace(IDictionary<NodeId, IList<IReference>> externalReferences)
    {
        lock (Lock)
        {
            if (!externalReferences.TryGetValue(ObjectIds.ObjectsFolder, out var refs))
            {
                refs = new List<IReference>();
                externalReferences[ObjectIds.ObjectsFolder] = refs;
            }

            var root = CreateFolder(null, "ProtocolLab", "ProtocolLab");
            root.AddReference(ReferenceTypes.Organizes, true, ObjectIds.ObjectsFolder);
            refs.Add(new NodeStateReference(ReferenceTypes.Organizes, false, root.NodeId));
            root.EventNotifier = EventNotifiers.SubscribeToEvents;
            AddPredefinedNode(SystemContext, root);

            foreach (var instance in _store.GetAll().GroupBy(s => s.Instance))
            {
                var folder = CreateFolder(root, instance.Key, instance.Key);
                root.AddChild(folder);
                foreach (var signal in instance)
                {
                    var node = CreateVariable(folder, signal);
                    folder.AddChild(node);
                    _nodes[signal.Id] = node;
                }
            }
        }
    }

    private FolderState CreateFolder(NodeState? parent, string path, string name)
    {
        var folder = new FolderState(parent)
        {
            SymbolicName = name,
            ReferenceTypeId = ReferenceTypes.Organizes,
            TypeDefinitionId = ObjectTypeIds.FolderType,
            NodeId = new NodeId(path, NamespaceIndex),
            BrowseName = new QualifiedName(name, NamespaceIndex),
            DisplayName = new LocalizedText("en", name),
            WriteMask = AttributeWriteMask.None,
            UserWriteMask = AttributeWriteMask.None,
            EventNotifier = EventNotifiers.None
        };
        if (parent != null) folder.AddReference(ReferenceTypes.Organizes, false, parent.NodeId);
        return folder;
    }

    private BaseDataVariableState CreateVariable(NodeState parent, ProtocolLab.Api.Core.Models.SignalPoint signal)
    {
        var nodeIdStr = signal.OpcUa?.NodeId;
        NodeId nodeId = !string.IsNullOrWhiteSpace(nodeIdStr) ? ParseNodeId(nodeIdStr!, NamespaceIndex) : new NodeId($"Signal/{signal.Id}", NamespaceIndex);
        var type = MapType(signal.OpcUa?.DataType ?? signal.DataType);
        var variable = new BaseDataVariableState(parent)
        {
            SymbolicName = signal.Name,
            ReferenceTypeId = ReferenceTypes.Organizes,
            TypeDefinitionId = VariableTypeIds.BaseDataVariableType,
            NodeId = nodeId,
            BrowseName = new QualifiedName(signal.Name, NamespaceIndex),
            DisplayName = new LocalizedText("en", signal.Name),
            Description = new LocalizedText("en", $"{signal.Protocol} {signal.Address} ({signal.Id})"),
            DataType = type,
            ValueRank = ValueRanks.Scalar,
            AccessLevel = AccessLevels.CurrentReadOrWrite,
            UserAccessLevel = AccessLevels.CurrentReadOrWrite,
            Historizing = false,
            Value = CastValue(signal.Value, type),
            StatusCode = Opc.Ua.StatusCodes.Good,
            Timestamp = DateTime.UtcNow
        };

        variable.OnWriteValue = (ISystemContext context, NodeState node, NumericRange indexRange, QualifiedName dataEncoding, ref object value, ref Opc.Ua.StatusCode statusCode, ref DateTime timestamp) =>
        {
            try
            {
                var dv = Convert.ToDouble(value);
                _store.TryForce(signal.Id, dv, statusCode == Opc.Ua.StatusCodes.Good ? "GOOD" : statusCode.ToString(), "opcua");
                variable.Value = value;
                variable.Timestamp = DateTime.UtcNow;
                variable.StatusCode = Opc.Ua.StatusCodes.Good;
                variable.ClearChangeMasks(SystemContext, false);
                return ServiceResult.Good;
            }
            catch (Exception ex)
            {
                return new ServiceResult(Opc.Ua.StatusCodes.BadTypeMismatch, ex.Message);
            }
        };

        return variable;
    }

    public void RefreshValues()
    {
        lock (Lock)
        {
            foreach (var signal in _store.GetAll())
            {
                if (_nodes.TryGetValue(signal.Id, out var node))
                {
                    var newValue = CastValue(signal.Value, node.DataType);
                    if (!Equals(node.Value, newValue))
                    {
                        node.Value = newValue;
                        node.Timestamp = signal.Timestamp.UtcDateTime;
                        node.StatusCode = signal.Quality == "GOOD" ? Opc.Ua.StatusCodes.Good : Opc.Ua.StatusCodes.Uncertain;
                        node.ClearChangeMasks(SystemContext, false);
                    }
                }
            }
        }
    }

    private static NodeId ParseNodeId(string text, ushort defaultNamespace)
    {
        try { return NodeId.Parse(text); }
        catch { return new NodeId(text, defaultNamespace); }
    }

    private static NodeId MapType(string type) => type.ToLowerInvariant() switch
    {
        "bool" or "boolean" => DataTypeIds.Boolean,
        "int16" => DataTypeIds.Int16,
        "uint16" => DataTypeIds.UInt16,
        "int32" => DataTypeIds.Int32,
        "uint32" => DataTypeIds.UInt32,
        "float" or "float32" or "single" => DataTypeIds.Float,
        "double" or "float64" => DataTypeIds.Double,
        "string" => DataTypeIds.String,
        _ => DataTypeIds.Double
    };

    private static object CastValue(double value, NodeId dataType)
    {
        if (dataType == DataTypeIds.Boolean) return Math.Abs(value) > 0.0001;
        if (dataType == DataTypeIds.Int16) return (short)Math.Clamp((int)Math.Round(value), short.MinValue, short.MaxValue);
        if (dataType == DataTypeIds.UInt16) return (ushort)Math.Clamp((int)Math.Round(value), ushort.MinValue, ushort.MaxValue);
        if (dataType == DataTypeIds.Int32) return (int)Math.Round(value);
        if (dataType == DataTypeIds.UInt32) return (uint)Math.Max(0, Math.Round(value));
        if (dataType == DataTypeIds.Float) return (float)value;
        if (dataType == DataTypeIds.String) return value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return value;
    }
}
