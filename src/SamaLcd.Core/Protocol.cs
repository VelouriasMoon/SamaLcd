using System.Buffers.Binary;

namespace SamaLcd.Core;

/// <summary>Command numbers of the TURZX/SAMA Linux display protocol (see NOTES.md).</summary>
public static class Cmd
{
    public const byte Hello = 1;
    public const byte StorageInfo = 100;
    public const byte ListDir = 101;
    public const byte TextCommand = 102;
    public const byte FileSize = 110;
    public const byte CreateFile = 111;
    public const byte PlayVideo = 120;
    public const byte StopRender = 121;
    public const byte Brightness = 123;
    public const byte SaveConfig = 125;
    public const byte Orientation = 129;
    public const byte AfterUpload = 130;
    public const byte EnterImageMode = 134;
    public const byte Release = 135;
    public const byte StopMedia = 150;
    public const byte FullFrame = 200;
    public const byte FullOverlay = 202;
    public const byte DeltaFrame = 204;
    public const byte Poll = 207;
    public const byte OverlayMask = 208;
}

public static class Protocol
{
    public const int PacketSize = 250;
    public const int ChunkData = 249;
    public const byte Magic1 = 0xEF, Magic2 = 0x69;
    public static ReadOnlySpan<byte> Terminator => [Magic1, Magic2];

    /// <summary>Build a 250-byte command packet.</summary>
    public static byte[] Packet(byte cmd, int length, ReadOnlySpan<byte> payload = default, byte flag = 0)
    {
        if (payload.Length > PacketSize - 10)
            throw new ArgumentException("payload too large for a command packet", nameof(payload));
        var p = new byte[PacketSize];
        p[0] = cmd;
        p[1] = Magic1;
        p[2] = Magic2;
        BinaryPrimitives.WriteInt32BigEndian(p.AsSpan(3), length);
        p[7] = flag;
        payload.CopyTo(p.AsSpan(10));
        return p;
    }

    /// <summary>Split bulk data into 250-byte writes carrying 249 data bytes each.</summary>
    public static byte[] Chunk(ReadOnlySpan<byte> data)
    {
        int chunks = (data.Length + ChunkData - 1) / ChunkData;
        var outBuf = new byte[Math.Max(chunks, 1) * PacketSize];
        for (int i = 0; i < chunks; i++)
        {
            int n = Math.Min(ChunkData, data.Length - i * ChunkData);
            data.Slice(i * ChunkData, n).CopyTo(outBuf.AsSpan(i * PacketSize));
        }
        return outBuf;
    }
}
