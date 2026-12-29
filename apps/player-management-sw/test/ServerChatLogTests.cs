using System.Net;
using System.Net.Http;
using System.Text.Json;
using FiveStack.Entities.PlayerManagement;
using FiveStack.Utilities;
using Xunit;

public class ServerChatLogTests
{
    private const string Nyx = "76561198000000001";
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

    private sealed class Panel : HttpMessageHandler
    {
        public HttpStatusCode Status = HttpStatusCode.OK;
        public Action? During;
        public readonly List<string> Urls = new();
        public readonly List<List<ServerChatLine>> Sent = new();

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            Urls.Add(request.RequestUri!.ToString());
            string body = await request.Content!.ReadAsStringAsync(cancellationToken);
            Sent.Add(JsonSerializer.Deserialize<ServerChatRequest>(body)!.lines);
            During?.Invoke();

            return new HttpResponseMessage(Status) { Content = new StringContent("{}") };
        }
    }

    private readonly Panel _panel = new();
    private readonly List<string> _warnings = new();
    private readonly PlayerManagementSettings _settings = new()
    {
        API_DOMAIN = "https://api.example.com",
        SERVER_ID = "11111111-1111-1111-1111-111111111111",
        SERVER_API_PASSWORD = "secret",
    };

    private ServerChatLog Log()
    {
        return new ServerChatLog(
            new SanctionsClient(new HttpClient(_panel)),
            () => _settings,
            _warnings.Add
        );
    }

    [Fact]
    public async Task Sends_what_was_said_once()
    {
        ServerChatLog log = Log();
        log.Said(Nyx, "nyx", true, " rush b ", Now);
        log.Said(Nyx, "nyx", false, "gg", Now);

        await log.Tick(Now);
        await log.Tick(Now.AddSeconds(1));

        List<ServerChatLine> lines = Assert.Single(_panel.Sent);
        Assert.Equal(
            "https://api.example.com/sanctions/server/11111111-1111-1111-1111-111111111111/chat",
            _panel.Urls[0]
        );
        Assert.Equal(["rush b", "gg"], lines.Select(line => line.message));
        Assert.Equal([true, false], lines.Select(line => line.team));
        Assert.Equal(Now.ToUnixTimeMilliseconds(), lines[0].at);
        Assert.True(lines[1].at > lines[0].at);
    }

    [Fact]
    public void Leaves_out_hidden_commands_and_empty_lines()
    {
        ServerChatLog log = Log();
        log.Said(Nyx, "nyx", false, "/ws", Now);
        log.Said(Nyx, "nyx", false, "  ", Now);
        log.Said(Nyx, "nyx", false, null, Now);
        Assert.Equal(0, log.Waiting());

        log.Said(Nyx, "nyx", false, "!ws", Now);
        Assert.Equal(1, log.Waiting());
    }

    [Fact]
    public async Task Keeps_lines_the_panel_did_not_take_and_waits_longer_each_time()
    {
        ServerChatLog log = Log();
        _panel.Status = HttpStatusCode.BadGateway;
        log.Said(Nyx, "nyx", false, "gg", Now);

        await log.Tick(Now);
        await log.Tick(Now.AddSeconds(1));
        Assert.Single(_panel.Sent);

        await log.Tick(Now.AddSeconds(2));
        await log.Tick(Now.AddSeconds(5));
        Assert.Equal(2, _panel.Sent.Count);
        Assert.Single(_warnings);

        _panel.Status = HttpStatusCode.OK;
        await log.Tick(Now.AddSeconds(6));
        Assert.Equal(0, log.Waiting());
        Assert.Equal(_panel.Sent[0][0].at, _panel.Sent[2][0].at);
    }

    [Fact]
    public async Task Holds_a_bounded_number_and_drops_the_oldest()
    {
        ServerChatLog log = Log();
        for (int i = 0; i < ServerChatLog.MaxWaiting + 10; i++)
        {
            log.Said(Nyx, "nyx", false, $"line {i}", Now);
        }

        Assert.Equal(ServerChatLog.MaxWaiting, log.Waiting());

        await log.Tick(Now);
        Assert.Equal(ServerChatLog.MaxPerSend, _panel.Sent[0].Count);
        Assert.Equal("line 10", _panel.Sent[0][0].message);
        Assert.Equal(ServerChatLog.MaxWaiting - ServerChatLog.MaxPerSend, log.Waiting());
    }

    [Fact]
    public async Task Keeps_what_was_said_while_sending()
    {
        ServerChatLog log = Log();
        log.Said(Nyx, "nyx", false, "one", Now);
        _panel.During = () => log.Said(Nyx, "nyx", false, "two", Now);

        await log.Tick(Now);

        Assert.Equal(1, log.Waiting());
    }

    [Fact]
    public async Task Sends_nothing_without_a_panel()
    {
        _settings.SERVER_API_PASSWORD = "";
        ServerChatLog log = Log();
        log.Said(Nyx, "nyx", false, "gg", Now);

        await log.Tick(Now);

        Assert.Empty(_panel.Sent);
        Assert.Empty(_warnings);
        Assert.Equal(0, log.Waiting());
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, 1)]
    [InlineData(HttpStatusCode.RequestEntityTooLarge, 1)]
    [InlineData(HttpStatusCode.InternalServerError, ServerChatLog.MaxRefused)]
    public async Task Gives_up_on_lines_the_panel_keeps_refusing(HttpStatusCode status, int tries)
    {
        _panel.Status = status;
        ServerChatLog log = Log();
        log.Said(Nyx, "nyx", false, "gg", Now);

        for (int i = 1; i <= tries; i++)
        {
            Assert.Equal(1, log.Waiting());
            await log.Tick(Now.AddMinutes(i));
        }

        Assert.Equal(tries, _panel.Sent.Count);
        Assert.Equal(0, log.Waiting());
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task Keeps_the_lines_while_the_panel_is_away(HttpStatusCode status)
    {
        _panel.Status = status;
        ServerChatLog log = Log();
        log.Said(Nyx, "nyx", false, "gg", Now);

        for (int i = 1; i <= ServerChatLog.MaxRefused * 2; i++)
        {
            await log.Tick(Now.AddMinutes(i));
        }

        Assert.Equal(1, log.Waiting());
    }
}
