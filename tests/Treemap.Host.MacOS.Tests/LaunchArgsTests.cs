using Xunit;

namespace Treemap.Host.MacOS.Tests;

/// <summary>
/// Launch-argument contracts: nothing scans unless an explicit startup path is
/// supplied, and foreign flags never break a Mac launch.
/// </summary>
public sealed class LaunchArgsTests
{
    [Fact]
    public void Parse_NoArgs_ScansNothing()
    {
        LaunchArgs parsed = LaunchArgs.Parse([]);

        Assert.Null(parsed.StartupPath);
        Assert.False(parsed.SelfCheck);
        Assert.Null(parsed.SelfCheckOutput);
    }

    [Fact]
    public void Parse_Path_ScansThatPath()
    {
        LaunchArgs parsed = LaunchArgs.Parse(["/Users/test/Music"]);

        Assert.Equal("/Users/test/Music", parsed.StartupPath);
        Assert.False(parsed.SelfCheck);
    }

    [Fact]
    public void Parse_WindowsOnlyFlags_AreIgnored()
    {
        LaunchArgs parsed = LaunchArgs.Parse(["--no-elevation", "/Volumes/Data"]);

        Assert.Equal("/Volumes/Data", parsed.StartupPath);
        Assert.False(parsed.SelfCheck);
    }

    [Fact]
    public void Parse_SelfCheck_WithoutOutput()
    {
        LaunchArgs parsed = LaunchArgs.Parse([LaunchArgs.SelfCheckFlag]);

        Assert.True(parsed.SelfCheck);
        Assert.Null(parsed.SelfCheckOutput);
        Assert.Null(parsed.StartupPath);
    }

    [Fact]
    public void Parse_SelfCheck_WithOutputPath()
    {
        LaunchArgs parsed = LaunchArgs.Parse([LaunchArgs.SelfCheckFlag, "out/mac.png", "/Volumes/Data"]);

        Assert.True(parsed.SelfCheck);
        Assert.Equal("out/mac.png", parsed.SelfCheckOutput);
        Assert.Equal("/Volumes/Data", parsed.StartupPath);
    }

    [Fact]
    public void Parse_SelfCheck_FollowedByFlag_TakesNoOutput()
    {
        LaunchArgs parsed = LaunchArgs.Parse([LaunchArgs.SelfCheckFlag, "--no-elevation"]);

        Assert.True(parsed.SelfCheck);
        Assert.Null(parsed.SelfCheckOutput);
    }
}
