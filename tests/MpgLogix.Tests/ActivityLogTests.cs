using MpgLogix.Server.Sessions;

namespace MpgLogix.Tests;

[Collection("ActivityLog")]
public class ActivityLogTests
{
    [Fact]
    public void Each_action_is_one_tab_separated_line()
    {
        var dir = Directory.CreateTempSubdirectory("mpglog").FullName;
        var old = ActivityLog.FilePath;
        try
        {
            ActivityLog.FilePath = Path.Combine(dir, "activity.log");
            ActivityLog.Write("write tag", "EmulateEthernet\\127.0.0.1", "Line2.ACD", "Speed: 1 -> 2");
            ActivityLog.Write("go offline", null, null, "multi\nline\tdetail");
            var lines = File.ReadAllLines(ActivityLog.FilePath);
            Assert.Equal(2, lines.Length);
            var first = lines[0].Split('\t');
            Assert.Equal(6, first.Length);
            Assert.Equal(["write tag", "EmulateEthernet\\127.0.0.1", "Line2.ACD", "Speed: 1 -> 2"], first[2..]);
            Assert.Equal(["go offline", "-", "-", "multi line detail"], lines[1].Split('\t')[2..]);
        }
        finally
        {
            ActivityLog.FilePath = old;
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void A_log_that_cannot_be_written_does_not_throw()
    {
        var old = ActivityLog.FilePath;
        try
        {
            ActivityLog.FilePath = Path.Combine(Path.GetTempPath(), "no<such>dir", "activity.log");
            ActivityLog.Write("download", "x", "y", "z");
        }
        finally { ActivityLog.FilePath = old; }
    }
}
