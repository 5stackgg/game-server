using System.Text.RegularExpressions;
using FiveStack.Utilities;
using Xunit;

public class ConnectRefusalTests
{
    private static string Code(string app, params string[] path)
    {
        DirectoryInfo? directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory != null)
        {
            string candidate = Path.Combine(
                new[] { directory.FullName, "apps", app, "src" }.Concat(path).ToArray()
            );

            if (File.Exists(candidate))
            {
                return Regex.Replace(File.ReadAllText(candidate), @"//[^\n]*", "");
            }

            directory = directory.Parent;
        }

        throw new FileNotFoundException($"{path[^1]} was not found above the test output");
    }

    [Theory]
    [InlineData("k8by6zss", true)]
    [InlineData(" none ", true)]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("none", false)]
    [InlineData("NONE", false)]
    [InlineData("None", false)]
    [InlineData(ConnectRefusal.Password, false)]
    public void ARefusedClientIsHandedAPasswordOnlyWhenTheServerHasOne(string? serverPassword, bool refuses)
    {
        Assert.Equal(refuses, ConnectRefusal.ByPassword(serverPassword));
    }

    [Fact]
    public void TheRefusedPasswordIsOneNobodyCouldSet()
    {
        Assert.Contains(ConnectRefusal.Password, character => char.IsControl(character));
    }

    // Without a password the Swiftly gate lets the client in and kicks it
    // with the reason, so it never strips the ticket. OnClientConnected's Stop
    // carries no reason, so it is no way to refuse there either.
    [Fact]
    public void TheSwiftlyAccessGateRefusesWithThePasswordAndOtherwiseMarksTheKick()
    {
        string hook = Code("player-management-sw", "ConnectGate.cs");

        Assert.Matches(
            @"bool refuse =\s*\(access == eServerAccess\.Denied \|\| seat == eSeatDecision\.RefuseFull\)\s*&&\s*ConnectRefusal\.ByPassword\(Core\.ConVar\.Find<string>\(""sv_password""\)\?\.Value\);",
            hook
        );
        Assert.Matches(
            @"eSeatDecision seat =\s*access == eServerAccess\.Denied \? eSeatDecision\.Admit : SeatFor\(steamId\);",
            hook
        );
        Assert.Contains("return refuse ? RefusedPasswordBuffer : password;", hook);
        Assert.Matches(
            @"connectMsg,\s*swapped != nint\.Zero \? swapped : password,\s*authTicket,\s*authTicketLength,\s*isLowViolence",
            hook
        );
        Assert.DoesNotMatch(@"nint\.Zero,\s*0,\s*isLowViolence", hook);
        Assert.Matches(
            @"if \(steamId != 0 && !refuse\)\s*\{\s*try\s*\{\s*_access\.Connecting\(\s*steamId\.ToString\(\),\s*access == eServerAccess\.Denied,\s*Humans\(\)\.Any\(",
            hook
        );
    }

    [Fact]
    public void TheCounterStrikeSharpAccessGateRefusesWithThePasswordAndOtherwiseMarksTheKick()
    {
        string hook = Code("player-management-css", "ConnectGate.cs");

        Assert.Matches(
            @"bool refuse =\s*access == eServerAccess\.Denied\s*&&\s*ConnectRefusal\.ByPassword\(ConVar\.Find\(""sv_password""\)\?\.StringValue\);",
            hook
        );
        Assert.Matches(@"if \(refuse\)\s*\{\s*hook\.SetParam\(5, RefusedPasswordBuffer\);\s*\}", hook);
        Assert.Matches(
            @"RefusedPasswordBuffer = Marshal\.StringToCoTaskMemUTF8\(\s*ConnectRefusal\.Password\s*\)",
            hook
        );
        Assert.DoesNotMatch(@"hook\.SetParam\(\s*[67]\s*,", hook);
        Assert.Matches(
            @"if \(steamId != 0 && !refuse\)\s*\{\s*try\s*\{\s*_access\.Connecting\(\s*steamId\.ToString\(\),\s*access == eServerAccess\.Denied,\s*Humans\(\)\.Any\(",
            hook
        );
        Assert.Matches(
            @"_rejoin\.Refuse\(steamId, _book, DateTimeOffset\.UtcNow\)\s*&&\s*ConnectRefusal\.ByPassword\(ConVar\.Find\(""sv_password""\)\?\.StringValue\)\s*\)\s*\{[\s\S]*?hook\.SetParam\(5, RefusedPasswordBuffer\);",
            hook
        );
    }

    // A ban is kicked first, a refused player is kicked even while the
    // sanctions answer is out, and neither is kicked twice.
    [Theory]
    [InlineData("player-management-sw")]
    [InlineData("player-management-css")]
    public void EnforceKicksABanFirstAndARefusedPlayerBeforeTheSanctionsAnswer(string app)
    {
        string plugin = Code(app, "PlayerManagementPlugin.cs");

        int enforce = plugin.IndexOf("private void Enforce(", StringComparison.Ordinal);
        Assert.True(enforce >= 0, "Enforce is gone or renamed");

        Assert.Matches(
            @"eEnforceStep step = KickLedger\.Step\(\s*awaiting,\s*changes,\s*_access\.IsDenied\(steamId\.ToString\(\)\),\s*_rejoin\.Holds\(steamId, cached\)\s*\);",
            plugin[enforce..]
        );

        int banned = plugin.IndexOf("step == eEnforceStep.KickBanned", enforce, StringComparison.Ordinal);
        int refused = plugin.IndexOf("step == eEnforceStep.Refuse", enforce, StringComparison.Ordinal);
        int awaiting = plugin.IndexOf("step == eEnforceStep.Await", enforce, StringComparison.Ordinal);
        Assert.True(banned >= 0 && banned < refused && refused < awaiting);
        Assert.Matches(@"if \(_kicks\.Kick\(steamId\)\)\s*\{\s*_rejoin\.Kicked\(steamId\);", plugin);
        Assert.DoesNotContain("_kicked", plugin);
        Assert.Matches(@"bool stillHere = Humans\(\)\s*\.Any\(", plugin);
        Assert.Matches(
            @"_access\.Left\(steamId\.ToString\(\), stillHere\);\s*_kicks\.Left\(steamId, stillHere\);\s*if \(stillHere\)\s*\{\s*return;\s*\}\s*_book\.Left\(steamId\.ToString\(\)\);\s*_applied\.Remove\(steamId\);\s*_mutedByUs\.Remove\(steamId\);",
            plugin
        );

        Assert.Matches(
            @"if\s*\(_access\.IsDenied\(SteamIdOf\(player\)\.ToString\(\)\)\)\s*\{\s*return HookResult\.Stop;\s*\}\s*SanctionState state = _book\.StateFor\(",
            plugin
        );
    }

    // CounterStrikeSharp can't put the reason on the kick, so a refused player
    // reads it muted in spectators, and only a kick that is sent counts.
    [Fact]
    public void ARefusedCounterStrikeSharpPlayerWaitsOutTheKickMutedInSpectators()
    {
        string plugin = Code("player-management-css", "PlayerManagementPlugin.cs");

        int from = plugin.IndexOf("private void RefuseAccess(", StringComparison.Ordinal);
        Assert.True(from >= 0, "RefuseAccess is gone or renamed");
        string refuse = plugin[from..plugin.IndexOf("\n    }\n", from, StringComparison.Ordinal)];

        Assert.Contains("_kicks.Refused(steamId, now, RefusedKickWait)", refuse);
        Assert.Matches(
            @"refusal == eAccessRefusal\.Kick\)\s*\{\s*player\.Disconnect\(NetworkDisconnectionReason\.NETWORK_DISCONNECT_KICKED\);",
            refuse
        );
        Assert.Contains("player.VoiceFlags |= VoiceFlags.Muted;", refuse);
        Assert.Contains("_mutedByUs.Add(steamId);", refuse);
        Assert.Contains("player.ChangeTeam(CsTeam.Spectator);", refuse);

        Assert.Contains("AddCommandListener(\"jointeam\", OnJoinTeam, HookMode.Pre);", plugin);
        Assert.Matches(
            @"_access\.IsDenied\(SteamIdOf\(player\)\.ToString\(\)\)\s*\?\s*HookResult\.Stop",
            plugin
        );
    }
}
