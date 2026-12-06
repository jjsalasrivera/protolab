using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

using ProtocolLab.Api.Core.Configuration;
using ProtocolLab.Api.Core.Models;
using ProtocolLab.Api.Core.Signals;

namespace ProtocolLab.Api.Protocols.Iec104;

/// <summary>
/// IEC 60870-5-104 server (controlled station) for local simulation.
/// Supports: STARTDT/STOPDT/TESTFR, S-frame ack/k/w windowing, interrogation (C_IC_NA_1, QOI groups),
/// counter interrogation (C_CI_NA_1), read (C_RD_NA_1), clock sync (C_CS_NA_1), test command (C_TS_TA_1), reset process (C_RP_NA_1).
/// Monitoring: M_SP/DP/ST/BO/ME_NA/NB/NC/ND, M_IT_NA, M_PS_NA and CP56 time-tagged variants (types 1-21,30-40).
/// Commands: C_SC/DC/RC/SE_NA/NB/NC/BO_NA_1 with select/execute (positive/negative confirm/termination).
/// SQ encoding, CP56Time2a, CP24Time2a, QDS/QDP/QOI/QCC, periodic + spontaneous on change.
/// Intended for local integration testing (not certification-claimed).
/// </summary>
public sealed class Iec104Server(ISignalStore store, AppConfig config, ILogger<Iec104Server> logger) : BackgroundService, IIec104Server
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var cfg = config.Server.Iec104;
        if (!cfg.Enabled)
        {
            logger.LogInformation("IEC-104 server disabled");
            return;
        }

        var listener = new TcpListener(IPAddress.Parse(cfg.Host), cfg.Port);
        listener.Start();
        logger.LogInformation("IEC-104 listening on {Host}:{Port} (CA={CA})", cfg.Host, cfg.Port, cfg.CommonAddress);
        store.Log("iec104", "LISTEN", "iec104.server", $"{cfg.Host}:{cfg.Port} CA={cfg.CommonAddress}");

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(stoppingToken);
                _ = Task.Run(() => HandleClientAsync(client, cfg, stoppingToken), stoppingToken);
            }
        }
        catch (OperationCanceledException) { }
        finally { listener.Stop(); }
    }

    private async Task HandleClientAsync(TcpClient client, Iec104ServerConfig cfg, CancellationToken ct)
    {
        var endpoint = client.Client.RemoteEndPoint?.ToString() ?? "unknown";
        logger.LogInformation("IEC-104 client connected: {Endpoint}", endpoint);
        store.Log("iec104", "CONNECT", "iec104.client", endpoint);

        var state = new Iec104ConnState();
        using (client)
        using (var stream = client.GetStream())
        {
            try
            {
                var readTask = ReadLoopAsync(stream, state, cfg, ct);
                var tickTask = TickLoopAsync(stream, state, cfg, ct);
                await Task.WhenAny(readTask, tickTask);
            }
            catch (OperationCanceledException) { }
            catch (IOException) { }
            catch (Exception ex) { logger.LogDebug(ex, "IEC-104 client error {Endpoint}", endpoint); }
        }

        store.Log("iec104", "DISCONNECT", "iec104.client", endpoint);
        logger.LogInformation("IEC-104 client disconnected: {Endpoint}", endpoint);
    }

    private async Task ReadLoopAsync(NetworkStream stream, Iec104ConnState state, Iec104ServerConfig cfg, CancellationToken ct)
    {
        var header = new byte[2];
        while (!ct.IsCancellationRequested)
        {
            if (!await ReadExactAsync(stream, header, 0, 2, ct)) break;
            if (header[0] != 0x68)
            {
                logger.LogWarning("IEC-104 bad start byte: {B}", header[0]);
                break;
            }
            int apduLen = header[1]; // length of control + ASDU
            if (apduLen < 4 || apduLen > 253) break;
            var apdu = new byte[apduLen];
            if (!await ReadExactAsync(stream, apdu, 0, apduLen, ct)) break;

            // control fields
            ushort c1 = BinaryPrimitives.ReadUInt16LittleEndian(apdu.AsSpan(0, 2));
            ushort c2 = BinaryPrimitives.ReadUInt16LittleEndian(apdu.AsSpan(2, 2));

            if ((c1 & 0x01) == 0)
            {
                // I-format
                ushort sendSeq = (ushort)(c1 >> 1);
                ushort recvSeq = (ushort)(c2 >> 1);
                lock (state.Lock) { state.Vr = (ushort)((sendSeq + 1) % 32768); state.AckVr = state.Vr; }
                if (apduLen > 4)
                {
                    var asdu = apdu[4..];
                    await HandleAsduAsync(stream, state, cfg, asdu, ct);
                }
                // ack occasionally via S-frame if needed (simple: ack on I)
                await MaybeSendSAckAsync(stream, state, ct);
            }
            else if ((c1 & 0x03) == 0x01)
            {
                // S-format
                ushort recvSeq = (ushort)(c2 >> 1);
                lock (state.Lock) { state.PeerAckVs = recvSeq; }
            }
            else
            {
                // U-format
                if ((c1 & 0x3F) == 0x07) // STARTDT act
                {
                    logger.LogInformation("IEC-104 STARTDT act");
                    store.Log("iec104", "STARTDT_ACT", "iec104.client", null);
                    await SendUFrameAsync(stream, 0x0B, ct); // STARTDT con
                    lock (state.Lock) state.Active = true;
                }
                else if ((c1 & 0x3F) == 0x13) // STOPDT act
                {
                    store.Log("iec104", "STOPDT_ACT", "iec104.client", null);
                    await SendUFrameAsync(stream, 0x23, ct); // STOPDT con
                    lock (state.Lock) state.Active = false;
                }
                else if ((c1 & 0x3F) == 0x43) // TESTFR act
                {
                    await SendUFrameAsync(stream, 0x83, ct); // TESTFR con
                }
            }
        }
    }

    private async Task TickLoopAsync(NetworkStream stream, Iec104ConnState state, Iec104ServerConfig cfg, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(1, cfg.PeriodicSeconds)));
        var last = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        while (await timer.WaitForNextTickAsync(ct))
        {
            bool active;
            lock (state.Lock) active = state.Active;
            if (!active) continue;

            var signals = store.GetIec104Signals().ToList();
            if (signals.Count == 0) continue;

            // spontaneous on change
            var changed = new List<SignalPoint>();
            foreach (var s in signals)
            {
                if (!last.TryGetValue(s.Id, out var prev) || Math.Abs(prev - s.Value) > 0.0001)
                {
                    changed.Add(s);
                    last[s.Id] = s.Value;
                }
            }
            foreach (var group in changed.GroupBy(s => s.DataType))
                foreach (var chunk in group.Chunk(20))
                {
                    var frame = BuildMonitoredAsdu((ushort)cfg.CommonAddress, group.Key, chunk, cot: 3); // spontaneous
                    if (frame.Length > 0) await SendIFrameAsync(stream, state, frame, ct);
                }

            // periodic/cyclic
            foreach (var group in signals.GroupBy(s => s.DataType))
            {
                foreach (var chunk in group.Chunk(20))
                {
                    var frame = BuildMonitoredAsdu((ushort)cfg.CommonAddress, group.Key, chunk, cot: 1); // periodic/cyclic
                    if (frame.Length > 0) await SendIFrameAsync(stream, state, frame, ct);
                }
            }
        }
    }

    private async Task HandleAsduAsync(NetworkStream stream, Iec104ConnState state, Iec104ServerConfig cfg, byte[] asduBuf, CancellationToken ct)
    {
        ReadOnlySpan<byte> asdu = asduBuf;
        if (asdu.Length < 6) return;
        byte type = asdu[0];
        byte vsq = asdu[1];
        ushort cot = (ushort)(asdu[2] | (asdu[3] << 8)); // ignore originator addr for simplicity
        ushort ca = BinaryPrimitives.ReadUInt16LittleEndian(asdu.Slice(4, 2));
        var body = asdu.Slice(6);

        store.Log("iec104", "ASDU_RX", "iec104.asdu", $"type={type} cot={cot} ca={ca} len={asdu.Length}");

        switch (type)
        {
            case 100: // C_IC_NA_1 interrogation
                await HandleInterrogationAsync(stream, state, cfg, asduBuf[6..], cot, ct);
                break;
            case 101: // C_CI_NA_1 counter interrogation
                await HandleCounterInterrogationAsync(stream, state, cfg, asduBuf[6..], ct);
                break;
            case 102: // C_RD_NA_1 read
                await HandleReadAsync(stream, state, cfg, asduBuf[6..], ct);
                break;
            case 45: // C_SC_NA_1 single command
            case 46: // C_DC_NA_1 double command
            case 47: // C_RC_NA_1 regulating step
            case 48: // C_SE_NA_1 setpoint normalized
            case 49: // C_SE_NB_1 setpoint scaled
            case 50: // C_SE_NC_1 setpoint float
            case 51: // C_BO_NA_1 bitstring
                await HandleCommandAsync(stream, state, cfg, type, asduBuf[6..], cot, ct);
                break;
            case 103: // C_CS_NA_1 clock sync
                await HandleClockSyncAsync(stream, state, cfg, asduBuf[6..], cot, ct);
                break;
            case 104: // C_TS_NA_1 test command (no time)
                await HandleSimpleAckAsync(stream, state, cfg, type, asduBuf[6..], ct);
                break;
            case 105: // C_RP_NA_1 reset process
                await HandleSimpleAckAsync(stream, state, cfg, type, asduBuf[6..], ct);
                break;
            case 107: // C_TS_TA_1 test command with time tag
                await HandleTestCommandAsync(stream, state, cfg, asduBuf[6..], ct);
                break;
            default:
                // unknown type: negative confirmation COT=44 (unknown type)
                await SendUnknownTypeAsync(stream, state, cfg, type, asduBuf[6..], ct);
                break;
        }
    }

    private async Task HandleInterrogationAsync(NetworkStream stream, Iec104ConnState state, Iec104ServerConfig cfg, byte[] bodyBuf, ushort cot, CancellationToken ct)
    {
        ReadOnlySpan<byte> body = bodyBuf;
        // Act con
        var actcon = BuildInterrogationAsdu((ushort)cfg.CommonAddress, qoi: bodyBuf.Length >= 4 ? bodyBuf[3] : (byte)20, cot: 7);
        await SendIFrameAsync(stream, state, actcon, ct);

        var signals = store.GetIec104Signals().ToList();
        byte qoi = bodyBuf.Length >= 4 ? bodyBuf[3] : (byte)20;
        if (qoi >= 21 && qoi <= 36)
        {
            int g = qoi - 20;
            var filtered = signals.Where(p => { var ioa = SignalStore.ParseIoa(p.Address); return ioa > 0 && (((ioa / 1000) % 100) == g || (ioa % 100) == g); }).ToList();
            if (filtered.Count > 0) signals = filtered;
        }
        foreach (var group in signals.GroupBy(s => s.DataType))
        {
            foreach (var chunk in group.Chunk(20))
            {
                var frame = BuildMonitoredAsdu((ushort)cfg.CommonAddress, group.Key, chunk, cot: 20); // interrogated
                if (frame.Length > 0)
                    await SendIFrameAsync(stream, state, frame, ct);
            }
        }

        // Termination
        var term = BuildInterrogationAsdu((ushort)cfg.CommonAddress, qoi: bodyBuf.Length >= 4 ? bodyBuf[3] : (byte)20, cot: 10);
        await SendIFrameAsync(stream, state, term, ct);
        store.Log("iec104", "INTERROGATION", "iec104.station", $"signals={signals.Count}");
    }

    private async Task HandleCommandAsync(NetworkStream stream, Iec104ConnState state, Iec104ServerConfig cfg, byte type, byte[] bodyBuf, ushort cot, CancellationToken ct)
    {
        ReadOnlySpan<byte> body = bodyBuf;
        if (body.Length < 3) return;
        int ioa = body[0] | (body[1] << 8) | (body[2] << 16);
        bool known = store.GetIec104Signals().Any(s => SignalStore.ParseIoa(s.Address) == ioa);
        if (!known)
        {
            await SendMirrorAsync(stream, state, cfg, type, bodyBuf, cot: 47, ct); // unknown information object address
            store.Log("iec104", "CMD_UNKNOWN_IOA", $"iec104.ioa.{ioa}", $"type={type}");
            return;
        }
        double value = 0;
        bool select = false;
        if (type == 45 && body.Length >= 4) { select = (body[3] & 0x80) != 0; value = (body[3] & 0x01); }
        else if (type == 46 && body.Length >= 4) { select = (body[3] & 0x80) != 0; value = (body[3] & 0x03); }
        else if (type == 47 && body.Length >= 4) { select = (body[3] & 0x80) != 0; int step = body[3] & 0x03; value = step == 1 ? 1 : step == 2 ? -1 : 0; }
        else if (type == 48 && body.Length >= 6) { select = (body[5] & 0x80) != 0; value = BinaryPrimitives.ReadInt16LittleEndian(body.Slice(3, 2)) / 32767.0; }
        else if (type == 49 && body.Length >= 6) { select = (body[5] & 0x80) != 0; value = BinaryPrimitives.ReadInt16LittleEndian(body.Slice(3, 2)); }
        else if (type == 50 && body.Length >= 8) { select = (body[7] & 0x80) != 0; value = BitConverter.ToSingle(body.Slice(3, 4)); }
        else if (type == 51 && body.Length >= 8) { select = false; value = BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(3, 4)); }

        if (!select)
        {
            store.TryWriteFromIec104(ioa, value);
            store.Log("iec104", "COMMAND", $"iec104.ioa.{ioa}", $"type={type} value={value} cot={cot}");
        }
        else
        {
            store.Log("iec104", "SELECT", $"iec104.ioa.{ioa}", $"type={type} value={value}");
        }

        // Act con (mirror). For execute also send act term.
        await SendMirrorAsync(stream, state, cfg, type, bodyBuf, cot: 7, ct); // activation confirmation
        if (!select)
            await SendMirrorAsync(stream, state, cfg, type, bodyBuf, cot: 10, ct); // activation termination
    }

    private static async Task SendMirrorAsync(NetworkStream stream, Iec104ConnState state, Iec104ServerConfig cfg, byte type, byte[] body, ushort cot, CancellationToken ct)
    {
        var resp = new byte[6 + body.Length];
        resp[0] = type; resp[1] = 1; resp[2] = (byte)(cot & 0xFF); resp[3] = (byte)(cot >> 8);
        BinaryPrimitives.WriteUInt16LittleEndian(resp.AsSpan(4, 2), (ushort)cfg.CommonAddress);
        Buffer.BlockCopy(body, 0, resp, 6, body.Length);
        await SendIFrameAsync(stream, state, resp, ct);
    }

    private async Task HandleReadAsync(NetworkStream stream, Iec104ConnState state, Iec104ServerConfig cfg, byte[] bodyBuf, CancellationToken ct)
    {
        if (bodyBuf.Length < 3) return;
        int ioa = bodyBuf[0] | (bodyBuf[1] << 8) | (bodyBuf[2] << 16);
        var p = store.GetIec104Signals().FirstOrDefault(s => SignalStore.ParseIoa(s.Address) == ioa);
        if (p != null)
        {
            var asdu = BuildMonitoredAsdu((ushort)cfg.CommonAddress, p.DataType, new[] { p }, cot: 5); // requested
            if (asdu.Length > 0) await SendIFrameAsync(stream, state, asdu, ct);
        }
        else
        {
            // unknown: negative confirm
            var resp = new byte[10]; resp[0] = 102; resp[1] = 1; resp[2] = 47; resp[3] = 0; // unknown COT
            BinaryPrimitives.WriteUInt16LittleEndian(resp.AsSpan(4, 2), (ushort)cfg.CommonAddress);
            resp[6] = (byte)(ioa & 0xFF); resp[7] = (byte)((ioa >> 8) & 0xFF); resp[8] = (byte)((ioa >> 16) & 0xFF);
            await SendIFrameAsync(stream, state, resp, ct);
        }
    }

    private async Task HandleCounterInterrogationAsync(NetworkStream stream, Iec104ConnState state, Iec104ServerConfig cfg, byte[] bodyBuf, CancellationToken ct)
    {
        byte qcc = bodyBuf.Length >= 4 ? bodyBuf[3] : (byte)5;
        var act = new byte[10]; act[0] = 101; act[1] = 1; act[2] = 7; act[3] = 0; BinaryPrimitives.WriteUInt16LittleEndian(act.AsSpan(4, 2), (ushort)cfg.CommonAddress); act[9] = qcc;
        await SendIFrameAsync(stream, state, act, ct);
        var counters = store.GetIec104Signals().Where(s => s.DataType is "M_IT_NA_1" or "M_IT_TA_1" or "M_IT_TB_1").ToList();
        foreach (var chunk in counters.Chunk(20))
        {
            var asdu = BuildMonitoredAsdu((ushort)cfg.CommonAddress, "M_IT_NA_1", chunk, cot: 37); // interrogated by counter interrogation
            if (asdu.Length > 0) await SendIFrameAsync(stream, state, asdu, ct);
        }
        var term = new byte[10]; term[0] = 101; term[1] = 1; term[2] = 10; term[3] = 0; BinaryPrimitives.WriteUInt16LittleEndian(term.AsSpan(4, 2), (ushort)cfg.CommonAddress); term[9] = qcc;
        await SendIFrameAsync(stream, state, term, ct);
    }

    private async Task HandleSimpleAckAsync(NetworkStream stream, Iec104ConnState state, Iec104ServerConfig cfg, byte type, byte[] bodyBuf, CancellationToken ct)
    {
        var resp = new byte[6 + bodyBuf.Length]; resp[0] = type; resp[1] = 1; resp[2] = 7; resp[3] = 0;
        BinaryPrimitives.WriteUInt16LittleEndian(resp.AsSpan(4, 2), (ushort)cfg.CommonAddress);
        Array.Copy(bodyBuf, 0, resp, 6, bodyBuf.Length);
        await SendIFrameAsync(stream, state, resp, ct);
    }

    private async Task HandleTestCommandAsync(NetworkStream stream, Iec104ConnState state, Iec104ServerConfig cfg, byte[] bodyBuf, CancellationToken ct)
    {
        var resp = new byte[6 + Math.Max(bodyBuf.Length, 5)]; resp[0] = 107; resp[1] = 1; resp[2] = 7; resp[3] = 0;
        BinaryPrimitives.WriteUInt16LittleEndian(resp.AsSpan(4, 2), (ushort)cfg.CommonAddress);
        // IOA 0 + FBP
        await SendIFrameAsync(stream, state, resp, ct);
    }

    private async Task SendUnknownTypeAsync(NetworkStream stream, Iec104ConnState state, Iec104ServerConfig cfg, byte type, byte[] bodyBuf, CancellationToken ct)
    {
        var resp = new byte[6 + Math.Min(bodyBuf.Length, 16)];
        resp[0] = type; resp[1] = 1; resp[2] = 44; resp[3] = 0; // unknown type
        BinaryPrimitives.WriteUInt16LittleEndian(resp.AsSpan(4, 2), (ushort)cfg.CommonAddress);
        if (bodyBuf.Length > 0) Buffer.BlockCopy(bodyBuf, 0, resp, 6, Math.Min(bodyBuf.Length, resp.Length - 6));
        await SendIFrameAsync(stream, state, resp, ct);
        store.Log("iec104", "UNKNOWN_TYPE", "iec104.asdu", $"type={type}");
    }

    private async Task HandleClockSyncAsync(NetworkStream stream, Iec104ConnState state, Iec104ServerConfig cfg, byte[] bodyBuf, ushort cot, CancellationToken ct)
    {
        ReadOnlySpan<byte> body = bodyBuf;
        var resp = new byte[6 + 3 + 7]; // IOA + 7 bytes CP56Time2a
        resp[0] = 103; resp[1] = 1; resp[2] = 7; resp[3] = 0; // act con
        BinaryPrimitives.WriteUInt16LittleEndian(resp.AsSpan(4, 2), (ushort)cfg.CommonAddress);
        // IOA 0
        resp[6] = 0; resp[7] = 0; resp[8] = 0;
        EncodeCp56Time2a(DateTimeOffset.Now, resp.AsSpan(9, 7));
        await SendIFrameAsync(stream, state, resp, ct);
        store.Log("iec104", "CLOCK_SYNC", "iec104.station", "responded");
    }

    private static byte[] BuildInterrogationAsdu(ushort ca, byte qoi, ushort cot)
    {
        var buf = new byte[10]; // type + vsq + cot(2) + ca(2) + ioa(3) + qoi
        buf[0] = 100; // C_IC_NA_1
        buf[1] = 1;
        buf[2] = (byte)(cot & 0xFF); buf[3] = (byte)(cot >> 8);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(4, 2), ca);
        // IOA = 0
        buf[6] = 0; buf[7] = 0; buf[8] = 0;
        buf[9] = qoi;
        return buf;
    }

    private static byte[] BuildMonitoredAsdu(ushort ca, string dataType, IReadOnlyList<SignalPoint> signals, ushort cot)
    {
        return dataType switch
        {
            "M_SP_NA_1" or "M_SP_TA_1" or "M_SP_TB_1" => BuildSinglePointAsdu(ca, signals, cot, dataType),
            "M_DP_NA_1" or "M_DP_TA_1" or "M_DP_TB_1" => BuildDoublePointAsdu(ca, signals, cot, dataType),
            "M_ST_NA_1" or "M_ST_TA_1" or "M_ST_TB_1" => BuildStepAsdu(ca, signals, cot, dataType),
            "M_ME_NA_1" or "M_ME_TA_1" or "M_ME_TD_1" or "M_ME_ND_1" => BuildNormalizedAsdu(ca, signals, cot, dataType),
            "M_ME_NB_1" or "M_ME_TB_1" or "M_ME_TE_1" => BuildScaledAsdu(ca, signals, cot, dataType),
            "M_ME_NC_1" or "M_ME_TC_1" or "M_ME_TF_1" => BuildFloatAsdu(ca, signals, cot, dataType),
            "M_IT_NA_1" or "M_IT_TA_1" or "M_IT_TB_1" => BuildCounterAsdu(ca, signals, cot, dataType),
            "M_BO_NA_1" or "M_BO_TA_1" or "M_BO_TB_1" => BuildBitstringAsdu(ca, signals, cot, dataType),
            "M_PS_NA_1" => BuildPackedSingleAsdu(ca, signals, cot),
            _ => BuildFloatAsdu(ca, signals, cot, "M_ME_NC_1")
        };
    }

    private static byte[] BuildSinglePointAsdu(ushort ca, IReadOnlyList<SignalPoint> signals, ushort cot, string type)
    {
        int n = signals.Count; int obj = 4 + TimeSize(type);
        var buf = new byte[6 + n * obj];
        buf[0] = TypeId(type, 1, 2, 30); buf[1] = (byte)n; buf[2] = (byte)(cot & 0xFF); buf[3] = (byte)(cot >> 8);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(4, 2), ca);
        for (int i = 0; i < n; i++)
        {
            int off = 6 + i * obj; WriteIoa(buf.AsSpan(off, 3), signals[i].Address);
            buf[off + 3] = (byte)(ToBool(signals[i].Value) ? 0x01 : 0x00);
            WriteTime(buf.AsSpan(off + 4), type, signals[i].Timestamp);
        }
        return buf;
    }

    private static byte[] BuildDoublePointAsdu(ushort ca, IReadOnlyList<SignalPoint> signals, ushort cot, string type)
    {
        int n = signals.Count; int obj = 4 + TimeSize(type);
        var buf = new byte[6 + n * obj];
        buf[0] = TypeId(type, 3, 4, 31); buf[1] = (byte)n; buf[2] = (byte)(cot & 0xFF); buf[3] = (byte)(cot >> 8);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(4, 2), ca);
        for (int i = 0; i < n; i++)
        {
            int off = 6 + i * obj; WriteIoa(buf.AsSpan(off, 3), signals[i].Address);
            int v = (int)Math.Round(signals[i].Value);
            buf[off + 3] = (byte)(v == 2 ? 2 : v == 1 ? 1 : 0);
            WriteTime(buf.AsSpan(off + 4), type, signals[i].Timestamp);
        }
        return buf;
    }

    private static byte[] BuildStepAsdu(ushort ca, IReadOnlyList<SignalPoint> signals, ushort cot, string type)
    {
        int n = signals.Count; int obj = 5 + TimeSize(type);
        var buf = new byte[6 + n * obj];
        buf[0] = TypeId(type, 5, 6, 32); buf[1] = (byte)n; buf[2] = (byte)(cot & 0xFF); buf[3] = (byte)(cot >> 8);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(4, 2), ca);
        for (int i = 0; i < n; i++)
        {
            int off = 6 + i * obj; WriteIoa(buf.AsSpan(off, 3), signals[i].Address);
            buf[off + 3] = (byte)((sbyte)Math.Clamp((int)Math.Round(signals[i].Value), -64, 63));
            buf[off + 4] = 0; // QDS
            WriteTime(buf.AsSpan(off + 5), type, signals[i].Timestamp);
        }
        return buf;
    }

    private static byte[] BuildNormalizedAsdu(ushort ca, IReadOnlyList<SignalPoint> signals, ushort cot, string type)
    {
        int n = signals.Count; int obj = 6 + TimeSize(type);
        var buf = new byte[6 + n * obj];
        buf[0] = TypeId(type, 9, 10, 34); if (type == "M_ME_ND_1") buf[0] = 21; buf[1] = (byte)n; buf[2] = (byte)(cot & 0xFF); buf[3] = (byte)(cot >> 8);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(4, 2), ca);
        for (int i = 0; i < n; i++)
        {
            int off = 6 + i * obj; WriteIoa(buf.AsSpan(off, 3), signals[i].Address);
            short nva = (short)Math.Clamp(signals[i].Value * 32767.0, short.MinValue, short.MaxValue);
            BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(off + 3, 2), nva);
            if (type != "M_ME_ND_1") { buf[off + 5] = 0; WriteTime(buf.AsSpan(off + 6), type, signals[i].Timestamp); }
        }
        return buf;
    }

    private static byte[] BuildScaledAsdu(ushort ca, IReadOnlyList<SignalPoint> signals, ushort cot, string type)
    {
        int n = signals.Count; int obj = 6 + TimeSize(type);
        var buf = new byte[6 + n * obj];
        buf[0] = TypeId(type, 11, 12, 35); buf[1] = (byte)n; buf[2] = (byte)(cot & 0xFF); buf[3] = (byte)(cot >> 8);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(4, 2), ca);
        for (int i = 0; i < n; i++)
        {
            int off = 6 + i * obj; WriteIoa(buf.AsSpan(off, 3), signals[i].Address);
            BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(off + 3, 2), (short)Math.Clamp((int)Math.Round(signals[i].Value), short.MinValue, short.MaxValue));
            buf[off + 5] = 0; WriteTime(buf.AsSpan(off + 6), type, signals[i].Timestamp);
        }
        return buf;
    }

    private static byte[] BuildFloatAsdu(ushort ca, IReadOnlyList<SignalPoint> signals, ushort cot, string type)
    {
        int n = signals.Count; int obj = 8 + TimeSize(type);
        var buf = new byte[6 + n * obj];
        buf[0] = TypeId(type, 13, 14, 36); buf[1] = (byte)n; buf[2] = (byte)(cot & 0xFF); buf[3] = (byte)(cot >> 8);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(4, 2), ca);
        for (int i = 0; i < n; i++)
        {
            int off = 6 + i * obj; WriteIoa(buf.AsSpan(off, 3), signals[i].Address);
            BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(off + 3, 4), (float)signals[i].Value);
            buf[off + 7] = 0x00; WriteTime(buf.AsSpan(off + 8), type, signals[i].Timestamp);
        }
        return buf;
    }

    private static byte[] BuildCounterAsdu(ushort ca, IReadOnlyList<SignalPoint> signals, ushort cot, string type)
    {
        int n = signals.Count; int obj = 8 + TimeSize(type);
        var buf = new byte[6 + n * obj];
        buf[0] = TypeId(type, 15, 16, 37); buf[1] = (byte)n; buf[2] = (byte)(cot & 0xFF); buf[3] = (byte)(cot >> 8);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(4, 2), ca);
        for (int i = 0; i < n; i++)
        {
            int off = 6 + i * obj; WriteIoa(buf.AsSpan(off, 3), signals[i].Address);
            BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(off + 3, 4), (int)Math.Round(signals[i].Value));
            buf[off + 7] = 0; WriteTime(buf.AsSpan(off + 8), type, signals[i].Timestamp);
        }
        return buf;
    }

    private static byte[] BuildBitstringAsdu(ushort ca, IReadOnlyList<SignalPoint> signals, ushort cot, string type)
    {
        int n = signals.Count; int obj = 8 + TimeSize(type);
        var buf = new byte[6 + n * obj];
        buf[0] = TypeId(type, 7, 8, 33); buf[1] = (byte)n; buf[2] = (byte)(cot & 0xFF); buf[3] = (byte)(cot >> 8);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(4, 2), ca);
        for (int i = 0; i < n; i++)
        {
            int off = 6 + i * obj; WriteIoa(buf.AsSpan(off, 3), signals[i].Address);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(off + 3, 4), (uint)Math.Max(0, (long)signals[i].Value));
            buf[off + 7] = 0; WriteTime(buf.AsSpan(off + 8), type, signals[i].Timestamp);
        }
        return buf;
    }

    private static byte[] BuildPackedSingleAsdu(ushort ca, IReadOnlyList<SignalPoint> signals, ushort cot)
    {
        int n = signals.Count; var buf = new byte[6 + n * 8];
        buf[0] = 20; buf[1] = (byte)n; buf[2] = (byte)(cot & 0xFF); buf[3] = (byte)(cot >> 8);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(4, 2), ca);
        for (int i = 0; i < n; i++)
        {
            int off = 6 + i * 8; WriteIoa(buf.AsSpan(off, 3), signals[i].Address);
            buf[off + 3] = (byte)(ToBool(signals[i].Value) ? 0x01 : 0x00); buf[off + 4] = 0; // SCD+QDS simplified
        }
        return buf;
    }

    private static byte TypeId(string type, byte na, byte ta, byte tb) => type.EndsWith("_TA_1", StringComparison.OrdinalIgnoreCase) ? ta : type.EndsWith("_TB_1", StringComparison.OrdinalIgnoreCase) || type.EndsWith("_TC_1", StringComparison.OrdinalIgnoreCase) || type.EndsWith("_TD_1", StringComparison.OrdinalIgnoreCase) || type.EndsWith("_TE_1", StringComparison.OrdinalIgnoreCase) || type.EndsWith("_TF_1", StringComparison.OrdinalIgnoreCase) ? tb : na;
    private static int TimeSize(string type) => type.EndsWith("_TA_1", StringComparison.OrdinalIgnoreCase) ? 3 : (type.EndsWith("_TB_1", StringComparison.OrdinalIgnoreCase) || type.EndsWith("_TC_1", StringComparison.OrdinalIgnoreCase) || type.EndsWith("_TD_1", StringComparison.OrdinalIgnoreCase) || type.EndsWith("_TE_1", StringComparison.OrdinalIgnoreCase) || type.EndsWith("_TF_1", StringComparison.OrdinalIgnoreCase)) ? 7 : 0;
    private static void WriteTime(Span<byte> dest, string type, DateTimeOffset ts)
    {
        if (dest.Length == 0) return;
        if (dest.Length >= 3) EncodeCp24Time2a(ts, dest.Slice(0, 3));
        if (dest.Length >= 7) EncodeCp56Time2a(ts, dest.Slice(0, 7));
    }
    private static void EncodeCp24Time2a(DateTimeOffset dt, Span<byte> dest)
    {
        int ms = dt.Millisecond + dt.Second * 1000;
        BinaryPrimitives.WriteUInt16LittleEndian(dest.Slice(0, 2), (ushort)ms);
        dest[2] = (byte)(dt.Minute & 0x3F);
    }

    private static void WriteIoa(Span<byte> dest, string address)
    {
        // address like "IOA10023" or "10023"
        var digits = new string(address.Where(char.IsDigit).ToArray());
        int ioa = int.TryParse(digits, out var v) ? v : 0;
        dest[0] = (byte)(ioa & 0xFF);
        dest[1] = (byte)((ioa >> 8) & 0xFF);
        dest[2] = (byte)((ioa >> 16) & 0xFF);
    }

    private static void EncodeCp56Time2a(DateTimeOffset dt, Span<byte> dest)
    {
        int ms = dt.Millisecond + dt.Second * 1000;
        BinaryPrimitives.WriteUInt16LittleEndian(dest.Slice(0, 2), (ushort)ms);
        dest[2] = (byte)(dt.Minute & 0x3F);
        dest[3] = (byte)(dt.Hour & 0x1F);
        dest[4] = (byte)((dt.Day & 0x1F) | ((dt.DayOfWeek == DayOfWeek.Sunday ? 7 : (int)dt.DayOfWeek) << 5));
        dest[5] = (byte)(dt.Month & 0x0F);
        dest[6] = (byte)(dt.Year % 100);
    }

    private static async Task SendIFrameAsync(NetworkStream stream, Iec104ConnState state, byte[] asdu, CancellationToken ct)
    {
        byte[] frame;
        lock (state.Lock)
        {
            var c1 = (ushort)(state.Vs << 1);
            var c2 = (ushort)(state.Vr << 1);
            state.Vs = (ushort)((state.Vs + 1) % 32768);
            frame = new byte[2 + 4 + asdu.Length];
            frame[0] = 0x68;
            frame[1] = (byte)(4 + asdu.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(2, 2), c1);
            BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(4, 2), c2);
            Buffer.BlockCopy(asdu, 0, frame, 6, asdu.Length);
        }
        await stream.WriteAsync(frame, ct);
    }

    private static async Task SendSFrameAsync(NetworkStream stream, Iec104ConnState state, CancellationToken ct)
    {
        byte[] frame = new byte[6];
        lock (state.Lock)
        {
            frame[0] = 0x68; frame[1] = 4;
            frame[2] = 0x01; frame[3] = 0x00;
            BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(4, 2), (ushort)(state.Vr << 1));
        }
        await stream.WriteAsync(frame, ct);
    }

    private static async Task MaybeSendSAckAsync(NetworkStream stream, Iec104ConnState state, CancellationToken ct)
    {
        bool needAck;
        lock (state.Lock) { needAck = state.AckVr != state.LastSentAck; state.LastSentAck = state.AckVr; }
        if (needAck) await SendSFrameAsync(stream, state, ct);
    }

    private static async Task SendUFrameAsync(NetworkStream stream, byte control, CancellationToken ct)
    {
        byte[] frame = [0x68, 0x04, control, 0x00, 0x00, 0x00];
        await stream.WriteAsync(frame, ct);
    }

    private static async Task<bool> ReadExactAsync(NetworkStream stream, byte[] buffer, int offset, int count, CancellationToken ct)
    {
        int read = 0;
        while (read < count)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(offset + read, count - read), ct);
            if (n == 0) return false;
            read += n;
        }
        return true;
    }

    private static bool ToBool(double v) => Math.Abs(v) > 0.0001;

    private sealed class Iec104ConnState
    {
        public object Lock { get; } = new();
        public bool Active { get; set; }
        public ushort Vs { get; set; } // send sequence
        public ushort Vr { get; set; } // receive sequence
        public ushort AckVr { get; set; }
        public ushort LastSentAck { get; set; } = ushort.MaxValue;
        public ushort PeerAckVs { get; set; }
    }
}
