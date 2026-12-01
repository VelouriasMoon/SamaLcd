"""Check samadev.encode_delta / encode_mask against real SAMA traffic in a SamaSpy capture.

Replays cmd 200 (full frame) + cmd 204 (delta [+ mask]) per port, reconstructs each frame,
re-encodes prev->cur with our encoders and compares byte-for-byte with what SAMA sent.
usage: python verify_delta.py cap.bin [max_frames_per_port]
"""
import sys
from analyze import records, is_cmd
from samadev import encode_delta, encode_mask

BPP = {'COM4': 3, 'COM6': 4}


def unchunk(raw):
    return b''.join(raw[i:i + 249] for i in range(0, len(raw), 250))


def apply_delta(prev, data, bpp):
    cur = bytearray(prev)
    i = 0
    while i < len(data):
        single = data[i] & 0x80
        pos = ((data[i] & 0x7F) << 16) | (data[i + 1] << 8) | data[i + 2]
        i += 3
        if single:
            cnt = 1
        else:
            cnt = (data[i] << 8) | data[i + 1]
            i += 2
        for k in range(cnt):
            o = (pos + k) * 4
            if bpp == 4:
                cur[o:o + 4] = data[i:i + 4]
                i += 4
            else:
                b0, b1, r = data[i:i + 3]
                i += 3
                a4 = ((b0 & 3) << 2) | (b1 & 3)
                cur[o:o + 4] = bytes((b0 & 0xFC, b1 & 0xFC, r, a4 * 17))
    return bytes(cur)


def main():
    path = sys.argv[1]
    limit = int(sys.argv[2]) if len(sys.argv) > 2 else 20
    state = {}
    for t, d, port, b in records(path):
        if d == 1 or port not in BPP or (len(sys.argv) > 3 and port != sys.argv[3]):
            continue
        st = state.setdefault(port, dict(cmd=None, ln=0, hdr=b'', raw=bytearray(), frame=None,
                                         n=0, delta_ok=0, mask_n=0, mask_ok=0, limit=limit))
        if is_cmd(b):
            finish(port, st)
            st['cmd'] = b[0]
            st['ln'] = int.from_bytes(b[3:7], 'big')
            st['hdr'] = b[10:18]
            st['raw'] = bytearray()
        elif st['cmd'] in (200, 202, 204):
            st['raw'] += b
    for port, st in state.items():
        finish(port, st)
        print(f'{port}: delta frames checked {st["n"]}, identical {st["delta_ok"]}; '
              f'mask sections checked {st["mask_n"]}, identical {st["mask_ok"]}')


def finish(port, st):
    bpp = BPP[port]
    if st['cmd'] in (200, 202):
        frame = unchunk(st['raw'])[:st['ln']]
        if bpp == 3:  # normalise to the lossy representation we reconstruct with
            frame = bytes(v & 0xFC if k % 4 < 2 else (v >> 4) * 17 if k % 4 == 3 else v
                          for k, v in enumerate(frame))
        st['frame'] = frame
    elif st['cmd'] == 204 and st['frame'] is not None and st['ln'] > 8:
        data = unchunk(st['raw'])[:st['ln']]
        if not data.endswith(b'\xef\x69'):
            print(f'{port} 204 without terminator: len={st["ln"]} hdr={st["hdr"].hex(" ")} '
                  f'got {len(data)}B tail={data[-8:].hex(" ")}')
            st['frame'] = None  # lost sync; wait for next full frame
            st['cmd'] = None
            return
        body = data[:-2]
        mlen = int.from_bytes(st['hdr'][4:8], 'big')
        delta, mask = (body[:len(body) - mlen], body[len(body) - mlen:]) if mlen else (body, b'')
        prev = st['frame']
        cur = apply_delta(prev, delta, bpp)
        if st['n'] < st['limit']:
            st['n'] += 1
            mine = encode_delta(prev, cur, bpp)
            if mine == delta:
                st['delta_ok'] += 1
            elif st['n'] - st['delta_ok'] <= 3:
                j = next((k for k in range(min(len(mine), len(delta))) if mine[k] != delta[k]), None)
                print(f'{port} delta mismatch: mine {len(mine)} vs sama {len(delta)}, first diff at {j}')
                if j is not None:
                    print('   mine', mine[max(0, j - 12):j + 12].hex(' '))
                    print('   sama', delta[max(0, j - 12):j + 12].hex(' '))
            if mlen:
                st['mask_n'] += 1
                mm = encode_mask(cur)
                if mm == mask:
                    st['mask_ok'] += 1
                elif st['mask_n'] - st['mask_ok'] <= 3:
                    j = next((k for k in range(min(len(mm), len(mask))) if mm[k] != mask[k]), None)
                    print(f'{port} mask mismatch: mine {len(mm)} vs sama {len(mask)}, first diff at {j}')
        st['frame'] = cur
    st['cmd'] = None


if __name__ == '__main__':
    main()
