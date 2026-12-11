using System.Runtime.InteropServices;
using RslCompanionUploader;
using Xunit;

namespace RslCompanionUploader.Tests;

public class InstalledCopyTests
{
    [DllImport("shell32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern nint CommandLineToArgvW(string cmdLine, out int numArgs);

    private static string[] Parse(string cmdLine)
    {
        var p = CommandLineToArgvW(cmdLine, out var n);
        try
        {
            var r = new string[n];
            for (var i = 0; i < n; i++) r[i] = Marshal.PtrToStringUni(Marshal.ReadIntPtr(p, i * nint.Size))!;
            return r;
        }
        finally { Marshal.FreeHGlobal(p); }
    }

    [Theory]
    [InlineData("rslcompanion-extractor://sync?code=abc&api=https://api-dev.rslcompanion.com")]
    [InlineData("has space")]
    [InlineData("")]
    [InlineData("quote\"inside")]
    [InlineData(@"C:\dir with space\")]
    [InlineData(@"back\\""slashes\")]
    public void Quoted_argument_round_trips_through_CommandLineToArgvW(string arg)
    {
        var parsed = Parse(@"C:\x.exe " + InstalledCopy.Quote(arg));
        Assert.Equal(2, parsed.Length);
        Assert.Equal(arg, parsed[1]);
    }

    [Fact]
    public void ExeIn_finds_the_exe_only_when_present()
    {
        var dir = Directory.CreateTempSubdirectory("icopy").FullName;
        try
        {
            Assert.Null(InstalledCopy.ExeIn(dir));
            Assert.Null(InstalledCopy.ExeIn(null));
            Assert.Null(InstalledCopy.ExeIn("  "));
            var exe = Path.Combine(dir, "RslCompanionUploader.exe");
            File.WriteAllText(exe, "");
            Assert.Equal(exe, InstalledCopy.ExeIn(dir + "\\"));
            Assert.Equal(exe, InstalledCopy.ExeIn("\"" + dir + "\""));
        }
        finally { Directory.Delete(dir, true); }
    }
}
