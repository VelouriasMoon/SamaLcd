"""Live test: color bars + moving square on both displays (SAMA must be closed)."""
import sys, time
from samadev import Device, AIO, CASE


def bars(w, h):
    """Top->bottom: red, green, blue, white (BGRA). Small yellow block marks top-left."""
    colors = [(0, 0, 255, 255), (0, 255, 0, 255), (255, 0, 0, 255), (255, 255, 255, 255)]
    f = bytearray(w * h * 4)
    for y in range(h):
        c = bytes(colors[min(3, y * 4 // h)])
        f[y * w * 4:(y + 1) * w * 4] = c * w
    for y in range(h // 10):
        for x in range(w // 10):
            o = (y * w + x) * 4
            f[o:o + 4] = bytes((0, 255, 255, 255))
    return f


def square(base, w, h, x0, y0, size):
    f = bytearray(base)
    for y in range(y0, min(h, y0 + size)):
        o = (y * w + x0) * 4
        f[o:o + size * 4] = bytes((40, 40, 40, 255)) * min(size, w - x0)
    return f


def main():
    devs = []
    for port, spec in (('COM4', AIO), ('COM6', CASE)):
        if len(sys.argv) > 1 and port not in sys.argv[1:]:
            continue
        d = Device(port, **spec)
        d.open()
        if not d.handshake():
            print(port, 'no reply; skipping')
            d.close()
            continue
        d.init_image_mode(bright=0x9D)
        base = bars(d.w, d.h)
        t = time.time()
        d.full_frame(base)
        print(port, f'full frame sent in {time.time() - t:.2f}s')
        devs.append((d, base))

    for step in range(10):
        for d, base in devs:
            size = d.w // 6
            x = (step * (d.w - size)) // 9
            t = time.time()
            d.delta_frame(square(base, d.w, d.h, x, d.h // 2 - size // 2, size))
            print(d.port, f'delta {step} in {time.time() - t:.3f}s')
        time.sleep(0.5)

    for d, _ in devs:
        d.close()


if __name__ == '__main__':
    main()
