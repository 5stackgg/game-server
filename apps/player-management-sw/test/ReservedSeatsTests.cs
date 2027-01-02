using FiveStack.Entities.PlayerManagement;
using FiveStack.Utilities;
using Xunit;

public class ReservedSeatsTests
{
    private static readonly DateTime Start = new(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc);

    private const string Supporter = "900";
    private const string Staff = "901";

    private static ReservedSeatsConfig Seats(int max = 3, int reserved = 2) =>
        new(reserved, max, max, new HashSet<string> { Supporter, Staff });

    private static SeatClient Client(
        int playerId,
        string steamId,
        bool authorized = true,
        bool inGame = true
    ) => new(playerId, steamId, authorized ? steamId : null, inGame);

    private static (ReservedSeats Seats, List<SeatClient> Clients) Full(
        ReservedSeatsConfig config,
        params SeatClient[] clients
    )
    {
        ReservedSeats seats = new();
        List<SeatClient> present = clients.ToList();

        Assert.Empty(seats.Settle(config, present, Start));

        return (seats, present);
    }

    [Fact]
    public void AdmitsAnyoneWhileThereIsAPublicSeat()
    {
        Assert.Equal(eSeatDecision.Admit, ReservedSeats.Decide(Seats(), "1", 2));
        Assert.Equal(eSeatDecision.Admit, ReservedSeats.Decide(null, "1", 99));
    }

    [Fact]
    public void AFullServerTakesOnlyPriorityPlayers()
    {
        Assert.Equal(eSeatDecision.AdmitHidden, ReservedSeats.Decide(Seats(), Supporter, 3));
        Assert.Equal(eSeatDecision.AdmitHidden, ReservedSeats.Decide(Seats(), Staff, 4));
        Assert.Equal(eSeatDecision.RefuseFull, ReservedSeats.Decide(Seats(), "1", 3));
    }

    [Fact]
    public void ASupporterTakesAHiddenSeatAndNobodyLeaves()
    {
        var (seats, clients) = Full(Seats(), Client(1, "1"), Client(2, "2"), Client(3, "3"));
        seats.Connecting(Supporter, eSeatDecision.AdmitHidden, Start);

        clients.Add(Client(4, Supporter, authorized: false, inGame: false));
        Assert.Empty(seats.Settle(Seats(), clients, Start.AddSeconds(1)));

        clients[3] = Client(4, Supporter);
        Assert.Empty(seats.Settle(Seats(), clients, Start.AddSeconds(2)));
        Assert.Empty(seats.Settle(Seats(), clients, Start.AddMinutes(5)));
    }

    [Fact]
    public void WhoeverIsInStaysWhenTheServerIsOverItsPublicSeats()
    {
        ReservedSeats seats = new();
        List<SeatClient> clients = [Client(1, "1"), Client(2, "2"), Client(3, "3"), Client(4, "4"), Client(5, Staff)];

        Assert.Empty(seats.Settle(Seats(), clients, Start));
    }

    [Fact]
    public void OnlyTheRefusedNewcomerLeavesAServerWithASupporterInAHiddenSeat()
    {
        var (seats, clients) = Full(
            Seats(),
            Client(1, "1"),
            Client(2, "2"),
            Client(3, "3"),
            Client(4, Supporter)
        );
        seats.Connecting("5", eSeatDecision.RefuseFull, Start);
        clients.Add(Client(5, "5"));

        Assert.Equal(
            [new SeatAction(eSeatAction.KickRefused, 5)],
            seats.Settle(Seats(), clients, Start.AddSeconds(1))
        );
        Assert.Empty(seats.Settle(Seats(), clients, Start.AddSeconds(2)));
    }

    private static readonly string[] Regulars = ["1", "2", "3"];

    // Three players and a Supporter in a hidden seat, and then a new map.
    private static ReservedSeats AfterAMapChange()
    {
        var (seats, _) = Full(
            Seats(),
            Client(1, "1"),
            Client(2, "2"),
            Client(3, "3"),
            Client(4, Supporter)
        );
        seats.MapLoaded(Start.AddSeconds(20));
        return seats;
    }

    [Fact]
    public void EveryoneInKeepsTheirSeatOverAMapChange()
    {
        ReservedSeats seats = AfterAMapChange();
        List<SeatClient> back = [Client(4, Supporter)];

        foreach (string steamId in Regulars)
        {
            DateTime now = Start.AddSeconds(25);
            Assert.Equal(eSeatDecision.Admit, seats.DecideFor(Seats(), steamId, back, now));
            back.Add(Client(int.Parse(steamId), steamId));
            Assert.Empty(seats.Settle(Seats(), back, now));
        }
    }

