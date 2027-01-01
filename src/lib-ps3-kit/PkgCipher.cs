using System.Buffers.Binary;
using System.Security.Cryptography;

namespace LibPs3Kit;

/// <summary>
/// The stream cipher over a package's data area, seekable to any byte. A retail package is AES-128-CTR with the
/// package key every PS3 has and the header's IV; a debug package XORs with SHA-1 of the header's QA digest and the
/// block number. It covers the package's wrapping only: licensed files inside stay encrypted for their license.
/// </summary>
internal sealed class PkgCipher : IDisposable
{
    // The public package keys, as published on the PS3 developer wiki and in RPCS3: PS3 content, and entries marked PSP.
    private static readonly byte[] Ps3Key = [0x2E, 0x7B, 0x71, 0xD7, 0xC9, 0xC9, 0xA1, 0x4E, 0xA3, 0x22, 0x1F, 0x18, 0x88, 0x28, 0xB8, 0xF8];
    private static readonly byte[] PspKey = [0x07, 0xF2, 0xC6, 0x82, 0x90, 0xB5, 0x0D, 0x2C, 0x33, 0x81, 0x8D, 0x70, 0x9B, 0x60, 0xE6, 0x2B];
    private const int Block = 16, Batch = 4096;

    private readonly Aes? _aes;
    private readonly byte[] _iv;
    private readonly byte[] _digest;
    private readonly byte[] _pad = new byte[Batch * Block];

    public PkgCipher(bool debug, ReadOnlySpan<byte> qaDigest, ReadOnlySpan<byte> iv, bool psp = false)
    {
        _iv = iv.ToArray();
        _digest = qaDigest.ToArray();
        if (debug) return;
        _aes = Aes.Create();
        _aes.Key = psp ? PspKey : Ps3Key;
    }

    /// <summary>Decrypts (or encrypts: it's the same) <paramref name="data"/>, which starts at <paramref name="offset"/> in the data area.</summary>
    public void Apply(long offset, Span<byte> data)
    {
        while (data.Length > 0)
        {
            var skip = (int)(offset % Block);
            var n = Math.Min(data.Length, _pad.Length - skip);
            var blocks = (skip + n + Block - 1) / Block;
            var pad = _pad.AsSpan(0, blocks * Block);
            if (_aes is not null) CtrPad(offset / Block, pad);
            else DebugPad(offset / Block, pad);
            for (var i = 0; i < n; i++) data[i] ^= pad[skip + i];
            data = data[n..];
            offset += n;
        }
    }

    private void CtrPad(long block, Span<byte> pad)
    {
        var counter = BinaryPrimitives.ReadUInt128BigEndian(_iv) + (UInt128)block;
        for (var i = 0; i < pad.Length; i += Block) BinaryPrimitives.WriteUInt128BigEndian(pad[i..], counter++);
        _aes!.EncryptEcb(pad, pad, PaddingMode.None);
    }

    private void DebugPad(long block, Span<byte> pad)
    {
        Span<byte> input = stackalloc byte[64], hash = stackalloc byte[20];
        input.Clear();
        _digest.AsSpan(0, 8).CopyTo(input);
        _digest.AsSpan(0, 8).CopyTo(input[8..]);
        _digest.AsSpan(8, 8).CopyTo(input[16..]);
        _digest.AsSpan(8, 8).CopyTo(input[24..]);
        for (var i = 0; i < pad.Length; i += Block)
        {
            BinaryPrimitives.WriteInt64BigEndian(input[56..], block++);
            SHA1.HashData(input, hash);
            hash[..Block].CopyTo(pad[i..]);
        }
    }

    public void Dispose() => _aes?.Dispose();
}
