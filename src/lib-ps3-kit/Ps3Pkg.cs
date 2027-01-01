using System.Buffers.Binary;
using System.Text;

namespace LibPs3Kit;

/// <summary>What a PS3 package installs.</summary>
public enum Ps3PkgKind
{
    /// <summary>Something that starts on its own: a PSN game, demo or app, a PS1, PS2 or PSP classic.</summary>
    Game,
    /// <summary>A patch for a game (its "patch" flag is set).</summary>
    Update,
    /// <summary>Extra content for a game: DLC, or just the file that unlocks it.</summary>
    Dlc,
    /// <summary>A theme, an avatar, a system module…: nothing a game uses.</summary>
    Other,
}

/// <summary>A file or folder in a package; <see cref="Path"/> uses '/' and is relative to the folder it installs to.</summary>
public sealed record Ps3PkgEntry(string Path, bool IsDirectory, long Offset, long Size, uint Type);

/// <summary>
/// A PS3 package (.pkg): its header, metadata, file list and PARAM.SFO. Opening reads and decrypts those only.
/// Every offset, size and name is checked, so a damaged or hostile package can't read or write anywhere else.
/// </summary>
public sealed class Ps3Pkg
{
    /// <summary>How much of the start of a file <see cref="IsPs3Package(ReadOnlySpan{byte})"/> needs.</summary>
    public const int ProbeSize = 8;

    private const int HeaderSize = 0x80, EntrySize = 32, MaxEntries = 1 << 20, MaxMetadata = 256, MaxName = 1024;
    private const uint PspEntry = 0x10000000;
    private const uint PatchFlag = 0x10;

    private readonly Func<Stream> _open;
    private readonly byte[] _digest, _iv;
    private readonly long _dataOffset;

    public string ContentId { get; }
    /// <summary>The title ID ("BLUS30443"): the PARAM.SFO's, else the content ID's.</summary>
    public string? TitleId { get; }
    /// <summary>The folder in dev_hdd0/game it installs to; often the title ID.</summary>
    public string InstallDirectory { get; }
    public uint DrmType { get; }
    public uint ContentType { get; }
    public Ps3PkgKind Kind { get; }
    public bool IsDebug { get; }
    /// <summary>The package's size in bytes, as its header gives it.</summary>
    public long Size { get; }
    public ParamSfo? Sfo { get; }
    public IReadOnlyList<Ps3PkgEntry> Entries { get; }

