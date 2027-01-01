using System.Buffers.Binary;
using Xunit;

namespace LibPs3Kit.Tests;

public class PkgTests
{
    private const string GameId = "UP0001-NPUB30000_00-TESTGAME00000000";
    private const string DiscId = "UP0001-BLUS12345_00-";
    private static readonly byte[] Eboot = [.. "SCE\0"u8, .. TestPkg.Bytes(5000, 1)];
    private static readonly byte[] Big = TestPkg.Bytes(100_003, 2);

    private static byte[] Game(bool debug = false, uint drm = 3) => TestPkg.Build(GameId,
    [
        ("PARAM.SFO", TestPkg.Sfo(("APP_VER", "01.00"), ("CATEGORY", "HG"), ("TITLE", "Test PSN Game"), ("TITLE_ID", "NPUB30000"))),
        ("ICON0.PNG", TestPkg.Bytes(77, 3)), ("USRDIR", null), ("USRDIR/EBOOT.BIN", Eboot), ("USRDIR/data", null), ("USRDIR/data/big.dat", Big), ("USRDIR/empty.txt", []),
    ], debug, drm, contentType: 5);

    private static byte[] Update(string version = "01.05") => TestPkg.Build(DiscId + "UPDATE0000000000",
        [("PARAM.SFO", TestPkg.Sfo(("APP_VER", version), ("CATEGORY", "GD"), ("TITLE", "Test\nGame"), ("TITLE_ID", "BLUS12345"))), ("USRDIR", null), ("USRDIR/EBOOT.BIN", Eboot)], flags: 0x10);

    private static byte[] Dlc() => TestPkg.Build(DiscId + "DLC0000000000001", [("USRDIR", null), ("USRDIR/dlc1.edat", TestPkg.Bytes(900, 5))], drm: 2, installDir: "BLUS12345DLC");

