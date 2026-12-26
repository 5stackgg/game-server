using System.Runtime.CompilerServices;
using FiveStack.Utilities;
using Xunit;

public class DemoRecordingTests
{
    private static string Demos([CallerFilePath] string testFile = "")
    {
        return File.ReadAllText(
            Path.Combine(
                Path.GetDirectoryName(testFile)!,
                "..",
                "src",
                "FiveStack.Services",
                "GameDemos.cs"
            )
        );
    }

    [Theory]
    [InlineData("cs2\0-addhltv1\0+tv_enable1\01\0-dedicated\0", true)]
    [InlineData("cs2\0-dedicated\0+tv_enable1\01\0", false)]
    [InlineData("cs2\0-addhltv10\0", false)]
    [InlineData("", false)]
    public void OnlyTheLaunchFlagMeansThereIsAnUndelayedTv(string commandLine, bool expected)
    {
        Assert.Equal(expected, DemoRecording.HasUndelayedTv(commandLine));
    }

    [Fact]
    public void TheUndelayedTvRecordsWhereThereIsOne()
    {
        Assert.Equal("tv_record /opt/a -instance 1", DemoRecording.RecordCommand("/opt/a", true));
        Assert.Equal("tv_record /opt/a", DemoRecording.RecordCommand("/opt/a", false));
    }

    [Fact]
    public void AStopEndsTheUndelayedRecordingFirst()
    {
        Assert.Equal(
            new[] { "tv_stoprecord -instance 1", "tv_stoprecord" },
            DemoRecording.StopCommands
        );
        Assert.Contains("SendCommands(DemoRecording.StopCommands)", Demos());
    }

    [Fact]
    public void ADemoThatNeverStartedIsRecordedFromTheDelayedTv()
    {
        string demos = Demos();
        int check = demos.IndexOf("DemoRecording.CheckAfterSeconds", StringComparison.Ordinal);

        Assert.True(check > 0);
        Assert.True(
            demos.IndexOf("RecordCommand(demoPath, false)", StringComparison.Ordinal) > check
        );
    }
}
