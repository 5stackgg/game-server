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