    private static string Write(TempDir dir, string name, byte[] data)
    {
        var path = dir.Combine(name);
        File.WriteAllBytes(path, data);
        return path;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_package_unpacks_as_it_was_packed(bool debug)
    {
        using var dir = new TempDir();
        var path = Write(dir, "game.pkg", Game(debug));
        var pkg = Ps3Pkg.Open(path);
        Assert.Equal((Ps3PkgKind.Game, "NPUB30000", "NPUB30000", "Test PSN Game", debug), (pkg.Kind, pkg.TitleId, pkg.InstallDirectory, pkg.Title, pkg.IsDebug));
        Assert.False(pkg.NeedsLicense);
        foreach (var chunk in new[] { 7, 4096, 4 << 20 })
        {
            var output = dir.Combine("out" + chunk);
            var r = Ps3Converter.PkgToFolder(path, output, new Ps3Options { ChunkSize = chunk });
            Assert.True(r.Verification!.Success);
            Assert.Equal(5, r.FilesWritten);
            Assert.Equal(Eboot, File.ReadAllBytes(Path.Combine(output, "USRDIR", "EBOOT.BIN")));
            Assert.Equal(Big, File.ReadAllBytes(Path.Combine(output, "USRDIR", "data", "big.dat")));
            Assert.Empty(File.ReadAllBytes(Path.Combine(output, "USRDIR", "empty.txt")));
        }
    }

    [Fact]
    public void Updates_and_DLC_are_told_apart()
    {
        using var dir = new TempDir();
        var update = Ps3Pkg.Open(Write(dir, "u.pkg", Update()));
        Assert.Equal((Ps3PkgKind.Update, "01.05", "BLUS12345", "Test Game"), (update.Kind, update.Version, update.TitleId, update.Title));
        var dlc = Ps3Pkg.Open(Write(dir, "d.pkg", Dlc()));
        Assert.Equal((Ps3PkgKind.Dlc, "BLUS12345", "BLUS12345DLC", true), (dlc.Kind, dlc.TitleId, dlc.InstallDirectory, dlc.NeedsLicense));
    }

    [Fact]
    public void Damaged_unsafe_and_foreign_packages_are_refused()
    {
        using var dir = new TempDir();
        void Refused(byte[] data)
        {
            var path = Write(dir, "bad.pkg", data);
            Assert.Equal(Ps3Error.BadPackage, Assert.Throws<Ps3Exception>(() => Ps3Converter.PkgToFolder(path, dir.Combine("out"))).Error);
            Assert.False(Directory.Exists(dir.Combine("out")) || Directory.Exists(dir.Combine("out.partial")));
        }
        Refused([]);
        Refused(Game()[..5000]);
        var vita = Game(); vita[7] = 2; Refused(vita);
        var many = Game(); BinaryPrimitives.WriteUInt32BigEndian(many.AsSpan(0x14), uint.MaxValue); Refused(many);
        var overflow = Game(); BinaryPrimitives.WriteUInt64BigEndian(overflow.AsSpan(0x20), ulong.MaxValue - 5); Refused(overflow);
        var garbled = Game(); garbled[0x71] ^= 1; Refused(garbled); // the wrong IV: nothing in the file list makes sense
        foreach (var name in new[] { "../evil.txt", "USRDIR/../../evil.txt", "/evil.txt", "C:/evil.txt", "a\\..\\evil.txt" })
            Refused(TestPkg.Build(GameId, [(name, [1])]));
        Refused(TestPkg.Build(GameId, [("a", [1])], installDir: "../x"));
    }

    [Fact]
    public void A_game_package_becomes_an_install_disc()
    {
        using var dir = new TempDir();
        var path = Write(dir, "game.pkg", Game());
        var r = Ps3Converter.PkgToInstallIso(path, dir.Combine("game.iso"));
        Assert.Equal("NPUB30000", r.TitleId);
        using var disc = Ps3Disc.Open(r.Output);
        Assert.Equal(EncryptionState.NoEncryptedRegions, disc.State);
        Assert.Equal("DG", disc.ReadParamSfo()!.Category);
        Assert.Null(disc.FileSystem.Find("PS3_GAME/USRDIR/EBOOT.BIN"));
        using var s = disc.FileSystem.OpenFile(disc.FileSystem.Find("PS3_GAME/PKGDIR/PKG01/INSTALL.PKG")!);
        Assert.Equal(File.ReadAllBytes(path), ReadAll(s));
        Assert.Throws<Ps3Exception>(() => Ps3Converter.PkgToInstallIso(Write(dir, "u.pkg", Update()), dir.Combine("u.iso")));
        Assert.False(File.Exists(dir.Combine("u.iso")));
    }

    [Fact]
    public void A_game_with_its_update_goes_into_one_folder_or_install_disc()
    {
        using var dir = new TempDir();
        var patched = TestPkg.Bytes(300, 9);
        var game = Write(dir, "game.pkg", Game());
        var update = Write(dir, "update.pkg", TestPkg.Build(GameId, [("PARAM.SFO", TestPkg.Sfo(("APP_VER", "01.02"), ("CATEGORY", "HG"), ("TITLE", "Test PSN Game"), ("TITLE_ID", "NPUB30000"))),
            ("usrdir/eboot.bin", patched), ("USRDIR/new.dat", [1, 2])], flags: 0x10));
        var output = Ps3Converter.PkgToFolder([game, update], dir.Combine("NPUB30000")).Output;
        Assert.Equal(patched, File.ReadAllBytes(Path.Combine(output, "USRDIR", "EBOOT.BIN")));
        Assert.Equal(Big, File.ReadAllBytes(Path.Combine(output, "USRDIR", "data", "big.dat")));
        Assert.Equal([1, 2], File.ReadAllBytes(Path.Combine(output, "USRDIR", "new.dat")));
        Assert.DoesNotContain("usrdir", Directory.GetDirectories(output).Select(Path.GetFileName)); // the game's spelling, once

        using var disc = Ps3Disc.Open(Ps3Converter.PkgToInstallIso([game, update], dir.Combine("game.iso")).Output);
        using var second = disc.FileSystem.OpenFile(disc.FileSystem.Find("PS3_GAME/PKGDIR/PKG02/INSTALL.PKG")!);
        Assert.Equal(File.ReadAllBytes(update), ReadAll(second));

        // Another game's package doesn't belong in the same folder.
        Assert.Equal(Ps3Error.BadPackage, Assert.Throws<Ps3Exception>(() => Ps3Converter.PkgToFolder([game, Write(dir, "d.pkg", Dlc())], dir.Combine("no"))).Error);
        Assert.False(Directory.Exists(dir.Combine("no")));
    }

    [Theory]
    [InlineData("encrypted")]
    [InlineData("plain")]
    [InlineData("folder")]
    public void Updates_DLC_and_mods_go_into_the_ISO(string from)
    {
        using var dir = new TempDir();
        var image = TestImage.Build();
        var source = image.Save(dir, encrypted: from == "encrypted");
        if (from == "folder") source = Ps3Converter.ToJbFolder(source, dir.Combine("jb"), null).Output;
        var key = from == "encrypted" ? TestImage.Key : null;
        string u = Write(dir, "u.pkg", Update()), d = Write(dir, "d.pkg", Dlc());
        var mod = dir.Combine("mod");
        Directory.CreateDirectory(Path.Combine(mod, "usrdir", "new"));
        File.WriteAllText(Path.Combine(mod, "usrdir", "big.dat"), "modded");
        File.WriteAllText(Path.Combine(mod, "usrdir", "new", "extra.txt"), "added");

        var r = Ps3Converter.AddToIso(source, dir.Combine("all.iso"), key, new([u, d], [mod]), new Ps3Options { ChunkSize = 512, MaxParallelFiles = 4 });
        Assert.Equal((2, 1, 1), (r.PackagesAdded, r.FilesReplaced, r.FilesAdded));
        Assert.True(r.Image.Verification!.Success);
        var expected = new Dictionary<string, byte[]>(image.Files)
        {
            ["PS3_GAME/USRDIR/BIG.DAT"] = "modded"u8.ToArray(), // the disc's own spelling stays
            ["PS3_GAME/USRDIR/new/extra.txt"] = "added"u8.ToArray(),
            ["PS3_EXTRA/D001/DATA000.PKG"] = File.ReadAllBytes(u),
            ["PS3_EXTRA/D002/DATA000.PKG"] = File.ReadAllBytes(d),
        };
        AssertFiles(expected, r.Image.Output);
        Assert.Equal([Ps3PkgKind.Update, Ps3PkgKind.Dlc], Ps3Converter.PackagesOn(r.Image.Output).Select(p => p.Kind));

        // More later: numbered after the ones there.
        var u2 = Write(dir, "u2.pkg", Update("01.06"));
        var again = Ps3Converter.AddToIso(r.Image.Output, dir.Combine("more.iso"), null, new([u2], []));
        expected["PS3_EXTRA/D003/DATA000.PKG"] = File.ReadAllBytes(u2);
        AssertFiles(expected, again.Image.Output);
    }

    [Fact]
    public void Adding_refuses_bad_input_and_leaves_nothing_behind()
    {
        using var dir = new TempDir();
        var source = TestImage.Build().Save(dir);
        var bad = Write(dir, "bad.pkg", Update()[..3000]);
        var output = dir.Combine("out.iso");
        Assert.Equal(Ps3Error.BadPackage, Assert.Throws<Ps3Exception>(() => Ps3Converter.AddToIso(source, output, TestImage.Key, new([bad], []))).Error);
        Assert.Equal(Ps3Error.KeyMissing, Assert.Throws<Ps3Exception>(() => Ps3Converter.AddToIso(source, output, null, new([], []))).Error);
        Assert.Throws<ArgumentException>(() => Ps3Converter.AddToIso(source, source, TestImage.Key, new([], [])));
        // A mod with a file where the disc has a folder.
        var mod = Directory.CreateDirectory(dir.Combine("mod", "PS3_GAME")).FullName;
        File.WriteAllText(Path.Combine(mod, "USRDIR"), "x");
        Assert.Equal(Ps3Error.BadFilesystem, Assert.Throws<Ps3Exception>(() => Ps3Converter.AddToIso(source, output, TestImage.Key, new([], [dir.Combine("mod")]))).Error);
        Assert.False(File.Exists(output) || File.Exists(output + ".partial"));
        Assert.Empty(Ps3Converter.PackagesOn(source));
    }

    private static void AssertFiles(Dictionary<string, byte[]> expected, string iso)
    {
        using var disc = Ps3Disc.Open(iso);
        var files = disc.FileSystem.Entries().Where(e => !e.IsDirectory).ToList();
        Assert.Equal(expected.Keys.Order(StringComparer.Ordinal), files.Select(f => f.Path).Order(StringComparer.Ordinal));
        foreach (var f in files)
        {
            using var s = disc.FileSystem.OpenFile(f);
            Assert.Equal(expected[f.Path], ReadAll(s));
        }
    }

    private static byte[] ReadAll(Stream s)
    {
        var m = new MemoryStream();
        s.CopyTo(m);
        return m.ToArray();
    }
}
