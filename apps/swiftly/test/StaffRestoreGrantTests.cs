using System.Reflection;
using FiveStack.Utilities;
using Xunit;

public class StaffRestoreGrantTests
{
    private const int Round = 20;

    private static readonly Guid Map = Guid.NewGuid();

    private static StaffRestoreGrant GrantedFor(int round, Guid? map)
    {
        StaffRestoreGrant grant = new();
        grant.Grant(round, map);

        return grant;
    }

    [Fact]
    public void TheLoadOfTheGrantedRoundAndMapSkipsTheReconnectCheck()
    {
        Assert.True(GrantedFor(Round, Map).Take(Round, Map));
    }

    [Fact]
    public void AGrantSkipsOneLoadOnly()
    {
        StaffRestoreGrant grant = GrantedFor(Round, Map);

        Assert.True(grant.Take(Round, Map));
        Assert.False(grant.Take(Round, Map));
    }

    [Fact]
    public void AnAnswerLongAfterTheCommandStillLoads()
    {
        Assert.DoesNotContain(
            typeof(StaffRestoreGrant).GetFields(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic),
            field => field.FieldType.FullName!.Contains("DateTime") || field.FieldType.FullName!.Contains("TimeSpan")
        );
        Assert.True(GrantedFor(Round, Map).Take(Round, Map));
    }

    [Fact]
    public void ARepeatedStaffCommandLoadsOnce()
    {
        StaffRestoreGrant grant = GrantedFor(Round, Map);
        grant.Grant(Round, Map);

        Assert.True(grant.Take(Round, Map));
        Assert.False(grant.Take(Round, Map));
    }

    [Fact]
    public void AStaffCommandForAnotherRoundReplacesTheGrant()
    {
        StaffRestoreGrant grant = GrantedFor(Round, Map);
        grant.Grant(Round - 2, Map);

        Assert.False(grant.Take(Round, Map));
        Assert.True(grant.Take(Round - 2, Map));
    }

    [Fact]
    public void AnotherRoundsAnswerLeavesTheGrant()
    {
        StaffRestoreGrant grant = GrantedFor(Round, Map);

        Assert.False(grant.Take(Round - 1, Map));
        Assert.True(grant.Take(Round, Map));
    }

    [Fact]
    public void AMapChangeEndsTheGrant()
    {
        StaffRestoreGrant grant = GrantedFor(Round, Map);

        Assert.False(grant.Take(Round, Guid.NewGuid()));
        Assert.False(grant.Take(Round, Map));
    }

    [Fact]
    public void AnEndedGrantSkipsNothing()
    {
        StaffRestoreGrant grant = GrantedFor(Round, Map);
        grant.End();

        Assert.False(grant.Take(Round, Map));
    }

    [Fact]
    public void AnotherMapGetsNoSkip()
    {
        Assert.False(GrantedFor(Round, Map).Take(Round, Guid.NewGuid()));
        Assert.False(GrantedFor(Round, Map).Take(Round, null));
    }

    [Fact]
    public void NoGrantNoSkip()
    {
        Assert.False(new StaffRestoreGrant().Take(Round, Map));
    }

    [Theory]
    [InlineData("staff", true)]
    [InlineData("STAFF", true)]
    [InlineData(" staff ", true)]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("staffs", false)]
    [InlineData("20", false)]
    public void OnlyTheStaffArgumentAsksForTheSkip(string? argument, bool staff)
    {
        Assert.Equal(staff, StaffRestoreGrant.IsStaff(argument));
    }
}