    /// <summary>The PARAM.SFO's title, else the content ID.</summary>
    public string Title => Sfo?.Title is { Length: > 0 } t ? string.Join(' ', t.Split((char[])['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) : ContentId;

    /// <summary>An update's version ("01.05"), or null.</summary>
    public string? Version => Sfo?.AppVersion ?? Sfo?.Version;

    /// <summary>Its content is tied to a bought license (network or local DRM): a .rap file, unless the console holds one.</summary>
    public bool NeedsLicense => DrmType is 1 or 2;

    /// <summary>Whether a file starts like a PS3 package (not a PSP, PS Vita or PS4 one), from its first <see cref="ProbeSize"/> bytes.</summary>
    public static bool IsPs3Package(ReadOnlySpan<byte> start) =>
        start.Length >= ProbeSize && start[..4].SequenceEqual("\x7FPKG"u8) && start[4] is 0x80 or 0x00 && start[5] == 0 && start[6] == 0 && start[7] == 1;

    public static bool IsPs3Package(string path)
    {
        try
        {
            using var s = File.OpenRead(path);
            Span<byte> head = stackalloc byte[ProbeSize];
            return s.ReadAtLeast(head, ProbeSize, throwOnEndOfStream: false) == ProbeSize && IsPs3Package(head);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <exception cref="Ps3Exception"><see cref="Ps3Error.BadPackage"/>: not a PS3 package, damaged, or incomplete.</exception>
    public static Ps3Pkg Open(string path) =>
        Open(() => new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 0), System.IO.Path.GetFileName(path));

    /// <summary>A package read through <paramref name="open"/> (a file inside a disc image, say), called for every pass over it.</summary>
    internal static Ps3Pkg Open(Func<Stream> open, string name) => new(open, name);

    private Ps3Pkg(Func<Stream> open, string name)
    {
        _open = open;
        using var s = open();
        var h = new byte[HeaderSize];
        if (!Iso9660Volume.ReadAt(s, 0, h) || !IsPs3Package(h)) throw Bad(name, "isn't a PS3 package");
        IsDebug = h[4] == 0;
        long metaOffset = BinaryPrimitives.ReadUInt32BigEndian(h.AsSpan(0x08));
        var metaCount = BinaryPrimitives.ReadUInt32BigEndian(h.AsSpan(0x0C));
        var count = BinaryPrimitives.ReadUInt32BigEndian(h.AsSpan(0x14));
        var size = BinaryPrimitives.ReadUInt64BigEndian(h.AsSpan(0x18));
        var dataOffset = BinaryPrimitives.ReadUInt64BigEndian(h.AsSpan(0x20));
        var dataSize = BinaryPrimitives.ReadUInt64BigEndian(h.AsSpan(0x28));
        if (size > (ulong)s.Length)
            throw Bad(name, $"is incomplete: {s.Length:N0} of {size:N0} bytes (a package split into parts has to be joined first)");
        if (dataOffset > size || dataSize > size - dataOffset || count > MaxEntries || count * (ulong)EntrySize > dataSize || metaCount > MaxMetadata)
            throw Bad(name, "is damaged (its header doesn't add up)");
        Size = (long)size;
        _dataOffset = (long)dataOffset;
        ContentId = Encoding.ASCII.GetString(h, 0x30, 0x30).TrimEnd('\0');
        _digest = h[0x60..0x70];
        _iv = h[0x70..0x80];

        // The content ID holds the title ID: UP0001-BLUS30443_00-…
        var fromId = ContentId.Length >= 16 ? ContentId[7..16] : null;
        var install = fromId ?? "";
        uint flags = 0;
        var at = metaOffset;
        var item = new byte[8];
        for (var i = 0; i < metaCount; i++)
        {
            if (!Iso9660Volume.ReadAt(s, at, item)) throw Bad(name, "is damaged (its metadata is cut off)");
            var id = BinaryPrimitives.ReadUInt32BigEndian(item);
            var length = BinaryPrimitives.ReadUInt32BigEndian(item.AsSpan(4));
            if (length > 0x1000) throw Bad(name, "is damaged (its metadata doesn't add up)");
            var value = new byte[length];
            if (!Iso9660Volume.ReadAt(s, at + 8, value)) throw Bad(name, "is damaged (its metadata is cut off)");
            switch (id)
            {
                case 1 when length >= 4: DrmType = BinaryPrimitives.ReadUInt32BigEndian(value); break;
                case 2 when length >= 4: ContentType = BinaryPrimitives.ReadUInt32BigEndian(value); break;
                case 3 when length >= 4: flags = BinaryPrimitives.ReadUInt32BigEndian(value); break;
                case 0xA when length > 8: install = Encoding.ASCII.GetString(value, 8, value.Length - 8).TrimEnd('\0'); break;
            }
            at += 8 + length;
        }

        Entries = ReadEntries(s, name, (int)count, (long)dataSize);
        if (Entries.LastOrDefault(e => !e.IsDirectory && e.Path.Equals("PARAM.SFO", StringComparison.OrdinalIgnoreCase)) is { } sfo)
        {
            using var file = OpenFile(sfo);
            Sfo = ParamSfo.TryRead(file);
        }
        TitleId = Sfo?.TitleId is { Length: > 0 } t ? t : fromId;
        InstallDirectory = IsSafeName(install) ? install : throw Bad(name, "has an unsafe folder name");
        Kind = KindOf(ContentType, flags, Sfo?.Category);
    }

    private static Ps3PkgKind KindOf(uint contentType, uint flags, string? category)
    {
        if (contentType is 0x09 or 0x0A or 0x0C or 0x0D or 0x11) return Ps3PkgKind.Other; // theme, widget, system module, avatar, memory card
        if ((flags & PatchFlag) != 0) return Ps3PkgKind.Update;
        // "GD" (game data) can't start on its own; neither can a package with no PARAM.SFO, which only adds files.
        return category is null or "GD" ? Ps3PkgKind.Dlc : Ps3PkgKind.Game;
    }

    private List<Ps3PkgEntry> ReadEntries(Stream s, string name, int count, long dataSize)
    {
        using var cipher = new PkgCipher(IsDebug, _digest, _iv);
        using var psp = new PkgCipher(IsDebug, _digest, _iv, psp: true);
        var table = new byte[count * EntrySize];
        if (!Iso9660Volume.ReadAt(s, _dataOffset, table)) throw Bad(name, "is damaged (its file list is cut off)");
        cipher.Apply(0, table);
        var entries = new List<Ps3PkgEntry>(count);
        for (var i = 0; i < count; i++)
        {
            var e = table.AsSpan(i * EntrySize, EntrySize);
            long nameOffset = BinaryPrimitives.ReadUInt32BigEndian(e), nameSize = BinaryPrimitives.ReadUInt32BigEndian(e[4..]);
            var offset = BinaryPrimitives.ReadUInt64BigEndian(e[8..]);
            var size = BinaryPrimitives.ReadUInt64BigEndian(e[16..]);
            var type = BinaryPrimitives.ReadUInt32BigEndian(e[24..]);
            if (nameSize == 0) continue;
            if (nameSize > MaxName || nameOffset + nameSize > dataSize || size > (ulong)dataSize || offset > (ulong)dataSize - size)
                throw Bad(name, "is damaged, or encrypted in a way NoIntrovert doesn't know (its file list doesn't add up)");
            var raw = new byte[nameSize];
            if (!Iso9660Volume.ReadAt(s, _dataOffset + nameOffset, raw)) throw Bad(name, "is damaged (a file name is cut off)");
            ((type & PspEntry) != 0 ? psp : cipher).Apply(nameOffset, raw);
            var path = Encoding.UTF8.GetString(raw).TrimEnd('\0').TrimEnd('/');
            if (path.Length == 0) continue;
            if (!path.Split('/').All(IsSafeName)) throw Bad(name, $"holds a name that can't be unpacked safely: \"{path}\"");
            var isFolder = (type & 0xFF) is 4 or 0x12;
            entries.Add(new(path, isFolder, (long)offset, isFolder ? 0 : (long)size, type));
        }
        return entries;
    }

    private static bool IsSafeName(string part) =>
        part.Length > 0 && part is not ("." or "..") && part.IndexOfAny(['/', '\\', ':', '*', '?', '"', '<', '>', '|', '\uFFFD']) < 0 && !part.Any(char.IsControl);

    private static Ps3Exception Bad(string name, string why) => new(Ps3Error.BadPackage, $"{name} {why}.");

    /// <summary>One file's bytes, unwrapped, on a handle of its own.</summary>
    public Stream OpenFile(Ps3PkgEntry entry)
    {
        if (entry.IsDirectory) throw new ArgumentException("A folder has no data to read.", nameof(entry));
        return new EntryStream(_open(), new PkgCipher(IsDebug, _digest, _iv, (entry.Type & PspEntry) != 0), _dataOffset, entry.Offset, entry.Size);
    }

    private sealed class EntryStream(Stream inner, PkgCipher cipher, long dataOffset, long start, long length) : Stream
    {
        private long _position;
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => _position; set => _position = Math.Clamp(value, 0, length); }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            var n = (int)Math.Min(buffer.Length, length - _position);
            if (n <= 0) return 0;
            inner.Position = dataOffset + start + _position;
            n = inner.Read(buffer[..n]);
            if (n == 0) throw new EndOfStreamException("The package ends too early.");
            cipher.Apply(start + _position, buffer[..n]);
            _position += n;
            return n;
        }

        public override long Seek(long offset, SeekOrigin origin) =>
            Position = origin switch { SeekOrigin.Begin => offset, SeekOrigin.Current => _position + offset, _ => length + offset };
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) { inner.Dispose(); cipher.Dispose(); }
            base.Dispose(disposing);
        }
    }
}
