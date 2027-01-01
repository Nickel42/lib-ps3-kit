namespace LibPs3Kit;

/// <summary>
/// What to add to a game's ISO: update and DLC packages, in the order they install, and mods, each a folder of files
/// that take the place of the disc's own (a later one wins).
/// </summary>
public sealed record Ps3AddOns(IReadOnlyList<string> Packages, IReadOnlyList<string> Mods);

/// <summary>What <see cref="Ps3Converter.AddToIso"/> made: the image, and how many of the disc's files mods replaced and added.</summary>
public sealed record Ps3AddOnResult(Ps3Result Image, int PackagesAdded, int FilesReplaced, int FilesAdded);

public static partial class Ps3Converter
{
    /// <summary>The folder at a disc's root whose packages the PS3 (and RPCS3) offers to install: D001/DATA000.PKG, D002/…</summary>
    private const string ExtraFolder = "PS3_EXTRA";

    /// <summary>
    /// A game's disc (a PS3 image, or a JB folder) with updates, DLC and mods, as one decrypted ISO. Packages go in
    /// untouched, in PS3_EXTRA, which RPCS3 installs on the game's first boot; nothing in them is unwrapped or signed
    /// again. Mod files replace the disc's own. The source is only read; every file is read back and checked.
    /// </summary>
    public static Ps3AddOnResult AddToIso(string source, string output, DiscKey? key, Ps3AddOns addOns, Ps3Options? options = null,
        IProgress<OperationProgress>? progress = null, CancellationToken token = default)
    {
        options ??= new();
        var report = new ThrottledProgress(progress);
        source = Path.GetFullPath(source);
        if (string.Equals(source, Path.GetFullPath(output), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The output can't be the source image.", nameof(output));
        if (Directory.Exists(source))
        {
            RefuseInside(source, output);
            report.Report(new(OperationStage.Opening, 0, 0, source));
            return Add(Scan(source, options.IncludeUpdate, token), options);
        }
        using var disc = OpenChecked(source, key, report);
        if (disc.State is EncryptionState.Decrypted or EncryptionState.NoEncryptedRegions) key = null;
        using var view = disc.OpenDecryptedSequential(key);
        // One view for every file, so they're read one at a time: the image is one file on one drive anyway.
        return Add(TreeOf(view, options.IncludeUpdate, File.GetLastWriteTimeUtc(source)), options with { MaxParallelFiles = 1 });

        Ps3AddOnResult Add(IsoNode root, Ps3Options how)
        {
            if (root.Child("PS3_GAME")?.Child("PARAM.SFO") is not { } sfoNode)
                throw new Ps3Exception(Ps3Error.NotPs3Disc, $"{Path.GetFileName(source)} isn't a PS3 game (it has no PS3_GAME/PARAM.SFO).");
            ParamSfo? sfo;
            using (var s = sfoNode.Open()) sfo = ParamSfo.TryRead(s);

            int replaced = 0, added = 0;
            foreach (var mod in addOns.Mods)
            {
                var at = ModTarget(mod) ?? throw new DirectoryNotFoundException($"{mod} doesn't exist.");
                RefuseInside(mod, output);
                foreach (var file in Files(Scan(Path.GetFullPath(mod), includeUpdate: true, token)))
                    if (root.Put(at + file.DiscPath, file)) replaced++;
                    else added++;
            }

            // After any folders the disc has already, so its own packages (or those added before) stay first.
            var next = 1 + (root.Child(ExtraFolder)?.Children ?? []).Select(c => c.Name.Length > 1 && int.TryParse(c.Name.AsSpan(1), out var n) ? n : 0).DefaultIfEmpty().Max();
            if (next + addOns.Packages.Count > 1000) throw new Ps3Exception(Ps3Error.BadPackage, "A disc has room for 999 packages.");
            foreach (var path in addOns.Packages)
            {
                Ps3Pkg.Open(path); // a damaged one stops here, before anything is written
                root.Put($"{ExtraFolder}/D{next++:000}/DATA000.PKG", IsoNode.FromFile(path));
            }
            return new(BuildImage(root, DiscTitleId(sfo?.TitleId), sfo, output, how, report, token), addOns.Packages.Count, replaced, added);
        }
    }

    /// <summary>
    /// Where a mod's folder goes on the disc, as a prefix: "" when it holds PS3_GAME, "PS3_GAME/" when it holds USRDIR,
    /// else "PS3_GAME/USRDIR/", the game's data folder. Null when the folder doesn't exist.
    /// </summary>
    public static string? ModTarget(string folder)
    {
        if (!Directory.Exists(folder)) return null;
        bool Holds(string name) => Directory.EnumerateDirectories(folder).Any(d => Path.GetFileName(d).Equals(name, StringComparison.OrdinalIgnoreCase));
        return Holds("PS3_GAME") ? "" : Holds("USRDIR") ? "PS3_GAME/" : "PS3_GAME/USRDIR/";
    }

    /// <summary>
    /// The packages in a game's PS3_EXTRA folder, in order. Those that can't be read are left out. An image's own files
    /// needn't be decrypted unless it's a Redump one; without its key, that gives an empty list.
    /// </summary>
    public static IReadOnlyList<Ps3Pkg> PackagesOn(string source, DiscKey? key = null)
    {
        if (Directory.Exists(source)) return Read(Scan(Path.GetFullPath(source), includeUpdate: false, default));
        using var disc = Ps3Disc.Open(source);
        if (disc.State is EncryptionState.Encrypted or EncryptionState.Unknown && key is null) return [];
        using var view = disc.OpenDecrypted(disc.State is EncryptionState.Encrypted or EncryptionState.Unknown ? key : null);
        return Read(TreeOf(view, includeUpdate: false, default));

        static List<Ps3Pkg> Read(IsoNode root)
        {
            var found = new List<Ps3Pkg>();
            foreach (var folder in (root.Child(ExtraFolder)?.Children ?? []).OrderBy(c => c.Name, StringComparer.Ordinal))
            {
                if (folder.Child("DATA000.PKG") is not { IsDirectory: false } file) continue;
                try { found.Add(Ps3Pkg.Open(() => file.Open(), file.DiscPath)); }
                catch (Ps3Exception) { }
            }
            return found;
        }
    }

    private static IEnumerable<IsoNode> Files(IsoNode node) =>
        node.Children.SelectMany(c => c.IsDirectory ? Files(c) : [c]);

    /// <summary>A disc image's tree, its files read through <paramref name="view"/> (one at a time).</summary>
    private static IsoNode TreeOf(Stream view, bool includeUpdate, DateTime time)
    {
        var fs = Iso9660Volume.TryOpen(view) ?? throw new Ps3Exception(Ps3Error.BadFilesystem, "The image's filesystem can't be read.");
        var root = IsoNode.Root(time);
        var folders = new Dictionary<string, IsoNode>(StringComparer.Ordinal) { [""] = root };
        foreach (var e in fs.Entries())
        {
            if (!includeUpdate && InUpdate(e.Path)) continue;
            var parent = folders[e.Path.Length == e.Name.Length ? "" : e.Path[..^(e.Name.Length + 1)]];
            var node = e.IsDirectory ? IsoNode.Folder(e.Name, e.Path, time)
                : new IsoNode { Name = e.Name, Source = "", DiscPath = e.Path, Size = e.Size, Time = time, Reader = () => Iso9660Volume.OpenFile(view, e) };
            parent.Children.Add(node);
            if (e.IsDirectory) folders[e.Path] = node;
        }
        return root;
    }
}
