#!/usr/bin/env python3
"""Minimal IEC 60870-5-104 smoke test for ProtocolLab (no external deps).

What it does:
- connects to ProtocolLab IEC-104 server
- sends STARTDT
- sends General Interrogation (C_IC_NA_1)
- prints received ASDUs (M_SP_NA_1 / M_DP_NA_1 / M_ME_NC_1)
- sends one command (C_SC_NA_1 to IOA 10001)

Not a full IEC-104 client.
"""
import socket
import struct
import time
import threading

HOST = '127.0.0.1'
PORT = 2404
CA = 1  # common address


def recv_exact(sock, n):
    data = b''
    while len(data) < n:
        chunk = sock.recv(n - len(data))
        if not chunk:
            raise RuntimeError('socket closed')
        data += chunk
    return data


def send_frame(sock, payload: bytes):
    # payload is control(4) + optional asdu
    frame = bytes([0x68, len(payload)]) + payload
    sock.sendall(frame)


def send_u(sock, utype: int):
    send_frame(sock, struct.pack('<HBB', utype, 0x00, 0x00))


def send_s(sock, vr: int):
    send_frame(sock, struct.pack('<HH', 0x01, vr << 1))


def send_i(sock, vs: int, vr: int, asdu: bytes):
    send_frame(sock, struct.pack('<HH', vs << 1, vr << 1) + asdu)


def parse_cp56(_b):
    return ''  # not decoded in this smoke test


def decode_asdu(asdu: bytes):
    if len(asdu) < 6:
        return
    type_id = asdu[0]
    vsq = asdu[1]
    num = vsq & 0x7F
    sq = (vsq >> 7) & 0x01
    cot = asdu[2] | (asdu[3] << 8)
    ca = struct.unpack('<H', asdu[4:6])[0]
    body = asdu[6:]
    print(f"  ASDU type={type_id} cot={cot} ca={ca} sq={sq} num={num}")

    pos = 0
    ioa = None
    for i in range(num):
        if pos + 3 > len(body):
            break
        if not (sq == 1 and i > 0):
            ioa = body[pos] | (body[pos+1] << 8) | (body[pos+2] << 16)
            pos += 3
        else:
            ioa = (ioa or 0) + 1

        if type_id == 1:  # M_SP_NA_1
            if pos >= len(body): break
            siq = body[pos]; pos += 1
            val = siq & 0x01
            print(f"    IOA={ioa} single_point={val} q={siq>>1:#x}")
        elif type_id == 3:  # M_DP_NA_1
            if pos >= len(body): break
            diq = body[pos]; pos += 1
            val = diq & 0x03
            print(f"    IOA={ioa} double_point={val} q={diq>>2:#x}")
        elif type_id == 13:  # M_ME_NC_1 float
            if pos + 5 > len(body): break
            val = struct.unpack('<f', body[pos:pos+4])[0]
            qds = body[pos+4]; pos += 5
            print(f"    IOA={ioa} float={val:.3f} qds={qds:#x}")
        elif type_id == 100:  # C_IC_NA_1
            if pos >= len(body): break
            qoi = body[pos]; pos += 1
            print(f"    IOA={ioa} interrogation qoi={qoi}")
        elif type_id in (45, 46, 48):  # command responses
            # just show raw
            remaining = body[pos:]
            print(f"    IOA={ioa} command_data={remaining.hex()}")
            break
        else:
            # unknown type: print rest
            print(f"    IOA={ioa} raw={body[pos:].hex()}")
            break


def main():
    print(f"Connecting to IEC-104 {HOST}:{PORT} (CA={CA})...")
    s = socket.create_connection((HOST, PORT), timeout=5)
    s.settimeout(2.0)
    print("Connected.")

    vs = 0  # send seq
    vr = 0  # receive seq

    def recv_loop(duration):
        nonlocal vr
        end = time.time() + duration
        while time.time() < end:
            try:
                start = recv_exact(s, 2)
            except Exception:
                return
            if start[0] != 0x68:
                print(f"Bad start byte: {start[0]:#x}")
                return
            apdu_len = start[1]
            apdu = recv_exact(s, apdu_len)
            c1 = struct.unpack('<H', apdu[0:2])[0]
            c2 = struct.unpack('<H', apdu[2:4])[0]
            if (c1 & 0x01) == 0:
                ns = c1 >> 1
                nr = c2 >> 1
                vr = (ns + 1) % 32768
                print(f"<- I-frame ns={ns} nr={nr}")
                decode_asdu(apdu[4:])
                # ack
                send_s(s, vr)
                print(f"-> S-frame ack vr={vr}")
            elif (c1 & 0x03) == 0x01:
                nr = c2 >> 1
                print(f"<- S-frame nr={nr}")
            else:
                u = c1 & 0xFF
                names = {0x07:'STARTDT act',0x0B:'STARTDT con',0x13:'STOPDT act',0x23:'STOPDT con',0x43:'TESTFR act',0x83:'TESTFR con'}
                print(f"<- U-frame {names.get(u, hex(u))}")

    # STARTDT
    print("-> STARTDT act")
    send_u(s, 0x07)
    # read until STARTDT con or timeout
    t0 = time.time()
    got_startdt = False
    while time.time() - t0 < 3:
        start = recv_exact(s, 2)
        apdu_len = start[1]
        apdu = recv_exact(s, apdu_len)
        c1 = apdu[0]
        if c1 == 0x0B:
            print("<- STARTDT con")
            got_startdt = True
            break
        else:
            print(f"<- other U/I during startdt: {apdu.hex()}")

    if not got_startdt:
        print("No STARTDT con received")
        return

    # General Interrogation (C_IC_NA_1, type 100), COT=6 activation, CA, IOA=0, QOI=20
    asdu_gi = struct.pack('<B B H H B B B B',
                          100,  # type
                          1,    # VSQ: 1 object, no SQ
                          6,    # COT activation
                          CA,   # common address
                          0, 0, 0,  # IOA = 0
                          20)       # QOI = station interrogation
    print("-> I-frame General Interrogation (C_IC_NA_1)")
    send_i(s, vs, vr, asdu_gi)
    vs = (vs + 1) % 32768

    # Read interrogation response for a few seconds
    print("Reading responses (5s)...")
    recv_loop(5)

    # Send single command C_SC_NA_1 (type 45) to IOA 10001 (INV01.STATUS)
    ioa = 10001
    asdu_cmd = bytes([
        45,  # C_SC_NA_1
        1,   # VSQ
        6, 0,  # COT activation
        CA & 0xFF, (CA >> 8) & 0xFF,
        ioa & 0xFF, (ioa >> 8) & 0xFF, (ioa >> 16) & 0xFF,
        0x01  # SCO: ON
    ])
    print(f"-> I-frame Command C_SC_NA_1 IOA={ioa} ON")
    send_i(s, vs, vr, asdu_cmd)
    vs = (vs + 1) % 32768

    print("Reading command response + periodic (5s)...")
    recv_loop(5)

    # STOPDT
    print("-> STOPDT act")
    send_u(s, 0x13)
    try:
        recv_loop(1)
    except Exception:
        pass
    s.close()
    print("Done.")


if __name__ == '__main__':
    main()
