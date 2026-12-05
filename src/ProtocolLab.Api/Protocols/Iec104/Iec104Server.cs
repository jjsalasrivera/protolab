using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

using ProtocolLab.Api.Core.Configuration;
using ProtocolLab.Api.Core.Models;
using ProtocolLab.Api.Core.Signals;

namespace ProtocolLab.Api.Protocols.Iec104;

/// <summary>
/// Minimal IEC 60870-5-104 server (controlled station) for local simulation.
/// Subset: STARTDT/STOPDT/TESTFR, interrogation (C_IC_NA_1), periodic/spontaneous updates
/// for M_SP_NA_1, M_DP_NA_1, M_ME_NC_1, and basic commands C_SC_NA_1/C_DC_NA_1/C_SE_NC_1.
/// Not a full standard implementation; intended for local driver testing.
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
        while (await timer.WaitForNextTickAsync(ct))
        {
            bool active;
            lock (state.Lock) active = state.Active;
            if (!active) continue;

            // send periodic updates for monitored signals
            var signals = store.GetIec104Signals().ToList();
            if (signals.Count == 0) continue;
            foreach (var group in signals.GroupBy(s => s.DataType))
            {
                foreach (var chunk in group.Chunk(20))
                {
                    var frame = BuildMonitoredAsdu((ushort)cfg.CommonAddress, group.Key, chunk, cot: 3); // periodic
                    if (frame.Length > 0)
                        await SendIFrameAsync(stream, state, frame, ct);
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
            case 45: // C_SC_NA_1 single command
            case 46: // C_DC_NA_1 double command
            case 48: // C_SE_NC_1 setpoint float
                await HandleCommandAsync(stream, state, cfg, type, asduBuf[6..], cot, ct);
                break;
            case 103: // C_CS_NA_1 clock sync
                await HandleClockSyncAsync(stream, state, cfg, asduBuf[6..], cot, ct);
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
        double value = 0;
        if (type == 45 && body.Length >= 4) value = (body[3] & 0x01);
        else if (type == 46 && body.Length >= 4) value = (body[3] & 0x03); // 1=off,2=on
        else if (type == 48 && body.Length >= 8) value = BitConverter.ToSingle(body.Slice(3, 4));

        store.TryWriteFromIec104(ioa, value);
        store.Log("iec104", "COMMAND", $"iec104.ioa.{ioa}", $"type={type} value={value}");

        // Positive act con (mirror)
        var resp = new byte[6 + body.Length];
        resp[0] = type;
        resp[1] = 1; // sq=0, num=1
        resp[2] = 7; resp[3] = 0; // COT act con
        BinaryPrimitives.WriteUInt16LittleEndian(resp.AsSpan(4, 2), (ushort)cfg.CommonAddress);
        body.CopyTo(resp.AsSpan(6));
        await SendIFrameAsync(stream, state, resp, ct);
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
        // one ASDU per type, SQ=0, one object per IOA
        return dataType switch
        {
            "M_SP_NA_1" => BuildSinglePointAsdu(ca, signals, cot),
            "M_DP_NA_1" => BuildDoublePointAsdu(ca, signals, cot),
            "M_ME_NC_1" => BuildFloatAsdu(ca, signals, cot),
            _ => BuildFloatAsdu(ca, signals, cot) // fallback
        };
    }

    private static byte[] BuildSinglePointAsdu(ushort ca, IReadOnlyList<SignalPoint> signals, ushort cot)
    {
        int n = signals.Count;
        var buf = new byte[6 + n * 4]; // IOA(3)+SIQ(1)
        buf[0] = 1; buf[1] = (byte)n; buf[2] = (byte)(cot & 0xFF); buf[3] = (byte)(cot >> 8);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(4, 2), ca);
        for (int i = 0; i < n; i++)
        {
            int off = 6 + i * 4;
            WriteIoa(buf.AsSpan(off, 3), signals[i].Address);
            buf[off + 3] = (byte)(ToBool(signals[i].Value) ? 0x01 : 0x00); // SIQ
        }
        return buf;
    }

    private static byte[] BuildDoublePointAsdu(ushort ca, IReadOnlyList<SignalPoint> signals, ushort cot)
    {
        int n = signals.Count;
        var buf = new byte[6 + n * 4];
        buf[0] = 3; buf[1] = (byte)n; buf[2] = (byte)(cot & 0xFF); buf[3] = (byte)(cot >> 8);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(4, 2), ca);
        for (int i = 0; i < n; i++)
        {
            int off = 6 + i * 4;
            WriteIoa(buf.AsSpan(off, 3), signals[i].Address);
            int v = (int)Math.Round(signals[i].Value);
            buf[off + 3] = (byte)(v == 2 ? 2 : v == 1 ? 1 : 0); // DIQ: 0 indet,1 off,2 on,3 indet
        }
        return buf;
    }

    private static byte[] BuildFloatAsdu(ushort ca, IReadOnlyList<SignalPoint> signals, ushort cot)
    {
        int n = signals.Count;
        var buf = new byte[6 + n * 8]; // IOA(3)+float(4)+QDS(1)
        buf[0] = 13; buf[1] = (byte)n; buf[2] = (byte)(cot & 0xFF); buf[3] = (byte)(cot >> 8);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(4, 2), ca);
        for (int i = 0; i < n; i++)
        {
            int off = 6 + i * 8;
            WriteIoa(buf.AsSpan(off, 3), signals[i].Address);
            BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(off + 3, 4), (float)signals[i].Value);
            buf[off + 7] = 0x00; // QDS good
        }
        return buf;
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
