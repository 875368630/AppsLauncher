using System;
using System.IO;

namespace AppsLauncher;

/// <summary>
/// 单文件发布（bundle）的 exe 在改写 PE 资源后需要修复 overlay：
/// BeginUpdateResource/EndUpdateResource 会改变节表大小并截断 PE 之后的 bundle 数据，
/// 这里把原始 overlay 追加回去，并把 bundle 内所有绝对偏移与 marker 一并平移。
/// </summary>
internal static class BundlePatcher
{
    // .NET host 写入的 bundle 标记签名，紧跟在 int64 headerOffset 之后
    private static readonly byte[] BundleSignature =
    {
        0x8b, 0x12, 0x02, 0xb9, 0x6a, 0x61, 0x20, 0x38,
        0x72, 0x7b, 0x93, 0x02, 0x14, 0xd7, 0xa0, 0x32,
        0x13, 0xf5, 0xb9, 0xe6, 0xef, 0xae, 0x33, 0x18,
        0xee, 0x3b, 0x2d, 0xce, 0x24, 0xb3, 0x6a, 0xae,
    };

    /// <summary>PE 节表数据结束位置；其后的内容就是单文件 bundle 的 overlay。</summary>
    public static long GetPeSectionEnd(string path)
    {
        using FileStream stream = File.OpenRead(path);
        using BinaryReader reader = new(stream);

        stream.Position = 0x3C;
        int peHeaderOffset = reader.ReadInt32();
        if (peHeaderOffset <= 0 || peHeaderOffset + 24 > stream.Length)
        {
            throw new InvalidDataException("不是有效的 PE 文件。");
        }

        stream.Position = peHeaderOffset;
        if (reader.ReadUInt32() != 0x00004550)
        {
            throw new InvalidDataException("不是有效的 PE 文件。");
        }

        stream.Position = peHeaderOffset + 6;
        int sectionCount = reader.ReadUInt16();
        stream.Position = peHeaderOffset + 20;
        int optionalHeaderSize = reader.ReadUInt16();

        long sectionTable = peHeaderOffset + 24 + optionalHeaderSize;
        long end = 0;
        for (int i = 0; i < sectionCount; i++)
        {
            stream.Position = sectionTable + i * 40 + 16;
            uint rawSize = reader.ReadUInt32();
            uint rawPointer = reader.ReadUInt32();
            end = Math.Max(end, (long)rawPointer + rawSize);
        }

        return end;
    }

    /// <summary>在 PE 区域内查找 bundle 标记，返回 int64 headerOffset 所在位置。</summary>
    public static bool TryGetBundleMarker(string path, long sectionEnd, out long markerPosition)
    {
        markerPosition = -1;

        using FileStream stream = File.OpenRead(path);
        int length = (int)Math.Min(stream.Length, sectionEnd);
        if (length < BundleSignature.Length + 8)
        {
            return false;
        }

        byte[] buffer = new byte[length];
        stream.ReadExactly(buffer);

        int signatureIndex = buffer.AsSpan().IndexOf(BundleSignature);
        if (signatureIndex < 8)
        {
            return false;
        }

        long headerOffset = BitConverter.ToInt64(buffer, signatureIndex - 8);
        if (headerOffset <= 0 || headerOffset + 13 > stream.Length)
        {
            return false;
        }

        markerPosition = signatureIndex - 8;
        return true;
    }

    /// <summary>把原 exe 的 overlay 追加到已改写的副本上，并修正所有偏移。</summary>
    public static void MergeOverlay(string pendingExe, string sourceExe, long overlayStart)
    {
        long delta = new FileInfo(pendingExe).Length - overlayStart;

        using (FileStream source = File.OpenRead(sourceExe))
        {
            if (overlayStart < source.Length)
            {
                source.Position = overlayStart;
                using FileStream target = new(pendingExe, FileMode.Append, FileAccess.Write, FileShare.None);
                source.CopyTo(target);
            }
        }

        if (delta == 0)
        {
            return;
        }

        if (!TryGetBundleMarker(pendingExe, GetPeSectionEnd(pendingExe), out long markerPosition))
        {
            throw new InvalidDataException("未找到单文件 bundle 标记。");
        }

        FixBundleOffsets(pendingExe, markerPosition, delta);
    }

    /// <summary>把 header、文件条目里的绝对偏移以及 marker 的 headerOffset 统一加 delta。</summary>
    private static void FixBundleOffsets(string path, long markerPosition, long delta)
    {
        using FileStream stream = new(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        long headerOffset = ReadInt64(stream, markerPosition) + delta;
        stream.Position = headerOffset;

        uint major = ReadUInt32(stream);
        ReadUInt32(stream); // minor
        uint fileCount = ReadUInt32(stream);
        if (major is < 1 or > 20 || fileCount > 1_000_000)
        {
            throw new InvalidDataException("bundle header 无法识别。");
        }

        int idLength = Read7BitLength(stream);
        stream.Position += idLength;

        ShiftOffset(stream, delta);  // deps 偏移
        stream.Position += 8;        // deps 大小
        ShiftOffset(stream, delta);  // runtimeconfig 偏移
        stream.Position += 8;        // runtimeconfig 大小
        stream.Position += 8;        // flags

        for (uint i = 0; i < fileCount; i++)
        {
            ShiftOffset(stream, delta);          // 文件偏移
            stream.Position += 8;                // 原始大小
            if (major >= 6)
            {
                stream.Position += 8;            // 压缩后大小
            }

            stream.Position += 1;                // 类型
            int nameLength = Read7BitLength(stream);
            stream.Position += nameLength;
        }

        stream.Position = markerPosition;
        stream.Write(BitConverter.GetBytes(headerOffset));
    }

    private static void ShiftOffset(Stream stream, long delta)
    {
        long position = stream.Position;
        long value = ReadInt64(stream, position);
        if (value == 0)
        {
            return;
        }

        stream.Position = position;
        stream.Write(BitConverter.GetBytes(value + delta));
    }

    private static long ReadInt64(Stream stream, long position)
    {
        stream.Position = position;
        byte[] buffer = new byte[8];
        stream.ReadExactly(buffer);
        return BitConverter.ToInt64(buffer);
    }

    private static uint ReadUInt32(Stream stream)
    {
        byte[] buffer = new byte[4];
        stream.ReadExactly(buffer);
        return BitConverter.ToUInt32(buffer);
    }

    private static int Read7BitLength(Stream stream)
    {
        int value = 0;
        int shift = 0;
        while (true)
        {
            int current = stream.ReadByte();
            if (current < 0)
            {
                throw new EndOfStreamException();
            }

            value |= (current & 0x7F) << shift;
            shift += 7;
            if ((current & 0x80) == 0)
            {
                return value;
            }
        }
    }
}
