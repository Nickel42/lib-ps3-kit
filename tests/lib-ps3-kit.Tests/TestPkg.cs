using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace LibPs3Kit.Tests;

/// <summary>Builds small PS3 packages, with a cipher written separately from the library's (byte by byte, from the format's description).</summary>
internal static class TestPkg
{
    private static readonly byte[] Iv = [.. Enumerable.Range(0, 15).Select(i => (byte)(i * 17 + 3)), 0xFE]; // the counter carries into the next byte
    private static readonly byte[] Digest = [.. Enumerable.Range(0, 16).Select(i => (byte)(200 - i))];

    public static byte[] Build(string contentId, IEnumerable<(string Path, byte[]? Data)> files, bool debug = false, uint drm = 3, uint contentType = 4,
        uint flags = 0, string? installDir = null)
    {
        var list = files.ToList();
        var body = new MemoryStream();
        body.Write(new byte[list.Count * 32]);
        void Align() { while (body.Length % 16 != 0) body.WriteByte(0); }
        var names = list.Select(f => { Align(); var at = body.Length; var n = Encoding.UTF8.GetBytes(f.Path); body.Write(n); return (at, n.Length); }).ToList();
        var datas = list.Select(f => { Align(); var at = body.Length; body.Write(f.Data ?? []); return at; }).ToList();
        Align();
        var data = body.ToArray();
        for (var i = 0; i < list.Count; i++)
        {
            var e = data.AsSpan(i * 32);
            BinaryPrimitives.WriteUInt32BigEndian(e, (uint)names[i].at);
            BinaryPrimitives.WriteUInt32BigEndian(e[4..], (uint)names[i].Length);
            BinaryPrimitives.WriteInt64BigEndian(e[8..], datas[i]);
            BinaryPrimitives.WriteInt64BigEndian(e[16..], list[i].Data?.Length ?? 0);
            BinaryPrimitives.WriteUInt32BigEndian(e[24..], 0x80000000 | (list[i].Data is null ? 4u : 3u));
        }
        Cipher(data, debug);

        var meta = new MemoryStream();
        var items = 0;
        void Meta(uint id, byte[] v) { meta.Write(Be(id)); meta.Write(Be((uint)v.Length)); meta.Write(v); items++; }
        Meta(1, Be(drm)); Meta(2, Be(contentType)); Meta(3, Be(flags));
        if (installDir is not null) Meta(0xA, [.. new byte[8], .. Encoding.ASCII.GetBytes(installDir), 0]);
        var dataAt = 0x200;
        var pkg = new byte[dataAt + data.Length + 0x60];
        "\x7FPKG"u8.CopyTo(pkg);
        pkg[4] = debug ? (byte)0 : (byte)0x80; pkg[7] = 1;
        Be(0xC0).CopyTo(pkg, 8); Be((uint)items).CopyTo(pkg, 0xC); Be((uint)meta.Length).CopyTo(pkg, 0x10); Be((uint)list.Count).CopyTo(pkg, 0x14);
        BinaryPrimitives.WriteInt64BigEndian(pkg.AsSpan(0x18), pkg.Length);
        BinaryPrimitives.WriteInt64BigEndian(pkg.AsSpan(0x20), dataAt);
        BinaryPrimitives.WriteInt64BigEndian(pkg.AsSpan(0x28), data.Length);
        Encoding.ASCII.GetBytes(contentId).CopyTo(pkg, 0x30);
        Digest.CopyTo(pkg, 0x60); Iv.CopyTo(pkg, 0x70);
        meta.ToArray().CopyTo(pkg, 0xC0);
        data.CopyTo(pkg, dataAt);
        return pkg;
    }

    private static byte[] Be(uint v) { var b = new byte[4]; BinaryPrimitives.WriteUInt32BigEndian(b, v); return b; }

    private static void Cipher(byte[] data, bool debug)
    {
        using var aes = Aes.Create();
        aes.Key = Convert.FromHexString("2E7B71D7C9C9A14EA3221F188828B8F8");
        var counter = (byte[])Iv.Clone();
        for (var block = 0; block * 16 < data.Length; block++)
        {
            byte[] pad;
            if (debug)
            {
                var input = new byte[64];
                Digest.AsSpan(0, 8).CopyTo(input); Digest.AsSpan(0, 8).CopyTo(input.AsSpan(8));
                Digest.AsSpan(8, 8).CopyTo(input.AsSpan(16)); Digest.AsSpan(8, 8).CopyTo(input.AsSpan(24));
                BinaryPrimitives.WriteInt64BigEndian(input.AsSpan(56), block);
                pad = SHA1.HashData(input);
            }
            else
            {
                pad = aes.EncryptEcb(counter, PaddingMode.None);
                for (var i = 15; i >= 0 && ++counter[i] == 0; i--) { }
            }
            for (var i = 0; i < 16 && block * 16 + i < data.Length; i++) data[block * 16 + i] ^= pad[i];
        }
    }

    /// <summary>A PARAM.SFO with these text values, each with 16 spare bytes.</summary>
    public static byte[] Sfo(params (string Key, string Value)[] values)
    {
        var sorted = values.OrderBy(v => v.Key, StringComparer.Ordinal).ToList();
        int keyTable = 20 + sorted.Count * 16, keySize = (sorted.Sum(v => v.Key.Length + 1) + 3) & ~3, dataTable = keyTable + keySize;
        var rooms = sorted.Select(v => (v.Value.Length + 1 + 16 + 3) & ~3).ToList();
        var d = new byte[dataTable + rooms.Sum()];
        "\0PSF"u8.CopyTo(d); d[4] = 1; d[5] = 1;
        BinaryPrimitives.WriteInt32LittleEndian(d.AsSpan(8), keyTable);
        BinaryPrimitives.WriteInt32LittleEndian(d.AsSpan(12), dataTable);
        BinaryPrimitives.WriteInt32LittleEndian(d.AsSpan(16), sorted.Count);
        int k = 0, v0 = 0;
        for (var i = 0; i < sorted.Count; i++)
        {
            var e = d.AsSpan(20 + i * 16);
            BinaryPrimitives.WriteUInt16LittleEndian(e, (ushort)k);
            BinaryPrimitives.WriteUInt16LittleEndian(e[2..], 0x0204);
            BinaryPrimitives.WriteInt32LittleEndian(e[4..], sorted[i].Value.Length + 1);
            BinaryPrimitives.WriteInt32LittleEndian(e[8..], rooms[i]);
            BinaryPrimitives.WriteInt32LittleEndian(e[12..], v0);
            Encoding.ASCII.GetBytes(sorted[i].Key).CopyTo(d, keyTable + k);
            Encoding.ASCII.GetBytes(sorted[i].Value).CopyTo(d, dataTable + v0);
            k += sorted[i].Key.Length + 1; v0 += rooms[i];
        }
        return d;
    }

    public static byte[] Bytes(int length, int seed)
    {
        var b = new byte[length];
        new Random(seed).NextBytes(b);
        return b;
    }
}
