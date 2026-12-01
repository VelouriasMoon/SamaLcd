"""Send the SAMA handshake (cmd 1, payload C5 D3) to a display port and print the reply."""
import sys, time
import serial

PKT = 250


def packet(cmd, length, payload=b'', flag=0):
    p = bytearray(PKT)
    p[0] = cmd
    p[1], p[2] = 0xEF, 0x69
    p[3:7] = length.to_bytes(4, 'big')
    p[7] = flag
    p[10:10 + len(payload)] = payload
    return bytes(p)


def read_all(s, wait=1.5):
    buf = b''
    end = time.time() + wait
    while time.time() < end:
        d = s.read(4096)
        if d:
            buf += d
            end = time.time() + 0.3
    return buf


for port in sys.argv[1:]:
    print('==', port)
    try:
        s = serial.Serial(port, 115200, timeout=0.1, dsrdtr=False, rtscts=False)
        s.dtr = True
        s.rts = True
        s.reset_input_buffer()
        s.write(packet(1, 1, bytes([0xC5, 0xD3])))
        r = read_all(s)
        print(repr(r))
        s.close()
    except Exception as e:
        print('error:', e)