    [Fact]
    public void ANewcomerDoesNotGetASeatSomeoneIsComingBackTo()
    {
        ReservedSeats seats = AfterAMapChange();
        List<SeatClient> back = [Client(1, "1")];
        DateTime now = Start.AddSeconds(25);

        eSeatDecision decision = seats.DecideFor(Seats(), "5", back, now);
        Assert.Equal(eSeatDecision.RefuseFull, decision);

        seats.Connecting("5", decision, now);
        back.Add(Client(5, "5"));
        Assert.Equal(
            [new SeatAction(eSeatAction.KickRefused, 5)],
            seats.Settle(Seats(), back, now.AddSeconds(1))
        );
    }

    [Fact]
    public void SomeoneListedRightAfterTheMapLoadedCanStillReconnect()
    {
        ReservedSeats seats = AfterAMapChange();
        seats.Settle(Seats(), [Client(3, "3")], Start.AddSeconds(21));

        List<SeatClient> back = [Client(1, "1"), Client(2, "2"), Client(4, Supporter)];
        Assert.Equal(
            eSeatDecision.Admit,
            seats.DecideFor(Seats(), "3", back, Start.AddSeconds(25))
        );
    }

    [Fact]
    public void ASeatNobodyCameBackToIsFreeAgain()
    {
        ReservedSeats seats = AfterAMapChange();
        DateTime later = Start.AddSeconds(21) + ReservedSeats.ReturnWindow;

        Assert.Equal(
            eSeatDecision.Admit,
            seats.DecideFor(Seats(), "5", [Client(1, "1")], later)
        );
    }

    [Fact]
    public void APlayerSteamHasNotConfirmedYetKeepsTheirSeatToo()
    {
        var (seats, _) = Full(
            Seats(),
            Client(1, "1"),
            Client(2, "2"),
            Client(3, "3", authorized: false),
            Client(4, Supporter)
        );
        seats.MapLoaded(Start.AddSeconds(5));

        List<SeatClient> back = [Client(1, "1"), Client(2, "2"), Client(4, Supporter)];
        Assert.Equal(
            eSeatDecision.Admit,
            seats.DecideFor(Seats(), "3", back, Start.AddSeconds(25))
        );
    }

    [Fact]
    public void AServerThatSleptKeepsNoSeats()
    {
        var (seats, _) = Full(Seats(), Client(1, "1"), Client(2, "2"), Client(3, "3"));
        seats.MapLoaded(Start.AddHours(1));

        Assert.Equal(
            eSeatDecision.Admit,
            seats.DecideFor(Seats(), "5", [], Start.AddHours(1).AddSeconds(5))
        );
    }

    [Fact]
    public void WhoeverLeftBeforeTheMapChangedHasNoSeatToComeBackTo()
    {
        ReservedSeats seats = new();
        seats.Settle(Seats(), [Client(1, "1"), Client(2, "2"), Client(3, "3")], Start);
        seats.Settle(Seats(), [Client(1, "1"), Client(2, "2")], Start.AddSeconds(30));
        seats.MapLoaded(Start.AddSeconds(40));

        Assert.Equal(
            eSeatDecision.Admit,
            seats.DecideFor(Seats(), "5", [Client(1, "1")], Start.AddSeconds(41))
        );
    }

    [Fact]
    public void AClaimSteamDoesNotConfirmKicksTheNewcomer()
    {
        var (seats, clients) = Full(Seats(), Client(1, "1"), Client(2, "2"), Client(3, "3"));
        seats.Connecting(Supporter, eSeatDecision.AdmitHidden, Start);
        clients.Add(Client(4, Supporter, authorized: false));
        Assert.Empty(seats.Settle(Seats(), clients, Start.AddSeconds(1)));

        clients[3] = new SeatClient(4, Supporter, "666", true);

        Assert.Equal(
            [new SeatAction(eSeatAction.KickNewcomer, 4)],
            seats.Settle(Seats(), clients, Start.AddSeconds(2))
        );
    }

