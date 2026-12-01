using System.Runtime.InteropServices;

namespace SamaLcd.Core;

/// <summary>
/// Encoders for frame updates. Frames are BGRA, 4 bytes per pixel, in panel (framebuffer) orientation.
/// Byte-for-byte compatible with SAMA (verified against captured traffic).
/// </summary>
public static class FrameEncoder
{
    public const int MaxRun = 65000;

    /// <summary>
    /// Run-encode pixels that differ between <paramref name="prev"/> and <paramref name="cur"/>.
    /// Each run: pos (u24 BE) + count (u16 BE) + pixels; single-pixel runs set bit 7 of pos and omit count.
    /// Pixels are 4-byte BGRA or 3-byte packed (alpha nibble in the low bits of B and G).
    /// Returns null if a run would exceed <see cref="MaxRun"/> (caller should send a full frame).
    /// </summary>
    public static byte[]? EncodeDelta(ReadOnlySpan<byte> prev, ReadOnlySpan<byte> cur, int bytesPerPixel)
    {
        if (prev.Length != cur.Length) throw new ArgumentException("frame size mismatch");
        var p = MemoryMarshal.Cast<byte, uint>(prev);
        var c = MemoryMarshal.Cast<byte, uint>(cur);
        int n = c.Length;
        var outBuf = new byte[Math.Max(64, cur.Length + cur.Length / 4)];
        int o = 0;
        int i = 0;
        while (i < n)
        {
            if (p[i] == c[i]) { i++; continue; }
            int start = i;
            int hdr = o;
            o += 5;
            int cnt = 0;
            while (i < n && p[i] != c[i])
            {
                uint px = c[i];
                byte b = (byte)px, g = (byte)(px >> 8), r = (byte)(px >> 16), a = (byte)(px >> 24);
                if (bytesPerPixel == 4)
                {
                    outBuf[o++] = b; outBuf[o++] = g; outBuf[o++] = r; outBuf[o++] = a;
                }
                else
                {
                    int a4 = a >> 4;
                    outBuf[o++] = (byte)((b & 0xFC) | (a4 >> 2));
                    outBuf[o++] = (byte)((g & 0xFC) | (a4 & 3));
                    outBuf[o++] = r;
                }
                cnt++;
                i++;
                if (cnt > MaxRun) return null;
            }
            outBuf[hdr] = (byte)(start >> 16);
            outBuf[hdr + 1] = (byte)(start >> 8);
            outBuf[hdr + 2] = (byte)start;
            if (cnt == 1)
            {
                outBuf[hdr] |= 0x80;
                // shift the single pixel left over the unused count field
                Buffer.BlockCopy(outBuf, hdr + 5, outBuf, hdr + 3, bytesPerPixel);
                o -= 2;
            }
            else
            {
                outBuf[hdr + 3] = (byte)(cnt >> 8);
                outBuf[hdr + 4] = (byte)cnt;
            }
        }
        return outBuf.AsSpan(0, o).ToArray();
    }

    /// <summary>
    /// Visibility mask for overlays drawn on top of a playing video: runs of pixels with alpha &gt; 15,
    /// as 5-byte records pos (u24 BE) + count (u16 BE).
    /// </summary>
    public static byte[] EncodeMask(ReadOnlySpan<byte> cur)
    {
        int n = cur.Length / 4;
        var outBuf = new List<byte>(4096);
        int i = 0;
        while (i < n)
        {
            if (cur[i * 4 + 3] <= 15) { i++; continue; }
            int start = i;
            while (i < n && cur[i * 4 + 3] > 15 && i - start < MaxRun) i++;
            int cnt = i - start;
            outBuf.Add((byte)(start >> 16));
            outBuf.Add((byte)(start >> 8));
            outBuf.Add((byte)start);
            outBuf.Add((byte)(cnt >> 8));
            outBuf.Add((byte)cnt);
        }
        return outBuf.ToArray();
    }

    /// <summary>Convert a logical BGRA image to panel orientation.</summary>
    public static byte[] ToPanel(ReadOnlySpan<byte> logical, int logicalW, int logicalH, PanelRotation rot)
    {
        if (rot == PanelRotation.None) return logical.ToArray();
        var src = MemoryMarshal.Cast<byte, uint>(logical);
        var result = new byte[logical.Length];
        var dst = MemoryMarshal.Cast<byte, uint>(result.AsSpan());
        int pw = rot == PanelRotation.Rotate180 ? logicalW : logicalH; // panel width
        int ph = rot == PanelRotation.Rotate180 ? logicalH : logicalW;
        for (int y = 0; y < ph; y++)
        {
            for (int x = 0; x < pw; x++)
            {
                int lx, ly;
                switch (rot)
                {
                    case PanelRotation.Ccw90: lx = logicalW - 1 - y; ly = x; break;      // panel(x,y) = L(W-1-y, x)
                    case PanelRotation.Cw90: lx = y; ly = logicalH - 1 - x; break;
                    default: lx = logicalW - 1 - x; ly = logicalH - 1 - y; break;
                }
                dst[y * pw + x] = src[ly * logicalW + lx];
            }
        }
        return result;
    }
}
