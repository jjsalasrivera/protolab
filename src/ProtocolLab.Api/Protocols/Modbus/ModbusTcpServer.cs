using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

using ProtocolLab.Api.Core.Configuration;
using ProtocolLab.Api.Core.Models;
using ProtocolLab.Api.Core.Signals;

namespace ProtocolLab.Api.Protocols.Modbus;

/// <summary>
/// Minimal Modbus TCP server for demo purposes.
/// Supports: FC01 Read Coils, FC02 Read Discrete Inputs, FC03 Read Holding Registers,
/// FC04 Read Input Registers, FC05 Write Single Coil, FC06 Write Single Register,
/// FC15 Write Multiple Coils, FC16 Write Multiple Registers.
/// Not a full protocol implementation; intended for local simulation.
/// </summary>
public sealed class ModbusTcpServer(ISignalStore store, AppConfig config, ILogger<ModbusTcpServer> logger) : BackgroundService, IModbusTcpServer
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var host = config.Server.Modbus.Host;
        var port = config.Server.Modbus.Port;
        var ip = IPAddress.Parse(host);
        var listener = new TcpListener(ip, port);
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
        finally
        {
            listener.Stop();
        }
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
                    var length = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(4, 2)); // includes unit id + pdu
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
                        responsePdu = HandlePdu(unitId, function, pdu);
                    }
                    catch (Exception ex)
                    {
                        logger.LogWarning(ex, "Modbus PDU error");
                        responsePdu = [unitId, (byte)(function | 0x80), 0x04]; // slave device failure
                    }

                    var respHeader = new byte[7];
                    BinaryPrimitives.WriteUInt16BigEndian(respHeader.AsSpan(0, 2), transactionId);
                    BinaryPrimitives.WriteUInt16BigEndian(respHeader.AsSpan(2, 2), protocolId);
                    BinaryPrimitives.WriteUInt16BigEndian(respHeader.AsSpan(4, 2), (ushort)responsePdu.Length);
                    await stream.WriteAsync(respHeader, ct);
                    await stream.WriteAsync(responsePdu, ct);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Modbus client disconnected with error: {Endpoint}", endpoint);
        }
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

    private byte[] HandlePdu(byte unitId, byte function, byte[] pdu)
    {
        // pdu is [function, data...]
        var data = new ReadOnlySpan<byte>(pdu, 1, pdu.Length - 1);
        return function switch
        {
            0x01 => ReadBits(unitId, function, data, "coil"),
            0x02 => ReadBits(unitId, function, data, "discrete_input"),
            0x03 => ReadRegisters(unitId, function, data, "holding_register"),
            0x04 => ReadRegisters(unitId, function, data, "input_register"),
            0x05 => WriteSingleCoil(unitId, data),
            0x06 => WriteSingleRegister(unitId, data),
            0x0F => WriteMultipleCoils(unitId, data),
            0x10 => WriteMultipleRegisters(unitId, data),
            _ => [unitId, (byte)(function | 0x80), 0x01] // illegal function
        };
    }

    private byte[] ReadBits(byte unitId, byte function, ReadOnlySpan<byte> data, string area)
    {
        if (data.Length < 4) return [unitId, (byte)(function | 0x80), 0x03];
        var start = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(0, 2));
        var count = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(2, 2));
        if (count < 1 || count > 2000) return [unitId, (byte)(function | 0x80), 0x03];

        var byteCount = (count + 7) / 8;
        var response = new byte[3 + byteCount];
        response[0] = unitId;
        response[1] = function;
        response[2] = (byte)byteCount;

        for (int i = 0; i < count; i++)
        {
            var addr = (ushort)(start + i);
            var signal = store.FindByModbus(area, addr);
            var value = signal != null && ToBool(signal.Value);
            if (value)
                response[3 + (i / 8)] |= (byte)(1 << (i % 8));
        }

        store.Log("modbus", "READ", $"modbus.{area}", $"start={start} count={count}");
        return response;
    }

    private byte[] ReadRegisters(byte unitId, byte function, ReadOnlySpan<byte> data, string area)
    {
        if (data.Length < 4) return [unitId, (byte)(function | 0x80), 0x03];
        var start = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(0, 2));
        var count = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(2, 2));
        if (count < 1 || count > 125) return [unitId, (byte)(function | 0x80), 0x03];

        var response = new byte[3 + count * 2];
        response[0] = unitId;
        response[1] = function;
        response[2] = (byte)(count * 2);

        for (int i = 0; i < count; i++)
        {
            var addr = (ushort)(start + i);
            ushort regValue = 0;
            var signal = store.FindByModbus(area, addr);
            if (signal != null)
            {
                regValue = EncodeRegister(signal, addr);
            }
            BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(3 + i * 2, 2), regValue);
        }

        store.Log("modbus", "READ", $"modbus.{area}", $"start={start} count={count}");
        return response;
    }

    private ushort EncodeRegister(SignalPoint signal, ushort requestedAddress)
    {
        var map = signal.Modbus!;
        return map.DataType.ToLowerInvariant() switch
        {
            "uint16" => (ushort)Math.Clamp((int)Math.Round(signal.Value), ushort.MinValue, ushort.MaxValue),
            "int16" => unchecked((ushort)(short)Math.Clamp((int)Math.Round(signal.Value), short.MinValue, short.MaxValue)),
            "float32" => EncodeFloat32(signal.Value, requestedAddress - map.Address),
            _ => (ushort)Math.Clamp((int)Math.Round(signal.Value), ushort.MinValue, ushort.MaxValue)
        };
    }

    private static ushort EncodeFloat32(double value, int wordOffset)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteSingleBigEndian(bytes, (float)value); // big-endian word order AB CD
        if (wordOffset == 0) return BinaryPrimitives.ReadUInt16BigEndian(bytes.Slice(0, 2));
        if (wordOffset == 1) return BinaryPrimitives.ReadUInt16BigEndian(bytes.Slice(2, 2));
        return 0;
    }

    private byte[] WriteSingleCoil(byte unitId, ReadOnlySpan<byte> data)
    {
        if (data.Length < 4) return [unitId, 0x85, 0x03];
        var addr = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(0, 2));
        var raw = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(2, 2));
        var value = raw == 0xFF00;
        var ok = store.TryWriteFromModbus("coil", addr, value ? 1 : 0);
        if (!ok) store.Log("modbus", "WRITE_UNKNOWN", "modbus.coil", $"addr={addr} value={value}");
        return [unitId, 0x05, data[0], data[1], data[2], data[3]];
    }

    private byte[] WriteSingleRegister(byte unitId, ReadOnlySpan<byte> data)
    {
        if (data.Length < 4) return [unitId, 0x86, 0x03];
        var addr = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(0, 2));
        var value = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(2, 2));
        var ok = store.TryWriteFromModbus("holding_register", addr, value);
        if (!ok) store.Log("modbus", "WRITE_UNKNOWN", "modbus.holding_register", $"addr={addr} value={value}");
        return [unitId, 0x06, data[0], data[1], data[2], data[3]];
    }

    private byte[] WriteMultipleCoils(byte unitId, ReadOnlySpan<byte> data)
    {
        if (data.Length < 5) return [unitId, 0x8F, 0x03];
        var start = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(0, 2));
        var count = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(2, 2));
        var byteCount = data[4];
        if (data.Length < 5 + byteCount) return [unitId, 0x8F, 0x03];
        for (int i = 0; i < count; i++)
        {
            var bit = ((data[5 + (i / 8)] >> (i % 8)) & 0x01) == 1;
            var addr = (ushort)(start + i);
            var ok = store.TryWriteFromModbus("coil", addr, bit ? 1 : 0);
            if (!ok) store.Log("modbus", "WRITE_UNKNOWN", "modbus.coil", $"addr={addr} value={bit}");
        }
        return [unitId, 0x0F, data[0], data[1], data[2], data[3]];
    }

    private byte[] WriteMultipleRegisters(byte unitId, ReadOnlySpan<byte> data)
    {
        if (data.Length < 5) return [unitId, 0x90, 0x03];
        var start = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(0, 2));
        var count = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(2, 2));
        var byteCount = data[4];
        if (data.Length < 5 + byteCount) return [unitId, 0x90, 0x03];

        for (int i = 0; i < count; i++)
        {
            var addr = (ushort)(start + i);
            var value = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(5 + i * 2, 2));
            var signal = store.FindByModbus("holding_register", addr);
            if (signal?.Modbus?.DataType == "float32")
            {
                if ((addr - signal.Modbus.Address) == 0)
                {
                    if (i + 1 < count)
                    {
                        var hi = value;
                        var lo = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(5 + (i + 1) * 2, 2));
                        var bytes = new byte[4];
                        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(0, 2), hi);
                        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(2, 2), lo);
                        var f = BinaryPrimitives.ReadSingleBigEndian(bytes);
                        store.TryWriteFromModbus("holding_register", addr, f);
                        i++; // skip low word
                        continue;
                    }
                }
                // skip non-start float32 word writes
                continue;
            }
            var ok = store.TryWriteFromModbus("holding_register", addr, value);
            if (!ok) store.Log("modbus", "WRITE_UNKNOWN", "modbus.holding_register", $"addr={addr} value={value}");
        }
        return [unitId, 0x10, data[0], data[1], data[2], data[3]];
    }

    private static bool ToBool(double value) => Math.Abs(value) > 0.0001;
}
