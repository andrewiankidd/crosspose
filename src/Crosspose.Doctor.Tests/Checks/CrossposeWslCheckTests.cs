using System.Diagnostics;
using Crosspose.Doctor.Core.Checks;

namespace Crosspose.Doctor.Tests.Checks;

public class CrossposeWslCheckTests
{
    [Fact]
    public void IsSparseFile_MissingFile_IsTreatedAsSparse()
    {
        Assert.True(CrossposeWslCheck.IsSparseFile(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".vhdx")));
    }

    [Fact]
    public void IsSparseFile_PlainFile_IsNotSparse()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "x");
            Assert.False(CrossposeWslCheck.IsSparseFile(path));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void IsSparseFile_SparseFlaggedFile_IsSparse()
    {
        if (!OperatingSystem.IsWindows()) return;
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "x");
            using var p = Process.Start(new ProcessStartInfo("fsutil", $"sparse setflag \"{path}\"") { CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })!;
            p.WaitForExit();
            if (p.ExitCode != 0) return;
            Assert.True(CrossposeWslCheck.IsSparseFile(path));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void GetVhdxPath_EndsWithDistroAndVhdx()
    {
        var path = CrossposeWslCheck.GetVhdxPath("crosspose-data");
        Assert.EndsWith(Path.Combine("crosspose-data", "ext4.vhdx"), path);
    }

    [Fact]
    public void ResolveVhdxPath_UsesRegisteredFolder_ElseDiskRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "wsl");
        Assert.Equal(Path.Combine(root, "crosspose-data", "ext4.vhdx"), CrossposeWslCheck.ResolveVhdxPath(null, root, "crosspose-data"));
        var registered = Path.Combine(Path.GetTempPath(), "elsewhere");
        Assert.Equal(Path.Combine(registered, "ext4.vhdx"), CrossposeWslCheck.ResolveVhdxPath(registered, root, "crosspose-data"));
    }

    [Fact]
    public void DiskRoot_IsNotThePortableFolder()
    {
        Assert.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), CrossposeWslCheck.DiskRoot, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void IsInsideFolder_MatchesOnlyPathsUnderTheFolder()
    {
        var bundle = Path.Combine(Path.GetTempPath(), "bundle", ".crosspose");
        Assert.True(CrossposeWslCheck.IsInsideFolder(Path.Combine(bundle, "wsl", "crosspose-data", "ext4.vhdx"), bundle));
        Assert.False(CrossposeWslCheck.IsInsideFolder(Path.Combine(Path.GetTempPath(), "bundle", ".crosspose-other", "ext4.vhdx"), bundle));
    }

    [Fact]
    public void DiskMatchesSparseSetting_MissingVhdx_MatchesEitherSetting()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".vhdx");
        Assert.True(CrossposeWslCheck.DiskMatchesSparseSetting(false, path));
        Assert.True(CrossposeWslCheck.DiskMatchesSparseSetting(true, path));
    }

    [Fact]
    public void DiskMatchesSparseSetting_PlainVhdx_MatchesOnlyWhenSparseIsOff()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "x");
            Assert.True(CrossposeWslCheck.DiskMatchesSparseSetting(false, path));
            Assert.False(CrossposeWslCheck.DiskMatchesSparseSetting(true, path));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void DiskMatchesSparseSetting_SparseVhdx_MismatchesWhenSparseIsOff()
    {
        if (!OperatingSystem.IsWindows()) return;
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "x");
            using var p = Process.Start(new ProcessStartInfo("fsutil", $"sparse setflag \"{path}\"") { CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })!;
            p.WaitForExit();
            if (p.ExitCode != 0) return;
            Assert.False(CrossposeWslCheck.DiskMatchesSparseSetting(false, path));
            Assert.True(CrossposeWslCheck.DiskMatchesSparseSetting(true, path));
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(5L << 30, 8L << 30, true)]
    [InlineData(5L << 30, 6L << 30, false)]
    [InlineData(0L, 2L << 30, true)]
    public void HasRoomForReclaim_NeedsAllocatedBytesPlusMargin(long allocated, long free, bool expected)
    {
        Assert.Equal(expected, CrossposeWslCheck.HasRoomForReclaim(allocated, free));
    }

    [Fact]
    public void GetAllocatedBytes_MissingFile_IsZero()
    {
        Assert.Equal(0, CrossposeWslCheck.GetAllocatedBytes(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".vhdx")));
    }

    [Fact]
    public void GetAllocatedBytes_SparseFileWithHole_IsLessThanLength()
    {
        if (!OperatingSystem.IsWindows()) return;
        var path = Path.GetTempFileName();
        try
        {
            using (var p = Process.Start(new ProcessStartInfo("fsutil", $"sparse setflag \"{path}\"") { CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })!)
            {
                p.WaitForExit();
                if (p.ExitCode != 0) return;
            }
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Write)) fs.SetLength(64L << 20);
            Assert.True(CrossposeWslCheck.GetAllocatedBytes(path) < 64L << 20);
        }
        finally { File.Delete(path); }
    }
}