using System.Security.Cryptography;
using System.Text;
using System.Buffers.Binary;

namespace LibPs3Kit;

public static partial class Ps3Converter
{
    /// <summary>
    /// A package's files unpacked into <paramref name="outputFolder"/> as it would install them (PARAM.SFO, USRDIR/…),
    /// each read back and checked. Files under a license stay encrypted: they still need it (its .rap) to run.
    /// </summary>
    public static Ps3Result PkgToFolder(string source, string outputFolder, Ps3Options? options = null,
        IProgress<OperationProgress>? progress = null, CancellationToken token = default) =>
        PkgToFolder([source], outputFolder, options, progress, token);

    /// <summary>
    /// Several packages unpacked into one folder, as installing them one after the other would leave it: a game, then
    /// its updates and DLC, a later one's files taking the place of an earlier one's. They must install to one folder.
    /// </summary>
    public static Ps3Result PkgToFolder(IReadOnlyList<string> sources, string outputFolder, Ps3Options? options = null,
        IProgress<OperationProgress>? progress = null, CancellationToken token = default)
    {
        options ??= new();
        var report = new ThrottledProgress(progress);
        var packages = OpenAll(sources, report);
        var pkg = packages[0];
        if (packages.FirstOrDefault(p => !p.InstallDirectory.Equals(pkg.InstallDirectory, StringComparison.OrdinalIgnoreCase)) is { } other)
            throw new Ps3Exception(Ps3Error.BadPackage, $"{other.Title} installs to {other.InstallDirectory}, not to {pkg.InstallDirectory}, so they can't share a folder.");
        // As when they're installed: of two entries for one name, the last one stays.
        var files = packages.SelectMany((p, i) => p.Entries.Where(e => !e.IsDirectory).Select(e => (Package: p, Index: i, Entry: e)))
            .GroupBy(f => f.Entry.Path, StringComparer.OrdinalIgnoreCase).Select(g => g.Last())
            .OrderBy(f => f.Index).ThenBy(f => f.Entry.Offset).ToList();
        var folders = packages.SelectMany(p => p.Entries).Where(e => e.IsDirectory).ToList();
        // A path an update spells in another case is still the game's: one file, by its first spelling, on a case-sensitive disk too.
        var spelled = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string Spelled(string path)
        {
            var at = "";
            foreach (var name in path.Split('/'))
            {
                var next = at.Length == 0 ? name : $"{at}/{name}";
                if (!spelled.TryGetValue(next, out at!)) spelled[next] = at = next;
            }
            return at;
        }
        foreach (var e in packages.SelectMany(p => p.Entries)) Spelled(e.Path);

        var final = Path.GetFullPath(outputFolder);
        PrepareOutput(final, options.Overwrite, isFolder: true);
        var partial = final + ".partial";
        if (Directory.Exists(partial)) Directory.Delete(partial, recursive: true);
        long total = files.Sum(f => f.Entry.Size), done = 0;
        try
        {
            Directory.CreateDirectory(partial);
            foreach (var f in folders) Directory.CreateDirectory(SafeJoin(partial, Spelled(f.Path)));
            byte[] a = new byte[options.ChunkSize], b = new byte[options.ChunkSize];
            var hashes = new Dictionary<Ps3PkgEntry, byte[]>();
            foreach (var (from, _, f) in files)
            {
                token.ThrowIfCancellationRequested();
                var path = SafeJoin(partial, Spelled(f.Path));
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                using var input = from.OpenFile(f);
                using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
                using (var outFile = CreateOutput(path, f.Size))
                    Pump(input, a, b, null, (chunk, n) => WriteAndHash(outFile, sha, chunk, n),
                        n => report.Report(new(OperationStage.Extracting, done += n, total, f.Path)), token);
                hashes[f] = sha.GetHashAndReset();
            }

            Ps3Verification? verification = null;
            if (options.Verify)
            {
                var problems = new List<string>();
                long read = 0;
                foreach (var (_, _, f) in files)
                {
                    using var s = new FileStream(SafeJoin(partial, Spelled(f.Path)), FileMode.Open, FileAccess.Read, FileShare.Read, 0, FileOptions.SequentialScan);
                    if (s.Length != f.Size || !HashOf(s, f.Size, a, b, n => report.Report(new(OperationStage.Verifying, read += n, total)), token).AsSpan().SequenceEqual(hashes[f]))
                        problems.Add($"{f.Path} doesn't read back as written");
                }
                verification = new(problems.Count == 0, problems.Take(20).ToList());
                if (!verification.Success) throw new Ps3Exception(Ps3Error.VerifyFailed, "The folder failed its check: " + string.Join("; ", verification.Problems));
            }
            if (Directory.Exists(final)) Directory.Delete(final, recursive: true);
            Directory.Move(partial, final);
            report.Report(new(OperationStage.Finished, total, total));
            return new Ps3Result(final, done, files.Count, verification, pkg.TitleId, pkg.Title);
        }
        catch
        {
            TryDelete(partial, isFolder: true);
            throw;
        }
    }

