"""Replay the writes SAMA made to one port (from a SamaSpy capture) with original timing.

usage: python replay.py cap.bin CAPTURED_PORT TARGET_PORT [seconds]
Prints the device replies so they can be compared with what SAMA got.
"""
import sys, time
import serial
from analyze import records

cap, src_port, dst_port = sys.argv[1:4]
limit = float(sys.argv[4]) if len(sys.argv) > 4 else 12

writes = []
start = None
for t, d, port, b in records(cap):
    if start is None:
        start = t
    if port == src_port and d == 0:
        if t - start > limit + 5:
            break
        writes.append((t, b))
t0 = writes[0][0]
writes = [(t - t0, b) for t, b in writes if t - t0 <= limit]
print(f'{len(writes)} writes, {sum(len(b) for _, b in writes)} bytes')

s = serial.Serial(dst_port, 115200, timeout=0)
s.dtr = s.rts = True
begin = time.time()
for t, b in writes:
    while time.time() - begin < t:
        r = s.read(4096)
        if r:
            print(f'{time.time() - begin:7.3f} << {r.split(bytes(1))[0]!r}')
        time.sleep(0.001)
    if len(b) == 250 and b[1] == 0xEF and b[2] == 0x69:
        print(f'{t:7.3f} >> cmd {b[0]} len {int.from_bytes(b[3:7], "big")}')
    s.write(b)
end = time.time() + 1.5
while time.time() < end:
    r = s.read(4096)
    if r:
        print(f'{time.time() - begin:7.3f} << {r.split(bytes(1))[0]!r}')
s.close()
