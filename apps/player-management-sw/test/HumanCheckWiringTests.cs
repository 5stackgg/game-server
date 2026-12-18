using System.Text.RegularExpressions;
using Xunit;

public class HumanCheckWiringTests
{
    private static string Code(string app)
    {
        DirectoryInfo? directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory != null)
        {
            string candidate = Path.Combine(directory.FullName, "apps", app, "src", "PlayerManagementPlugin.cs");

            if (File.Exists(candidate))
            {
                return Regex.Replace(File.ReadAllText(candidate), @"//[^\n]*", "");
            }

            directory = directory.Parent;
        }

        throw new FileNotFoundException($"{app}'s PlayerManagementPlugin.cs was not found above the test output");
    }

    private static string Method(string source, string signature)
    {
        int from = source.IndexOf(signature, StringComparison.Ordinal);
        int to = from < 0 ? -1 : source.IndexOf("\n    }\n", from, StringComparison.Ordinal);

        Assert.True(from >= 0 && to > from, $"{signature} is gone");

        return source[from..to];
    }

    [Theory]
    [InlineData("player-management-sw", "private static bool IsHuman(IPlayer player)")]
    [InlineData("player-management-css", "private static bool IsHuman(CCSPlayerController player)")]
    public void EachPluginCountsOnlyAConnectedHuman(string app, string signature)
    {
        string body = Method(Code(app), signature);

        Assert.Contains("PlayerRoster.IsConnectedHuman(", body);
        Assert.Contains("Connected == PlayerConnectedState.Connected", body);
    }

    [Theory]
    [InlineData("player-management-sw", "public HookResult OnPlayerTeam(")]
    [InlineData("player-management-css", "public HookResult OnPlayerTeam(")]
    [InlineData("player-management-sw", "private void ReloadIdleMap()")]
    [InlineData("player-management-css", "private void ReloadIdleMap()")]
    public void APlayerLeavingOrStillLoadingCountsWhereConnectingDoesNotMatter(string app, string signature)
    {
        string body = Method(Code(app), signature);

        Assert.DoesNotContain("IsHuman(", body);
        Assert.DoesNotContain("Humans()", body);
    }
}
