using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Xunit;

// A player gone for good held every restore. Staff send restore_round <round> staff
// over RCON, which skips the reconnect check there and carries the skip to the
// api_restore_round the api sends back. What the grant allows is tested in
// the Swiftly plugin's StaffRestoreGrantTests and RoundRestoreGateTests; these
// read the plugin.
public class StaffRestoreWiringTests
{
    private static string SourceDir([CallerFilePath] string testFile = "")
    {
        return Path.GetFullPath(Path.Combine(Path.GetDirectoryName(testFile)!, "..", "src"));
    }

    private static string Code(params string[] path)
    {
        return Regex.Replace(
            File.ReadAllText(Path.Combine(new[] { SourceDir() }.Concat(path).ToArray())),
            @"//[^\n]*",
            ""
        );
    }

    private static string Method(string source, string signature)
    {
        int from = source.IndexOf(signature, StringComparison.Ordinal);

        Assert.True(from >= 0, $"{signature} is gone");

        int to = source.IndexOf("\n    }\n", from, StringComparison.Ordinal);

        Assert.True(to > from, $"the end of {signature} was not found");

        return source[from..to];
    }

    private static int At(string source, string text)
    {
        int index = source.IndexOf(text, StringComparison.Ordinal);

        Assert.True(index >= 0, $"{text} is gone");

        return index;
    }

    private static string Backups()
    {
        return Code("FiveStack.Services", "GameBackUpRounds.cs");
    }

    [Fact]
    public void RestoreRoundGrantsTheLoadOnlyAfterItsOwnChecksPass()
    {
        string command = Method(
            Code("FiveStack.Commands", "BackupRounds.cs"),
            "public void OnResetRound("
        );

        int asked = At(command, "StaffRestoreGrant.IsStaff(");
        int checkedFirst = At(command, "_gameBackupRounds.RestoreRefusal(round, staff)");
        int refused = At(command, "return;\n        }\n\n        if (staff)");
        int granted = At(command, "_gameBackupRounds.GrantStaffRestore(round);");
        int sent = At(command, "_gameBackupRounds.SendRestoreRoundToBackend(round);");

        Assert.True(asked < checkedFirst, "the staff argument is read after the check");
        Assert.True(checkedFirst < refused && refused < granted, "a refused restore is granted");
        Assert.True(granted < sent, "an offline restore loads before it is granted");
    }

    [Fact]
    public void TheLoadTakesTheGrantForItsOwnRoundAndMap()
    {
        string restore = Method(Backups(), "public void RestoreRound(int round)");

        int busy = At(restore, "if (_restore.VotingOrLoading)");
        int taken = At(restore, "bool staff = _staffRestore.Take(round, ActiveMapId());");
        int gated = At(restore, "if (!CanRestoreRound(round, staff))");

        Assert.True(busy < taken && taken < gated);
    }

    [Fact]
    public void AMapLoadEndsTheGrant()
    {
        string load = Method(Code("FiveStack.Events", "MapChange.cs"), "public void ListenForMapChange(");

        Assert.True(
            At(load, "_gameBackupRounds.EndStaffRestore();") < At(load, "await Task.Delay("),
            "a grant outlives the map it was made on"
        );
        Assert.Contains("_staffRestore.End();", Method(Backups(), "public void EndStaffRestore("));
    }

    [Fact]
    public void OnlyRestoreRoundGrantsALoad()
    {
        string source = string.Join(
            "\n",
            Directory
                .GetFiles(SourceDir(), "*.cs", SearchOption.AllDirectories)
                .Where(file => !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
                .Select(File.ReadAllText)
        );

        Assert.Single(Regex.Matches(source, @"\.GrantStaffRestore\("));
        Assert.DoesNotContain("staff", Method(Backups(), "public void RequestRestoreBackupRound("));
    }

    [Fact]
    public void TheReconnectCheckGoesThroughTheSharedRule()
    {
        string gate = Method(Backups(), "private bool CanRestoreRound(int round, bool staff = false)");

        Assert.Contains("RoundRestoreGateUtility.RosterRefusalLine(connectedPlayers, expectedPlayers, staff)", gate);
        Assert.Contains(
            "staff",
            Method(Backups(), "public PlayerLine? RestoreRefusal(int round, bool staff = false)")
        );
    }
}
