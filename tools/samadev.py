"""Minimal driver for SAMA / TURZX Linux-based USB displays (prototype).

Protocol reverse engineered from SAMA.exe; see NOTES.md.
"""
import time
import serial

PKT = 250
CHUNK = 249  # data bytes per 250-byte bulk write


class Device:
    def __init__(self, port, width, height, delta_bpp, rotate_cmd=None, verbose=True):
        self.port = port
        self.w, self.h = width, height
        self.delta_bpp = delta_bpp      # 4 = BGRA runs, 3 = packed (AIO)
        self.rotate_cmd = rotate_cmd    # e.g. 2 for the 8" case (cmd 129)
        self.verbose = verbose
        self.s = None
        self.seq = 0
        self.prev = None

    # ---- transport -------------------------------------------------------
    def open(self):
        self.s = serial.Serial(self.port, 115200, timeout=0.1, write_timeout=5)
        self.s.dtr = True
        self.s.rts = True
        self.s.reset_input_buffer()

    def close(self):
        if self.s:
            self.s.close()
            self.s = None

    def log(self, *a):
        if self.verbose:
            print(f'[{self.port}]', *a)

    def cmd(self, cmd, length, payload=b'', flag=0):
        p = bytearray(PKT)
        p[0] = cmd
        p[1], p[2] = 0xEF, 0x69
        p[3:7] = length.to_bytes(4, 'big')
        p[7] = flag
        p[10:10 + len(payload)] = payload
        self.s.write(p)

    def bulk(self, data):
        out = bytearray()
        for i in range(0, len(data), CHUNK):
            c = data[i:i + CHUNK]
            out += c + bytes(PKT - len(c))
        self.s.write(out)

    def reply(self, wait=1.0):
        end = time.time() + wait
        buf = b''
        while time.time() < end:
            d = self.s.read(10240)
            if d:
                buf += d
                end = min(end, time.time() + 0.05)
        return buf.split(b'\0')[0].decode('utf-8', 'replace') if buf else ''

    # ---- commands --------------------------------------------------------
    def handshake(self):
        self.s.reset_input_buffer()
        self.cmd(1, 1, bytes([0xC5, 0xD3]))
        r = self.reply()
        self.log('hello ->', r)
        return r

    def brightness(self, value):
        self.cmd(123, 1, bytes([value & 0xFF]))

    def stop_media(self):
        self.cmd(121, 1, b'\0')
        time.sleep(0.2)
        self.cmd(150, 1, b'\0')
        r = self.reply()
        self.log('stop ->', r)
        return r

    def init_image_mode(self, bright, start_mode=0, flip=0, sleep_delay=0):
        self.stop_media()
        if self.rotate_cmd is not None:
            self.cmd(129, 1, bytes([self.rotate_cmd]))
        self.brightness(bright)
        self.cmd(125, 5, bytes([bright, start_mode, 0, flip, sleep_delay]))
        self.cmd(134, 1, b'\0')
        self.s.write(b'\x2c' * PKT)
        self.brightness(bright)
        time.sleep(0.1)

    def full_frame(self, bgra):
        assert len(bgra) == self.w * self.h * 4
        for _ in range(2):  # SAMA always sends it twice
            self.cmd(200, len(bgra))
            self.bulk(bgra)
            self.log('full ->', self.reply(2.0))
        self.prev = bytes(bgra)
        self.seq = 0

    def delta_frame(self, bgra):
        data = encode_delta(self.prev, bgra, self.delta_bpp)
        if data is None:
            self.full_frame(bgra)
            return
        hdr = self.seq.to_bytes(4, 'big') + bytes(4)
        self.cmd(204, len(data) + 2 if data else 8, hdr)
        if data:
            self.bulk(data + b'\xef\x69')
        else:
            self.bulk(b'')
        self.seq += 1
        self.prev = bytes(bgra)
        self.cmd(207, 1, b'\0')
        r = self.reply(0.5)
        if 'needReSend:1' in r:
            self.log('device asked for resend')
            self.full_frame(bgra)


def encode_delta(prev, cur, bpp, max_run=65000):
    """Run-encode changed pixels (prev/cur are BGRA). Returns bytes ('' if unchanged)."""
    n = len(cur) // 4
    out = bytearray()
    i = 0
    while i < n:
        o = i * 4
        if prev[o:o + 4] == cur[o:o + 4]:
            i += 1
            continue
        start = i
        hdr = len(out)
        out += bytes(5)
        cnt = 0
        while i < n and prev[i * 4:i * 4 + 4] != cur[i * 4:i * 4 + 4]:
            p = i * 4
            b, g, r, a = cur[p], cur[p + 1], cur[p + 2], cur[p + 3]
            if bpp == 4:
                out += bytes((b, g, r, a))
            else:
                a4 = a >> 4
                out += bytes(((b & 0xFC) | (a4 >> 2), (g & 0xFC) | (a4 & 3), r))
            cnt += 1
            i += 1
            if cnt > max_run:
                return None
        out[hdr:hdr + 3] = start.to_bytes(3, 'big')
        if cnt == 1:
            out[hdr] |= 0x80
            del out[hdr + 3:hdr + 5]
        else:
            out[hdr + 3:hdr + 5] = cnt.to_bytes(2, 'big')
    return bytes(out)


def encode_mask(cur, max_run=65000):
    """Runs of visible pixels (alpha > 15) as 5-byte [pos u24 BE][count u16 BE] records.

    Sent after the delta runs when a stored video plays underneath the overlay; its byte
    length goes in the second u32 of the cmd-204 header.
    """
    n = len(cur) // 4
    out = bytearray()
    i = 0
    while i < n:
        if cur[i * 4 + 3] <= 15:
            i += 1
            continue
        start = i
        while i < n and cur[i * 4 + 3] > 15 and i - start < max_run:
            i += 1
        out += start.to_bytes(3, 'big') + (i - start).to_bytes(2, 'big')
    return bytes(out)


AIO = dict(width=480, height=480, delta_bpp=3)
CASE = dict(width=800, height=1280, delta_bpp=4, rotate_cmd=2)
