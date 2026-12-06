using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using ProtocolLab.Api.Core.Configuration;
using ProtocolLab.Api.Core.Models;
using ProtocolLab.Api.Core.Signals;

namespace ProtocolLab.Api.Protocols.Modbus;

/// <summary>
/// Modbus TCP server for local simulation (expanded subset).
/// Supports: FC01/02/03/04 Read Coils/Discrete Inputs/Holding/Input Registers,
/// FC05/06 Write Single Coil/Register, FC15/16 Write Multiple Coils/Registers,
/// FC22 Mask Write Register, FC23 Read/Write Multiple Registers,
/// FC08 Diagnostics (subfunction 0x0000 Return Query Data), FC17 Report Server ID.
/// Proper exception codes: 01 illegal function, 02 illegal data address, 03 illegal data value.
/// </summary>
public sealed class ModbusTcpServer(ISignalStore store, AppConfig config, ILogger<ModbusTcpServer> logger) : BackgroundService, IModbusTcpServer
{
    private sealed class ModbusException : Exception
    {
        public byte Code { get; }
        public ModbusException(byte code) : base($"Modbus exception {code}") { Code = code; }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var host = config.Server.Modbus.Host;
        var port = config.Server.Modbus.Port;
        var listener = new TcpListener(IPAddress.Parse(host), port);
        listener.Start();
        logger.LogInformation("Modbus TCP listening on {Host}:{Port}", host, port);
        store.Log("modbus", "LISTEN", "modbus.server", $"{host}:{port}");

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(stoppingToken);
                _ = Task.Run(() => HandleClientAsync(client, stoppingToken), stoppingToken);
            }
        }
        catch (OperationCanceledException) { }
        finally { listener.Stop(); }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        var endpoint = client.Client.RemoteEndPoint?.ToString() ?? "unknown";
        logger.LogInformation("Modbus client connected: {Endpoint}", endpoint);
        store.Log("modbus", "CONNECT", "modbus.client", endpoint);
        try
        {
            using (client)
            using (var stream = client.GetStream())
            {
                var header = new byte[7];
                while (!ct.IsCancellationRequested)
                {
                    if (!await ReadExactAsync(stream, header, ct)) break;
                    var length = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(4, 2)); // unitId+pdu
                    if (length < 2 || length > 260) break;
                    var pdu = new byte[length - 1];
                    if (!await ReadExactAsync(stream, pdu, ct)) break;

                    var transactionId = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(0, 2));
                    var protocolId = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(2, 2));
                    var unitId = header[6];
                    var function = pdu[0];

                    byte[] responsePdu;
                    try
                    {
                        responsePdu = HandlePdu(function, pdu);
                        store.Log("modbus", "RX", "modbus.pdu", $"uid={unitId} fc={function} len={pdu.Length}");
                    }
                    catch (ModbusException mex)
                    {
                        responsePdu = [(byte)(function | 0x80), mex.Code];
                    }
                    catch (Exception ex)
                    {
                        logger.LogWarning(ex, "Modbus PDU error");
                        responsePdu = [(byte)(function | 0x80), 0x04];
                    }

                    var respHeader = new byte[7];
                    BinaryPrimitives.WriteUInt16BigEndian(respHeader.AsSpan(0, 2), transactionId);
                    BinaryPrimitives.WriteUInt16BigEndian(respHeader.AsSpan(2, 2), protocolId);
                    BinaryPrimitives.WriteUInt16BigEndian(respHeader.AsSpan(4, 2), (ushort)(1 + responsePdu.Length));
                    respHeader[6] = unitId;
                    await stream.WriteAsync(respHeader, ct);
                    await stream.WriteAsync(responsePdu, ct);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        finally
        {
            store.Log("modbus", "DISCONNECT", "modbus.client", endpoint);
            logger.LogInformation("Modbus client disconnected: {Endpoint}", endpoint);
        }
    }

    private static async Task<bool> ReadExactAsync(NetworkStream stream, byte[] buffer, CancellationToken ct)
    {
        int read = 0;
        while (read < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(read, buffer.Length - read), ct);
            if (n == 0) return false;
            read += n;
        }
        return true;
    }

    private byte[] HandlePdu(byte function, byte[] pdu)
    {
        var data = new ReadOnlySpan<byte>(pdu, 1, pdu.Length - 1);
        return function switch
        {
            0x01 => ReadBits(function, data, "coil"),
            0x02 => ReadBits(function, data, "discrete_input"),
            0x03 => ReadRegisters(function, data, "holding_register"),
            0x04 => ReadRegisters(function, data, "input_register"),
            0x05 => WriteSingleCoil(data),
            0x06 => WriteSingleRegister(data),
            0x08 => Diagnostics(function, data),
            0x0F => WriteMultipleCoils(data),
            0x10 => WriteMultipleRegisters(data),
            0x11 => ReportServerId(),
            0x16 => MaskWriteRegister(data),
            0x17 => ReadWriteMultipleRegisters(function, data),
            _ => throw new ModbusException(0x01)
        };
    }

    private byte[] ReadBits(byte function, ReadOnlySpan<byte> data, string area)
    {
        if (data.Length < 4) throw new ModbusException(0x03);
        var start = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(0, 2));
        var count = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(2, 2));
        if (count < 1 || count > 2000) throw new ModbusException(0x03);
        var byteCount = (count + 7) / 8;
        var response = new byte[2 + byteCount];
        response[0] = function;
        response[1] = (byte)byteCount;
        for (int i = 0; i < count; i++)
        {
            var signal = store.FindModbusSignal(area, (ushort)(start + i));
            if (signal != null && ToBool(signal.Value)) response[2 + (i / 8)] |= (byte)(1 << (i % 8));
        }
        return response;
    }

    private byte[] ReadRegisters(byte function, ReadOnlySpan<byte> data, string area)
    {
        if (data.Length < 4) throw new ModbusException(0x03);
        var start = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(0, 2));
        var count = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(2, 2));
        if (count < 1 || count > 125) throw new ModbusException(0x03);
        var response = new byte[2 + count * 2];
        response[0] = function;
        response[1] = (byte)(count * 2);
        for (int i = 0; i < count; i++)
        {
            ushort addr = (ushort)(start + i);
            var regValue = ReadRegisterValue(area, addr);
            BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(2 + i * 2, 2), regValue);
        }
        return response;
    }

    private ushort ReadRegisterValue(string area, ushort addr)
    {
        var exact = store.FindModbusSignal(area, addr);
        if (exact != null) return EncodeSignalRegister(exact, 0);

        // support float32 mapped at addr as 2 registers
        var prev = store.FindModbusSignal(area, (ushort)(addr - 1));
        if (prev != null && string.Equals(prev.Modbus?.DataType, "float32", StringComparison.OrdinalIgnoreCase))
            return EncodeSignalRegister(prev, 1);

        // unknown address returns 0 (common simulator behavior)
        return 0;
    }

    private static ushort EncodeSignalRegister(SignalPoint signal, int wordOffset)
    {
        var type = signal.Modbus?.DataType ?? "uint16";
        if (string.Equals(type, "float32", StringComparison.OrdinalIgnoreCase))
        {
            var bytes = new byte[4];
            BinaryPrimitives.WriteSingleBigEndian(bytes, (float)signal.Value); // AB CD
            if (wordOffset == 0) return BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(0, 2));
            if (wordOffset == 1) return BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(2, 2));
        }
        return type.ToLowerInvariant() switch
        {
            "uint16" => (ushort)Math.Clamp((int)Math.Round(signal.Value), ushort.MinValue, ushort.MaxValue),
            "int16" => unchecked((ushort)(short)Math.Clamp((int)Math.Round(signal.Value), short.MinValue, short.MaxValue)),
            "bool" => (ushort)(ToBool(signal.Value) ? 1 : 0),
            _ => (ushort)Math.Clamp((int)Math.Round(signal.Value), ushort.MinValue, ushort.MaxValue)
        };
    }

    private byte[] WriteSingleCoil(ReadOnlySpan<byte> data)
    {
        if (data.Length < 4) throw new ModbusException(0x03);
        var addr = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(0, 2));
        var raw = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(2, 2));
        if (raw != 0x0000 && raw != 0xFF00) throw new ModbusException(0x03);
        var value = raw == 0xFF00;
        if (!store.TryWriteModbusCoil(addr, value, "modbus")) throw new ModbusException(0x02);
        return [0x05, data[0], data[1], data[2], data[3]];
    }

    private byte[] WriteSingleRegister(ReadOnlySpan<byte> data)
    {
        if (data.Length < 4) throw new ModbusException(0x03);
        var addr = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(0, 2));
        var value = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(2, 2));
        if (!store.TryWriteModbusRegister(addr, value, "modbus")) throw new ModbusException(0x02);
        return [0x06, data[0], data[1], data[2], data[3]];
    }

    private byte[] WriteMultipleCoils(ReadOnlySpan<byte> data)
    {
        if (data.Length < 5) throw new ModbusException(0x03);
        var start = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(0, 2));
        var count = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(2, 2));
        var byteCount = data[4];
        if (count < 1 || count > 1968 || byteCount != (count + 7) / 8 || data.Length < 5 + byteCount) throw new ModbusException(0x03);
        for (int i = 0; i < count; i++)
        {
            var bit = ((data[5 + (i / 8)] >> (i % 8)) & 1) == 1;
            if (!store.TryWriteModbusCoil((ushort)(start + i), bit, "modbus")) throw new ModbusException(0x02);
        }
        return [0x0F, data[0], data[1], data[2], data[3]];
    }

    private byte[] WriteMultipleRegisters(ReadOnlySpan<byte> data)
    {
        if (data.Length < 5) throw new ModbusException(0x03);
        var start = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(0, 2));
        var count = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(2, 2));
        var byteCount = data[4];
        if (count < 1 || count > 123 || byteCount != count * 2 || data.Length < 5 + byteCount) throw new ModbusException(0x03);
        for (int i = 0; i < count; i++)
        {
            var value = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(5 + i * 2, 2));
            var addr = (ushort)(start + i);
            // Allow float32 write as paired registers when mapping exists at start/prev
            var exact = store.FindModbusSignal("holding_register", addr);
            var prev = store.FindModbusSignal("holding_register", (ushort)(addr - 1));
            if (exact == null && prev != null && string.Equals(prev.Modbus?.DataType, "float32", StringComparison.OrdinalIgnoreCase))
            {
                // write high/low word into float value
                var bytes = new byte[4];
                var hi = EncodeSignalRegister(prev, 0);
                var lo = EncodeSignalRegister(prev, 1);
                BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(0, 2), (ushort)(i % 2 == 0 ? value : hi));
                // easier: reconstruct from pair in request when both present
                // handle below in pair pass
            }
            if (!store.TryWriteModbusRegister(addr, value, "modbus"))
            {
                // if part of float32, allow if pair exists
                if (!(prev != null && string.Equals(prev.Modbus?.DataType, "float32", StringComparison.OrdinalIgnoreCase)))
                    throw new ModbusException(0x02);
            }
        }
        // second pass for float32 pairs
        for (int i = 0; i + 1 < count; i++)
        {
            var addr = (ushort)(start + i);
            var signal = store.FindModbusSignal("holding_register", addr);
            if (signal != null && string.Equals(signal.Modbus?.DataType, "float32", StringComparison.OrdinalIgnoreCase))
            {
                var b = new byte[4];
                BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(0, 2), BinaryPrimitives.ReadUInt16BigEndian(data.Slice(5 + i * 2, 2)));
                BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(2, 2), BinaryPrimitives.ReadUInt16BigEndian(data.Slice(5 + (i + 1) * 2, 2)));
                store.TryWriteModbusFloat32(addr, BinaryPrimitives.ReadSingleBigEndian(b), "modbus");
            }
        }
        return [0x10, data[0], data[1], data[2], data[3]];
    }

    private byte[] Diagnostics(byte function, ReadOnlySpan<byte> data)
    {
        if (data.Length < 4) throw new ModbusException(0x03);
        var sub = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(0, 2));
        // only 0x0000 Return Query Data supported
        if (sub != 0x0000) throw new ModbusException(0x01);
        return [function, data[0], data[1], data[2], data[3]];
    }

    private byte[] ReportServerId()
    {
        // simple server id + run indicator
        byte[] id = "ProtocolLab"u8.ToArray();
        var resp = new byte[3 + id.Length];
        resp[0] = 0x11;
        resp[1] = (byte)(id.Length + 1);
        Buffer.BlockCopy(id, 0, resp, 2, id.Length);
        resp[^1] = 0xFF; // run
        return resp;
    }

    private byte[] MaskWriteRegister(ReadOnlySpan<byte> data)
    {
        if (data.Length < 6) throw new ModbusException(0x03);
        var addr = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(0, 2));
        var andMask = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(2, 2));
        var orMask = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(4, 2));
        var current = ReadRegisterValue("holding_register", addr);
        var result = (ushort)((current & andMask) | (orMask & ~andMask));
        if (!store.TryWriteModbusRegister(addr, result, "modbus"))
        {
            // if no exact signal, still accept as no-op only when not mapped? better strict:
            // allow creating-less behavior: treat as address error when not mapped
            // but ReadRegisterValue returns 0 for unmapped; keep strict write:
            var signal = store.FindModbusSignal("holding_register", addr);
            if (signal == null) throw new ModbusException(0x02);
        }
        return [0x16, data[0], data[1], data[2], data[3], data[4], data[5]];
    }

    private byte[] ReadWriteMultipleRegisters(byte function, ReadOnlySpan<byte> data)
    {
        // request: readStart(2) readCount(2) writeStart(2) writeCount(2) writeByteCount(1) writeValues...
        if (data.Length < 9) throw new ModbusException(0x03);
        var readStart = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(0, 2));
        var readCount = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(2, 2));
        var writeStart = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(4, 2));
        var writeCount = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(6, 2));
        var writeByteCount = data[8];
        if (readCount < 1 || readCount > 125 || writeCount < 1 || writeCount > 121 || writeByteCount != writeCount * 2 || data.Length < 9 + writeByteCount)
            throw new ModbusException(0x03);
        // perform write first per spec
        var writeData = data.Slice(4, 5 + writeByteCount); // start,count,byteCount,values
        WriteMultipleRegisters(writeData);
        // then read
        var readReq = new byte[4];
        BinaryPrimitives.WriteUInt16BigEndian(readReq.AsSpan(0, 2), readStart);
        BinaryPrimitives.WriteUInt16BigEndian(readReq.AsSpan(2, 2), readCount);
        var readResp = ReadRegisters(0x17, readReq, "holding_register");
        return readResp;
    }

    private static bool ToBool(double value) => Math.Abs(value) > 0.0001;
}
