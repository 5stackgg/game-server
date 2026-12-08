using FiveStack.Utilities;
using Xunit;

public class StaffRestoreGrantTests
{
    private const int Round = 20;

    private static readonly Guid Map = Guid.NewGuid();
    private static readonly DateTime Granted = new(2026, 12, 8, 20, 0, 0, DateTimeKind.Utc);

    private static StaffRestoreGrant GrantedFor(int round, Guid? map)
    {
        StaffRestoreGrant grant = new();
        grant.Grant(round, map, Granted);

        return grant;
    }

    [Fact]
    public void TheLoadOfTheGrantedRoundAndMapSkipsTheReconnectCheck()
    {
        Assert.True(GrantedFor(Round, Map).Take(Round, Map, Granted.AddSeconds(3)));
    }

    [Fact]
    public void AGrantSkipsOneLoadOnly()
    {
        StaffRestoreGrant grant = GrantedFor(Round, Map);

        Assert.True(grant.Take(Round, Map, Granted.AddSeconds(3)));
        Assert.False(grant.Take(Round, Map, Granted.AddSeconds(4)));
    }

    [Fact]
    public void AGrantLastsTwoMinutes()
    {
        Assert.Equal(TimeSpan.FromMinutes(2), StaffRestoreGrant.Lifetime);
        Assert.True(GrantedFor(Round, Map).Take(Round, Map, Granted + StaffRestoreGrant.Lifetime));
        Assert.False(
            GrantedFor(Round, Map).Take(Round, Map, Granted + StaffRestoreGrant.Lifetime + TimeSpan.FromSeconds(1))
        );
    }

    [Fact]
    public void AnotherRoundGetsNoSkipAndEndsTheGrant()
    {
        StaffRestoreGrant grant = GrantedFor(Round, Map);

        Assert.False(grant.Take(Round - 1, Map, Granted.AddSeconds(3)));
        Assert.False(grant.Take(Round, Map, Granted.AddSeconds(4)));
    }

    [Fact]
    public void AnotherMapGetsNoSkip()
    {
        Assert.False(GrantedFor(Round, Map).Take(Round, Guid.NewGuid(), Granted.AddSeconds(3)));
        Assert.False(GrantedFor(Round, Map).Take(Round, null, Granted.AddSeconds(3)));
    }

    [Fact]
    public void NoGrantNoSkip()
    {
        Assert.False(new StaffRestoreGrant().Take(Round, Map, Granted));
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
