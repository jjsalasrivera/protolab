using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using ProtocolLab.Api.Core.Configuration;
using ProtocolLab.Api.Core.Models;
using ProtocolLab.Api.Core.Signals;

namespace ProtocolLab.Api.Protocols.Dnp3;

/// <summary>
/// Minimal DNP3 TCP outstation for local simulation (functional subset).
/// Supports: link-layer frames over TCP, Read (Class 0/1/2/3 and by range), Direct Operate / Select / Operate
/// for Binary Output (CROB g12v1) and Analog Output (g41v2), and Write g20v2 (counter) not required.
/// Not a full DNP3 stack/certification; intended for local integration testing.
/// </summary>
public sealed class Dnp3Server(ISignalStore store, AppConfig config, ILogger<Dnp3Server> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var cfg = config.Server.Dnp3;
        if (!cfg.Enabled) { logger.LogInformation("DNP3 server disabled"); return; }

        var listener = new TcpListener(IPAddress.Parse(cfg.Host), cfg.Port);
        listener.Start();
        logger.LogInformation("DNP3 listening on {Host}:{Port} (master={Master} outstation={Outstation})", cfg.Host, cfg.Port, cfg.MasterAddress, cfg.OutstationAddress);
        store.Log("dnp3", "LISTEN", "dnp3.server", $"{cfg.Host}:{cfg.Port} master={cfg.MasterAddress} outstation={cfg.OutstationAddress}");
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

    private async Task HandleClientAsync(TcpClient client, Dnp3ServerConfig cfg, CancellationToken ct)
    {
        var ep = client.Client.RemoteEndPoint?.ToString() ?? "unknown";
        store.Log("dnp3", "CONNECT", "dnp3.client", ep);
        var state = new Dnp3State();
        using (client)
        using (var stream = client.GetStream())
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    var frame = await ReadFrameAsync(stream, ct);
                    if (frame == null) break;
                    foreach (var resp in HandleFrame(frame, cfg, state))
                        await stream.WriteAsync(resp, ct);
                }
            }
            catch (OperationCanceledException) { }
            catch (IOException) { }
            catch (Exception ex) { logger.LogDebug(ex, "DNP3 client error {Endpoint}", ep); }
        }
        store.Log("dnp3", "DISCONNECT", "dnp3.client", ep);
    }

    private static async Task<byte[]?> ReadFrameAsync(NetworkStream stream, CancellationToken ct)
    {
        var header = new byte[10];
        if (!await ReadExactAsync(stream, header, 0, 10, ct)) return null;
        if (header[0] != 0x05 || header[1] != 0x64) return null;
        if (Crc16(header, 0, 8) != BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(8, 2))) return null;
        int len = header[2]; // bytes from ctrl to end of user data
        int userDataLen = len - 5;
        if (userDataLen < 0 || userDataLen > 250) return null;
        int dataBlocks = (userDataLen + 15) / 16;
        int remaining = userDataLen + dataBlocks * 2;
        var rest = new byte[remaining];
        if (remaining > 0 && !await ReadExactAsync(stream, rest, 0, remaining, ct)) return null;
        var frame = new byte[10 + remaining];
        Buffer.BlockCopy(header, 0, frame, 0, 10);
        Buffer.BlockCopy(rest, 0, frame, 10, remaining);
        return frame;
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

    private List<byte[]> HandleFrame(byte[] frame, Dnp3ServerConfig cfg, Dnp3State state)
    {
        var result = new List<byte[]>();
        int len = frame[2];
        byte ctrl = frame[3];
        ushort dst = BinaryPrimitives.ReadUInt16LittleEndian(frame.AsSpan(4, 2));
        ushort src = BinaryPrimitives.ReadUInt16LittleEndian(frame.AsSpan(6, 2));
        int userDataLen = len - 5;
        var userData = new byte[Math.Max(0, userDataLen)];
        int srcPos = 10; int dstPos = 0; int remaining = userDataLen;
        while (remaining > 0 && srcPos + 2 <= frame.Length)
        {
            int chunk = Math.Min(16, remaining);
            if (srcPos + chunk + 2 > frame.Length) break;
            Buffer.BlockCopy(frame, srcPos, userData, dstPos, chunk);
            srcPos += chunk + 2; dstPos += chunk; remaining -= chunk;
        }

        bool primary = (ctrl & 0x40) != 0;
        if (!primary) return result;
        int func = ctrl & 0x0F;

        if (func == 0) { result.Add(BuildLinkFrame(0x00, src, (ushort)cfg.OutstationAddress, Array.Empty<byte>())); return result; } // reset link -> ack
        if (func == 9) { result.Add(BuildLinkFrame(0x0B, src, (ushort)cfg.OutstationAddress, Array.Empty<byte>())); return result; } // req link status
        if (func != 4 && func != 3) return result; // only unconfirmed user data / confirmed user data
        if (userData.Length < 2) return result;

        byte transport = userData[0];
        var app = userData.Skip(1).ToArray();
        if (app.Length < 2) return result;
        byte appCtrl = app[0];
        byte appFunc = app[1];
        byte seq = (byte)(appCtrl & 0x0F);
        var objects = app.Length > 2 ? app.Skip(2).ToArray() : Array.Empty<byte>();
        store.Log("dnp3", "RX", "dnp3.app", $"func=0x{appFunc:X2} seq={seq} len={objects.Length}");

        byte[]? appResponse = appFunc switch
        {
            0x01 => BuildReadResponse(seq, objects),
            0x02 => BuildWriteResponse(seq, objects), // write
            0x03 => BuildSelectResponse(seq, objects, true),
            0x04 => BuildOperateResponse(seq, objects, true),
            0x05 => BuildOperateResponse(seq, objects, true),
            0x06 => ExecuteNoAck(seq, objects),
            0x07 => BuildNullResponse(seq, 0x81), // freeze
            0x08 => BuildNullResponse(seq, 0x81), // freeze no ack
            0x09 => BuildReadResponse(seq, objects), // freeze clear (respond with read)
            0x12 => BuildDelayMeasureResponse(seq),
            0x13 => new byte[] { (byte)(0x00 | seq), 0x81, 0x00, 0x00 }, // warm restart (ack only)
            0x14 => BuildSimpleResponse(seq, 0x81, new byte[] { 0x3C, 0x02, 0x06 }), // enable unsolicited
            0x15 => BuildSimpleResponse(seq, 0x81, new byte[] { 0x3C, 0x02, 0x06 }), // disable unsolicited
            0x18 => BuildNullResponse(seq, 0x81), // stop app
            _ => new byte[] { (byte)(0x00 | seq), 0x82, 0x01, 0x00 } // FUNC_NOT_SUPPORTED
        };

        if (appResponse != null)
        {
            var user = PrependTransport(appResponse, state);
            result.Add(BuildLinkFrame(0x44, src, (ushort)cfg.OutstationAddress, user)); // DIR=1 PRM=1 FC=4
        }
        return result;
    }

    private byte[] PrependTransport(byte[] app, Dnp3State state)
    {
        byte transport = (byte)(0xC0 | (state.TransportSeq & 0x3F));
        state.TransportSeq = (byte)((state.TransportSeq + 1) & 0x3F);
        var buf = new byte[1 + app.Length]; buf[0] = transport; Buffer.BlockCopy(app, 0, buf, 1, app.Length); return buf;
    }

    private byte[] BuildReadResponse(byte seq, byte[] objects)
    {
        // Parse requested objects; if class0/class1/2/3 or empty -> return all known points
        var resp = new List<byte> { (byte)(0x00 | seq), 0x81, 0x00, 0x00 }; // app ctrl, RESPONSE, IIN=0,0
        bool any = false;
        int i = 0;
        while (i + 3 <= objects.Length)
        {
            byte g = objects[i++]; byte v = objects[i++]; byte q = objects[i++];
            if (q == 0x06) { /* all objects, no range */ }
            else if (q == 0x00 || q == 0x01)
            {
                if (i + 2 > objects.Length) break;
                int start = objects[i++]; int stop = objects[i++]; // 1-byte start/stop
            }
            else if (q == 0x07 || q == 0x08)
            {
                if (i + 2 > objects.Length) break;
                int count = q == 0x07 ? (objects[i++] | (objects[i++] << 8)) : 1;
            }
            any = true;
            AppendGroup(resp, g, v);
        }
        if (!any)
        {
            AppendAllPoints(resp);
        }
        return resp.ToArray();
    }

    private byte[]? ExecuteNoAck(byte seq, byte[] objects)
    {
        _ = BuildOperateResponse(seq, objects, true);
        return null;
    }

    private byte[] BuildWriteResponse(byte seq, byte[] objects)
    {
        // Accept common write objects for time/analog output attrs by echoing response OK (simplified)
        // g50v1 time and date (not fully applied), others ignored.
        store.Log("dnp3", "WRITE", "dnp3.app", $"len={objects.Length}");
        return new byte[] { (byte)(0x00 | seq), 0x81, 0x00, 0x00 };
    }

    private void AppendGroup(List<byte> resp, byte g, byte v)
    {
        switch (g)
        {
            case 60: // class
                AppendAllPoints(resp); break;
            case 1: AppendBinaryInputs(resp); break;
            case 10: AppendBinaryOutputs(resp, true); break; // binary output status
            case 12: AppendBinaryOutputs(resp, false); break;
            case 20: AppendCounters(resp); break;
            case 30: AppendAnalogInputs(resp); break;
            case 40: AppendAnalogOutputs(resp); break;
            default: AppendAllPoints(resp); break;
        }
    }

    private void AppendAllPoints(List<byte> resp)
    {
        AppendBinaryInputs(resp);
        AppendBinaryOutputs(resp, true);
        AppendCounters(resp);
        AppendAnalogInputs(resp);
        AppendAnalogOutputs(resp);
    }

    private void AppendBinaryInputs(List<byte> resp)
    {
        var pts = store.GetByProtocol("dnp3").Where(s => s.Dnp3?.Group == "binary_input").OrderBy(s => s.Dnp3!.Index).ToList();
        if (pts.Count == 0) return;
        // g1v2 (binary input with flags), range 8-bit start/stop
        resp.AddRange(new byte[] { 1, 2, 0x00, (byte)pts.First().Dnp3!.Index, (byte)pts.Last().Dnp3!.Index });
        foreach (var p in pts) resp.AddRange(new byte[] { (byte)(ToBool(p.Value) ? 0x81 : 0x01) }); // flags: online + state
    }

    private void AppendBinaryOutputs(List<byte> resp, bool status)
    {
        var pts = store.GetByProtocol("dnp3").Where(s => s.Dnp3?.Group == "binary_output").OrderBy(s => s.Dnp3!.Index).ToList();
        if (pts.Count == 0) return;
        if (status)
        {
            resp.AddRange(new byte[] { 10, 2, 0x00, (byte)pts.First().Dnp3!.Index, (byte)pts.Last().Dnp3!.Index });
            foreach (var p in pts) resp.AddRange(new byte[] { (byte)(ToBool(p.Value) ? 0x81 : 0x01) });
        }
    }

    private void AppendCounters(List<byte> resp)
    {
        var pts = store.GetByProtocol("dnp3").Where(s => s.Dnp3?.Group == "counter").OrderBy(s => s.Dnp3!.Index).ToList();
        if (pts.Count == 0) return;
        resp.AddRange(new byte[] { 20, 6, 0x00, (byte)pts.First().Dnp3!.Index, (byte)pts.Last().Dnp3!.Index }); // g20v6 32-bit with flag
        foreach (var p in pts) { resp.Add(0x01); var b = new byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(b, (uint)Math.Max(0, (long)p.Value)); resp.AddRange(b); }
    }

    private void AppendAnalogInputs(List<byte> resp)
    {
        var pts = store.GetByProtocol("dnp3").Where(s => s.Dnp3?.Group == "analog_input").OrderBy(s => s.Dnp3!.Index).ToList();
        if (pts.Count == 0) return;
        resp.AddRange(new byte[] { 30, 5, 0x00, (byte)pts.First().Dnp3!.Index, (byte)pts.Last().Dnp3!.Index }); // g30v5 float64 with flag
        foreach (var p in pts) { resp.Add(0x01); var b = new byte[4]; BinaryPrimitives.WriteSingleLittleEndian(b, (float)p.Value); resp.AddRange(b); }
    }

    private void AppendAnalogOutputs(List<byte> resp)
    {
        var pts = store.GetByProtocol("dnp3").Where(s => s.Dnp3?.Group == "analog_output").OrderBy(s => s.Dnp3!.Index).ToList();
        if (pts.Count == 0) return;
        resp.AddRange(new byte[] { 40, 2, 0x00, (byte)pts.First().Dnp3!.Index, (byte)pts.Last().Dnp3!.Index }); // g40v2 16-bit
        foreach (var p in pts) { resp.Add(0x01); var b = new byte[2]; BinaryPrimitives.WriteInt16LittleEndian(b, (short)Math.Clamp((int)Math.Round(p.Value), short.MinValue, short.MaxValue)); resp.AddRange(b); }
    }

    private byte[] BuildSelectResponse(byte seq, byte[] objects, bool select)
    {
        var resp = new List<byte> { (byte)(0x00 | seq), 0x81, 0x00, 0x00 };
        // echo objects back with status success (simplified: copy objects and set CROB status in response form)
        int i = 0;
        while (i + 3 <= objects.Length)
        {
            byte g = objects[i]; byte v = objects[i + 1]; byte q = objects[i + 2];
            resp.Add(g); resp.Add(v); resp.Add(q);
            i += 3;
            if (q == 0x17 || q == 0x28) // 8-bit index/count prefix, 1 byte size
            {
                if (i >= objects.Length) break;
                int count = objects[i]; resp.Add(objects[i]); i++;
                for (int n = 0; n < count && i < objects.Length; n++)
                {
                    resp.Add(objects[i++]); // index
                    // copy object payload based on group
                    int objSize = ObjectSize(g, v);
                    for (int k = 0; k < objSize && i < objects.Length; k++) resp.Add(objects[i++]);
                    // for select response (g12v1 echo) status is last byte already; for operate response also
                }
            }
            else break;
        }
        if (resp.Count == 4) resp.AddRange(objects); // fallback echo
        return resp.ToArray();
    }

    private byte[] BuildOperateResponse(byte seq, byte[] objects, bool apply)
    {
        // parse and apply CROB / analog output
        int i = 0;
        while (i + 3 <= objects.Length)
        {
            byte g = objects[i++]; byte v = objects[i++]; byte q = objects[i++];
            if (q == 0x17 || q == 0x28)
            {
                if (i >= objects.Length) break;
                int count = objects[i++];
                for (int n = 0; n < count && i < objects.Length; n++)
                {
                    int index = objects[i++];
                    if (g == 12 && v == 1 && i + 10 <= objects.Length + 1) // CROB: code(1),count(1),on(4),off(4),status(1)
                    {
                        byte code = objects[i]; /*count*/; uint on = BinaryPrimitives.ReadUInt32LittleEndian(objects.AsSpan(i + 2, 4)); uint off = BinaryPrimitives.ReadUInt32LittleEndian(objects.AsSpan(i + 6, 4)); byte status = objects[i + 10 - 1];
                        bool latchOn = (code & 0x03) == 0x03 || code == 0x41; // LATCH_ON or pulse on
                        bool latchOff = (code & 0x03) == 0x04 || code == 0x81;
                        double val = latchOn ? 1 : latchOff ? 0 : (on > 0 ? 1 : 0);
                        if (apply) { store.TryWriteFromDnp3("binary_output", (ushort)index, val, "dnp3"); store.TryWriteFromDnp3("binary_input", (ushort)index, val, "dnp3"); }
                        i += 11;
                    }
                    else if (g == 41 && (v == 1 || v == 2 || v == 4))
                    {
                        int sz = v == 1 ? 5 : v == 2 ? 3 : 5; // includes status
                        if (i + sz > objects.Length) break;
                        double val = v switch
                        {
                            1 => BinaryPrimitives.ReadInt32LittleEndian(objects.AsSpan(i, 4)),
                            2 => BinaryPrimitives.ReadInt16LittleEndian(objects.AsSpan(i, 2)),
                            4 => BinaryPrimitives.ReadSingleLittleEndian(objects.AsSpan(i, 4)),
                            _ => 0
                        };
                        if (apply) store.TryWriteFromDnp3("analog_output", (ushort)index, val, "dnp3");
                        i += sz;
                    }
                    else
                    {
                        // unknown: skip minimally
                        break;
                    }
                }
            }
            else break;
        }
        // response: echo objects with status 0
        return BuildSelectResponse(seq, objects, false);
    }

    private static int ObjectSize(byte g, byte v)
    {
        if (g == 12 && v == 1) return 11; // CROB
        if (g == 41 && v == 1) return 5;
        if (g == 41 && v == 2) return 3;
        if (g == 41 && v == 4) return 5;
        return 1;
    }

    private static byte[] BuildNullResponse(byte seq, byte func) => new byte[] { (byte)(0x00 | seq), func, 0x00, 0x00 };
    private static byte[] BuildSimpleResponse(byte seq, byte func, byte[] payload) { var b = new byte[4 + payload.Length]; b[0] = (byte)(0x00 | seq); b[1] = func; b[2] = 0; b[3] = 0; Buffer.BlockCopy(payload, 0, b, 4, payload.Length); return b; }
    private static byte[] BuildDelayMeasureResponse(byte seq) => new byte[] { (byte)(0x00 | seq), 0x81, 0x00, 0x00, 0x34, 0x01, 0x07, 0x01, 0x00, 0x00 }; // g52v2 coarse delay 0ms
    private static byte[] BuildEnableUnsolicitedResponse(byte seq, bool enable) => BuildNullResponse(seq, 0x81);

    private static byte[] BuildLinkFrame(byte ctrl, ushort dst, ushort src, byte[] userData)
    {
        int len = 5 + userData.Length;
        int dataBlocks = (userData.Length + 15) / 16;
        var frame = new List<byte>(10 + userData.Length + dataBlocks * 2);
        frame.Add(0x05); frame.Add(0x64); frame.Add((byte)len); frame.Add(ctrl);
        var d = new byte[2]; BinaryPrimitives.WriteUInt16LittleEndian(d, dst); frame.AddRange(d);
        var s = new byte[2]; BinaryPrimitives.WriteUInt16LittleEndian(s, src); frame.AddRange(s);
        var hdr = frame.ToArray();
        var crc = Crc16(hdr, 0, 8);
        frame.Add((byte)(crc & 0xFF)); frame.Add((byte)(crc >> 8));
        int pos = 0;
        while (pos < userData.Length)
        {
            int chunk = Math.Min(16, userData.Length - pos);
            for (int i = 0; i < chunk; i++) frame.Add(userData[pos + i]);
            var blockCrc = Crc16Block(userData, pos, chunk);
            frame.Add((byte)(blockCrc & 0xFF)); frame.Add((byte)(blockCrc >> 8));
            pos += chunk;
        }
        if (userData.Length == 0) { /* no data blocks */ }
        return frame.ToArray();
    }

    private static ushort Crc16Block(byte[] buf, int offset, int count)
    {
        ushort crc = 0x0000;
        for (int i = 0; i < count; i++)
        {
            crc ^= buf[offset + i];
            for (int b = 0; b < 8; b++) crc = (crc & 1) != 0 ? (ushort)((crc >> 1) ^ 0xA6BC) : (ushort)(crc >> 1);
        }
        return (ushort)~crc;
    }

    private static ushort Crc16(byte[] buf, int offset, int count)
    {
        ushort crc = 0x0000;
        for (int i = 0; i < count; i++)
        {
            crc ^= buf[offset + i];
            for (int b = 0; b < 8; b++) crc = (crc & 1) != 0 ? (ushort)((crc >> 1) ^ 0xA6BC) : (ushort)(crc >> 1);
        }
        return (ushort)~crc;
    }

    private static bool ToBool(double value) => Math.Abs(value) > 0.0001;
    private sealed class Dnp3State { public byte TransportSeq; }
}