    [Fact]
    public void AClaimSteamNeverConfirmsKicksTheNewcomer()
    {
        var (seats, clients) = Full(Seats(), Client(1, "1"), Client(2, "2"), Client(3, "3"));
        seats.Connecting(Supporter, eSeatDecision.AdmitHidden, Start);
        clients.Add(Client(4, Supporter, authorized: false));

        Assert.Empty(seats.Settle(Seats(), clients, Start.AddSeconds(5)));
        Assert.Equal(
            [new SeatAction(eSeatAction.KickNewcomer, 4)],
            seats.Settle(Seats(), clients, Start + ReservedSeats.AuthWindow + TimeSpan.FromSeconds(1))
        );
    }

    [Fact]
    public void ARefusedPlayerLetInIsKickedOnceIn()
    {
        var (seats, clients) = Full(Seats(), Client(1, "1"), Client(2, "2"), Client(3, "3"));
        seats.Connecting("4", eSeatDecision.RefuseFull, Start);
        clients.Add(Client(4, "4", inGame: false));

        Assert.Empty(seats.Settle(Seats(), clients, Start.AddSeconds(1)));

        clients[3] = Client(4, "4");

        Assert.Equal(
            [new SeatAction(eSeatAction.KickRefused, 4)],
            seats.Settle(Seats(), clients, Start.AddSeconds(2))
        );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ARefusedPlayerWhoConnectsAgainHasNoSeat(bool isKicked)
    {
        var (seats, clients) = Full(Seats(), Client(1, "1"), Client(2, "2"), Client(3, "3"));
        seats.Connecting("4", eSeatDecision.RefuseFull, Start);
        clients.Add(Client(4, "4", inGame: isKicked));
        seats.Settle(Seats(), clients, Start.AddSeconds(1));

        Assert.Equal(
            eSeatDecision.RefuseFull,
            seats.DecideFor(Seats(), "4", clients, Start.AddSeconds(2))
        );
    }

    [Fact]
    public void ALeftSupporterTakesItsClaimWithIt()
    {
        var (seats, clients) = Full(Seats(), Client(1, "1"), Client(2, "2"), Client(3, "3"));
        seats.Connecting(Supporter, eSeatDecision.AdmitHidden, Start);
        clients.Add(Client(4, Supporter, authorized: false));
        seats.Settle(Seats(), clients, Start.AddSeconds(1));

        seats.Left(4);
        clients.RemoveAt(3);
        seats.Connecting("5", eSeatDecision.RefuseFull, Start.AddSeconds(2));
        clients.Add(Client(4, "5"));

        Assert.Equal(
            [new SeatAction(eSeatAction.KickRefused, 4)],
            seats.Settle(Seats(), clients, Start.AddSeconds(2))
        );
    }

    [Fact]
    public void ARefusedPlayerLoadingPastTheWindowIsStillKickedOnceIn()
    {
        var (seats, clients) = Full(Seats(), Client(1, "1"), Client(2, "2"), Client(3, "3"));
        seats.Connecting("4", eSeatDecision.RefuseFull, Start);
        clients.Add(Client(4, "4", inGame: false));
        Assert.Empty(seats.Settle(Seats(), clients, Start.AddSeconds(1)));

        TimeSpan later = ReservedSeats.RefusedWindow + TimeSpan.FromMinutes(1);
        Assert.Empty(seats.Settle(Seats(), clients, Start + later));

        clients[3] = Client(4, "4");
        Assert.Equal(
            [new SeatAction(eSeatAction.KickRefused, 4)],
            seats.Settle(Seats(), clients, Start + later + TimeSpan.FromSeconds(1))
        );
    }

    [Fact]
    public void AnUnconfirmedClientPastThePublicSeatsIsLeftToSteam()
    {
        var (seats, clients) = Full(Seats(), Client(1, "1"), Client(2, "2"), Client(3, "3"));
        clients.Add(Client(4, Supporter, authorized: false));

        Assert.Empty(seats.Settle(Seats(), clients, Start.AddSeconds(1)));
    }

    [Fact]
    public void ReadsItsSeatsFromTheAccessList()
    {
        Assert.Null(ReservedSeatsConfig.From(new ServerAccessList { reserved_slots = 0, max_players = 10 }));

        ReservedSeatsConfig? seats = ReservedSeatsConfig.From(
            new ServerAccessList
            {
                reserved_slots = 2,
                max_players = 10,
                visible_max_players = 10,
                priority_steam_ids = [" 7 ", ""],
            }
        );

        Assert.NotNull(seats);
        Assert.True(seats!.HasPriority("7"));
        Assert.False(seats.HasPriority(""));
    }
}
