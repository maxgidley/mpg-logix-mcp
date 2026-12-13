using MpgLogix.Core;

namespace MpgLogix.Tests;

public class ServerSettingsTests
{
    private static ServerSettings Read(params (string Key, string Value)[] vars)
    {
        var map = vars.ToDictionary(v => v.Key, v => v.Value);
        return ServerSettings.FromLookup(k => map.GetValueOrDefault(k));
    }

    [Fact]
    public void Defaults_are_safe()
    {
        var s = Read();
        Assert.False(s.EnableLiveWrites);
        Assert.False(s.EnableDownload);
        Assert.True(s.EchoOnly);
        Assert.EndsWith(Path.Combine("mpg-logix-mcp", "work"), s.WorkDirectory);
    }

    [Theory]
    [InlineData("1")] [InlineData("true")] [InlineData("ON")] [InlineData(" yes ")]
    public void Switches_turn_on_with_explicit_true(string value)
    {
        var s = Read((ServerSettings.LiveWritesVariable, value), (ServerSettings.DownloadVariable, value));
        Assert.True(s.EnableLiveWrites);
        Assert.True(s.EnableDownload);
    }

    [Theory]
    [InlineData("")] [InlineData("2")] [InlineData("enabled")] [InlineData("0")]
    public void Switches_stay_off_for_anything_else(string value)
    {
        Assert.False(Read((ServerSettings.LiveWritesVariable, value)).EnableLiveWrites);
    }

    [Theory]
    [InlineData("0")] [InlineData("false")] [InlineData("Off")] [InlineData("no")]
    public void Echo_only_turns_off_only_with_explicit_false(string value)
    {
        Assert.False(Read((ServerSettings.EchoOnlyVariable, value)).EchoOnly);
    }

    [Theory]
    [InlineData("")] [InlineData("1")] [InlineData("maybe")]
    public void Echo_only_stays_on_otherwise(string value)
    {
        Assert.True(Read((ServerSettings.EchoOnlyVariable, value)).EchoOnly);
    }

    [Fact]
    public void Work_directory_can_be_set()
    {
        var s = Read((ServerSettings.WorkDirectoryVariable, @"C:\Temp\lgx-work"));
        Assert.Equal(@"C:\Temp\lgx-work", s.WorkDirectory);
    }
}

public class LogixInstallTests
{
    [Fact]
    public void Version_folders_are_parsed_and_sorted()
    {
        var v = LogixInstall.ParseVersionFolders(["v38", "v21", "Common", "v31", "V33", "v3", "v31"]);
        Assert.Equal([21, 31, 33, 38], v);
    }
}