    /// <summary>
    /// A game's package as an install disc: an ISO with the untouched package in PS3_GAME/PKGDIR and no program of its
    /// own. RPCS3 installs the package when the ISO is booted, and the game then runs from its virtual hard drive.
    /// (A PSN game can't run off a disc: its program is made to start from the hard drive.)
    /// </summary>
    public static Ps3Result PkgToInstallIso(string source, string output, Ps3Options? options = null,
        IProgress<OperationProgress>? progress = null, CancellationToken token = default) =>
        PkgToInstallIso([source], output, options, progress, token);

    /// <summary>An install disc of a game's package and, after it, its updates and DLC, which install in that order.</summary>
    public static Ps3Result PkgToInstallIso(IReadOnlyList<string> sources, string output, Ps3Options? options = null,
        IProgress<OperationProgress>? progress = null, CancellationToken token = default)
    {
        options ??= new();
        var report = new ThrottledProgress(progress);
        var pkg = OpenAll(sources, report)[0];
        var path = Path.GetFullPath(sources[0]);
        if (sources.Count > 99) throw new Ps3Exception(Ps3Error.BadPackage, "An install disc has room for 99 packages.");
        if (pkg.Kind != Ps3PkgKind.Game || pkg.Entries.LastOrDefault(e => Is(e, "PARAM.SFO")) is not { } sfoEntry || pkg.Sfo is null || pkg.TitleId is null)
            throw new Ps3Exception(Ps3Error.BadPackage, $"{Path.GetFileName(path)} isn't a game, so it can't have a disc of its own; add it to its game's ISO instead.");
        byte[] Bytes(Ps3PkgEntry e)
        {
            using var s = pkg.OpenFile(e);
            var data = new byte[e.Size];
            s.ReadExactly(data);
            return data;
        }
        var sfo = Bytes(sfoEntry);
        ParamSfo.TrySetText(sfo, "CATEGORY", "DG"); // a disc's
        var time = File.GetLastWriteTimeUtc(path);
        var root = IsoNode.Root(time);
        root.Put("PS3_DISC.SFB", IsoNode.FromBytes(DiscSfb(DiscTitleId(pkg.TitleId)!), time));
        root.Put("PS3_GAME/PARAM.SFO", IsoNode.FromBytes(sfo, time));
        if (pkg.Entries.LastOrDefault(e => Is(e, "ICON0.PNG")) is { Size: < 16 << 20 } icon) root.Put("PS3_GAME/ICON0.PNG", IsoNode.FromBytes(Bytes(icon), time));
        for (var i = 0; i < sources.Count; i++)
            root.Put($"PS3_GAME/PKGDIR/PKG{i + 1:00}/INSTALL.PKG", IsoNode.FromFile(Path.GetFullPath(sources[i])));
        return BuildImage(root, DiscTitleId(pkg.TitleId), pkg.Sfo, output, options, report, token);

        static bool Is(Ps3PkgEntry e, string name) => !e.IsDirectory && e.Path.Equals(name, StringComparison.OrdinalIgnoreCase);
    }

    private static List<Ps3Pkg> OpenAll(IReadOnlyList<string> sources, ThrottledProgress report)
    {
        if (sources.Count == 0) throw new ArgumentException("No package was given.", nameof(sources));
        report.Report(new(OperationStage.Opening, 0, 0, sources[0]));
        return sources.Select(Ps3Pkg.Open).ToList();
    }

    /// <summary>A PS3_DISC.SFB: two values, the "g" (game) flag and the title ID, in the layout every disc's has.</summary>
    private static byte[] DiscSfb(string titleId)
    {
        var data = new byte[0x600];
        ".SFB"u8.CopyTo(data);
        data[5] = 1; // version 1.0
        void Value(int at, string key, int offset, int length, string text)
        {
            Encoding.ASCII.GetBytes(key).CopyTo(data, at);
            BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(at + 0x10), offset);
            BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(at + 0x14), length);
            Encoding.ASCII.GetBytes(text).AsSpan(0, Math.Min(text.Length, length)).CopyTo(data.AsSpan(offset));
        }
        Value(0x20, "HYBRID_FLAG", 0x200, 0x20, "g");
        Value(0x40, "TITLE_ID", 0x220, 0x10, titleId);
        return data;
    }
}
