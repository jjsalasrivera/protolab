#!/usr/bin/env python3
"""Minimal Modbus TCP smoke test for ProtocolLab (no external deps)."""
import socket, struct, time

HOST = '127.0.0.1'
PORT = 15020

def recv_exact(s, n):
    data = b''
    while len(data) < n:
        chunk = s.recv(n - len(data))
        if not chunk:
            raise RuntimeError('socket closed')
        data += chunk
    return data

def tx(s, tid, unit, pdu):
    hdr = struct.pack('>HHHB', tid, 0, len(pdu) + 1, unit)
    s.sendall(hdr + pdu)
    rh = recv_exact(s, 7)
    _, _, length, _ = struct.unpack('>HHHB', rh)
    body = recv_exact(s, length)
    return body[0], body[1], body[2:]  # unit, function, data

def read_holding(s, addr, count, tid=1, unit=1):
    _, func, data = tx(s, tid, unit, struct.pack('>BHH', 3, addr, count))
    if func & 0x80:
        raise RuntimeError(f'modbus exception func={func:#x} code={data[0]}')
    regs = [struct.unpack('>H', data[1+i*2:3+i*2])[0] for i in range(data[0] // 2)]
    return regs

def write_register(s, addr, value, tid=1, unit=1):
    tx(s, tid, unit, struct.pack('>BHH', 6, addr, value))

def write_float32(s, addr, value, tid=1, unit=1):
    b = struct.pack('>f', float(value))
    hi, lo = struct.unpack('>HH', b)
    tx(s, tid, unit, struct.pack('>BHHBHH', 16, addr, 2, 4, hi, lo))

def regs_to_float32(regs, index=0):
    return struct.unpack('>f', struct.pack('>HH', regs[index], regs[index+1]))[0]

if __name__ == '__main__':
    s = socket.create_connection((HOST, PORT), timeout=2)
    print('connected to ProtocolLab Modbus TCP')

    regs = read_holding(s, 0, 6)
    print('P_ACTIVE_KW =', round(regs_to_float32(regs, 0), 3))
    print('Q_KVAR      =', round(regs_to_float32(regs, 2), 3))
    print('VOLTAGE_V   =', regs[4])

    print('\nWriting P_ACTIVE_KW = 999.5 via Modbus...')
    write_float32(s, 0, 999.5, tid=10)
    regs = read_holding(s, 0, 2, tid=11)
    print('P_ACTIVE_KW =', round(regs_to_float32(regs, 0), 3))

    print('\nWriting VOLTAGE_V = 415 via Modbus...')
    write_register(s, 4, 415, tid=12)
    regs = read_holding(s, 4, 1, tid=13)
    print('VOLTAGE_V   =', regs[0])

    print('\nNow force the value from the web UI and rerun this script to see the forced value.')
    s.close()
