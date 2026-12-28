using System.Text.RegularExpressions;
using Xunit;

// SwiftlyS2 1.6.0 crashes the server when an event's *Pawn property is read for
// a player who is gone, so the pawn has to come from the event's IPlayer.
public class EventPawnTests
{
    [Theory]
    [InlineData("swiftly")]
    [InlineData("utility-sw")]
    [InlineData("player-management-sw")]
    public void NoHandlerReadsAPawnFromItsEvent(string plugin)
    {
        string[] files = Directory
            .GetFiles(Source(plugin), "*.cs", SearchOption.AllDirectories)
            .Where(file => !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
            .ToArray();

        Assert.NotEmpty(files);

        string[] reads = files
            .SelectMany(file =>
                Regex
                    .Matches(File.ReadAllText(file), @"@event\??\.\w+Pawn\b")
                    .Select(match => $"{Path.GetFileName(file)}: {match.Value}")
            )
            .ToArray();

        Assert.Empty(reads);
    }

    private static string Source(string plugin)
    {
        DirectoryInfo? directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory != null)
        {
            string candidate = Path.Combine(directory.FullName, "apps", plugin, "src");

            if (Directory.Exists(candidate))
            {
                return candidate;
            }

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException($"{plugin} was not found above the test output");
    }
}
