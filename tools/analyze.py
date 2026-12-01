"""Summarize a SamaSpy .bin capture.

usage: python analyze.py cap.bin [--port COM4] [--from SEC] [--to SEC] [--dump-dir DIR]

Prints one line per command packet (cmd, length, payload preview) with the number of raw
bytes that followed it before the next command, plus device replies as text.
Consecutive identical command lines are collapsed with a repeat count.
With --dump-dir, the raw bytes following each command are written to files for analysis.
"""
import argparse, os, struct


def records(path):
    with open(path, 'rb') as f:
        data = f.read()
    i, n = 0, len(data)
    while i + 14 <= n:
        ticks, d, pl = struct.unpack_from('<qBB', data, i)
        i += 10
        port = data[i:i + pl].decode('ascii', 'replace')
        i += pl
        (ln,) = struct.unpack_from('<i', data, i)
        i += 4
        if i + ln > n:
            break
        yield ticks / 1e7, d, port, data[i:i + ln]
        i += ln


def is_cmd(b):
    return len(b) == 250 and b[1] == 0xEF and b[2] == 0x69


def text(b):
    try:
        s = b.rstrip(b'\0').decode('utf-8')
    except UnicodeDecodeError:
        return None
    if s and all(c >= ' ' or c in '\r\n\t' for c in s):
        return s.replace('\r', '\\r').replace('\n', '\\n')
    return None


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('bin')
    ap.add_argument('--port')
    ap.add_argument('--from', dest='t0', type=float, default=0)
    ap.add_argument('--to', dest='t1', type=float, default=1e12)
    ap.add_argument('--dump-dir')
    ap.add_argument('--payload', type=int, default=24, help='payload bytes to show')
    a = ap.parse_args()

    start = None
    cur = {}       # port -> [t, line, rawbytes, rawchunks, dumpfile]
    last_line = {}  # port -> (line, count, t_first)
    dumps = 0

    def flush(port):
        c = cur.pop(port, None)
        if not c:
            return
        t, line, raw, chunks, df = c
        if df:
            df.close()
        full = line + (f'  +raw {raw}B/{chunks}w' if raw else '')
        prev = last_line.get(port)
        if prev and prev[0] == full:
            last_line[port] = (full, prev[1] + 1, prev[2])
        else:
            emit(port)
            last_line[port] = (full, 1, t)

    def emit(port):
        prev = last_line.pop(port, None)
        if prev:
            line, cnt, t = prev
            print(f'{t:8.3f} {port:5} {line}' + (f'   x{cnt}' if cnt > 1 else ''))

    for t, d, port, b in records(a.bin):
        if start is None:
            start = t
        t -= start
        if a.port and port != a.port:
            continue
        if t < a.t0 or t > a.t1:
            continue
        if d == 1:
            flush(port)
            emit(port)
            s = text(b)
            print(f'{t:8.3f} {port:5} << [{len(b)}] ' + (f'"{s[:300]}"' if s is not None else b[:48].hex(' ')))
            # raw writes after a reply (e.g. file upload after "create_success")
            cur[port] = [t, '>> DATA', 0, 0, None]
            continue
        if is_cmd(b):
            flush(port)
            cmd = b[0]
            ln = int.from_bytes(b[3:7], 'big')
            flag = b[7]
            pay = b[10:10 + min(ln, 240)]
            s = text(pay) if 0 < ln <= 240 else None
            show = pay[:a.payload].hex(' ')
            line = f'>> CMD {cmd:3} len={ln} flag={flag} [{show}]' + (f' "{s}"' if s else '')
            df = None
            if a.dump_dir:
                os.makedirs(a.dump_dir, exist_ok=True)
                df = open(os.path.join(a.dump_dir, f'{dumps:05d}_{port}_cmd{cmd}_{t:.3f}.bin'), 'wb')
                df.write(b)
                dumps += 1
            cur[port] = [t, line, 0, 0, df]
        else:
            c = cur.get(port)
            if c is None:
                print(f'{t:8.3f} {port:5} >> RAW [{len(b)}] {b[:16].hex(" ")}')
                continue
            c[2] += len(b)
            c[3] += 1
            if c[4]:
                c[4].write(b)
    for p in list(cur):
        flush(p)
    for p in list(last_line):
        emit(p)


if __name__ == '__main__':
    main()
