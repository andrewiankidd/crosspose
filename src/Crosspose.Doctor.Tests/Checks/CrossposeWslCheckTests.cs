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
}
