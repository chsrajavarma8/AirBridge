using AirBridge.Server.Transfers;

namespace AirBridge.Tests;

public class QuarantineTests
{
    [Fact]
    public void QuarantineValue_HasDownloadFlagTimeAndAgent()
    {
        var at = DateTimeOffset.FromUnixTimeSeconds(0x676B3A10);
        Assert.Equal("0081;676b3a10;AirBridge;", Quarantine.Value(at));
    }

    [Fact]
    public void Mark_SetsQuarantineAttribute_OnMacOS()
    {
        if (!OperatingSystem.IsMacOS()) return; // runs on the macOS CI job
        var f = Path.GetTempFileName();
        try
        {
            Quarantine.Mark(f);
            var psi = new System.Diagnostics.ProcessStartInfo("xattr") { ArgumentList = { "-p", "com.apple.quarantine", f }, RedirectStandardOutput = true };
            using var p = System.Diagnostics.Process.Start(psi)!;
            var value = p.StandardOutput.ReadToEnd().Trim();
            p.WaitForExit();
            Assert.StartsWith("0081;", value);
            Assert.EndsWith(";AirBridge;", value);
        }
        finally { File.Delete(f); }
    }
}
