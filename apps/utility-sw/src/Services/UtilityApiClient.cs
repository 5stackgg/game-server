using System.Net.Http;
using System.Text;
using System.Text.Json;
using FiveStack.Entities.Practice;
using FiveStack.Utilities;
using Microsoft.Extensions.Logging;

namespace UtilityPractice;

// Everything the plugin says to the panel goes through here. Two rules hold for
// every method: it never throws at its caller, and it never runs on the game
// thread past its first await, because a practice server that stutters while a
// lineup uploads is worse than one that loses the upload.
//
// This is also the only place that knows the API's shapes. The API owns the
// wire contract, so LineupRecord is translated to and from it here rather than
// being sent as-is.
public class UtilityApiClient
{
    // A save that could not reach the panel is worth keeping, but only so many:
    // an offline practice server left running overnight must not grow forever.
    private const int MaxQueued = 64;

    private const int RetrySeconds = 10;

    // About half an hour of retries on a server that is ticking. Counted in
    // attempts so a hibernating server does not use them up, and a head that is
    // still refused by then is holding up everything behind it.
    public const int MaxAttempts = 180;


    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);

    private readonly UtilityConfig _config;
    private readonly ILogger<UtilityApiClient> _logger;

    private readonly object _queueLock = new object();
    private readonly Queue<QueuedSave> _retryQueue = new Queue<QueuedSave>();
    private readonly Queue<QueuedResult> _resultQueue = new Queue<QueuedResult>();
    private readonly List<QueuedSave> _firstSends = new List<QueuedSave>();
    private readonly SemaphoreSlim _draining = new SemaphoreSlim(1, 1);
    private int _secondsHeld;

    public UtilityApiClient(UtilityConfig config, ILogger<UtilityApiClient> logger)
    {
        _config = config;
        _logger = logger;
    }

    // One save as it stood when it was made. A throw saved twice is two lineups
    // sharing one record, so nothing a retry sends can be read back off that
    // record, and client_id is minted here: per save, and kept by its retries.
    private sealed class QueuedSave
    {
        public required LineupRecord Record { get; init; }
        public required string Body { get; init; }
        public required string Map { get; init; }
        public required string Name { get; init; }
        public required string Author { get; init; }
        public int Attempts { get; set; }
        public bool Withdrawn { get; set; }

        // Left this server at least once, so it may be on the panel.
        public bool Sent { get; set; }
    }

    private sealed class QueuedResult
    {
        public required UtilityPracticeResultPayload Payload { get; init; }
        public int Attempts { get; set; }
    }

    // A save from another map stops here. Until this is known nothing is sent.
    public string Map { get; set; } = "";

    private class IngestResponse
    {
        public string? id { get; set; }
    }

    public int QueuedCount
    {
        get
        {
            lock (_queueLock)
            {
                return _retryQueue.Count + _resultQueue.Count;
            }
        }
    }

    public enum eIngestOutcome
    {
        Delivered,
        Held,
        Refused,
        Withdrawn,
    }

    public sealed class IngestResult
    {
        public eIngestOutcome Outcome { get; init; }
        public string? Id { get; init; }
        public string Name { get; init; } = "";

        // The panel said no, which it only does to a save it does not have.
        public bool PanelRefused { get; init; }
    }

    // Raised off the game thread with the author and the name, for a save the
    // player deleted that the panel kept all the same.
    public event Action<string, string>? WithdrawnDeleteFailed;

    // Raised off the game thread, for a held save that got its answer on a
    // retry: whoever saved it has stopped waiting, and its panel id is only
    // here.
    public event Action<LineupRecord, IngestResult>? SaveRetried;

    // Called once a second from the game thread. A player told a save will
    // retry is owed one, and no later save or map load is sure to come along.
    public Task Second()
    {
        if (QueuedCount == 0)
        {
            _secondsHeld = 0;
            return Task.CompletedTask;
        }

        if (++_secondsHeld < RetrySeconds)
        {
            return Task.CompletedTask;
        }

        _secondsHeld = 0;

        return Task.Run(Drain);
    }

    public async Task<IngestResult> Ingest(LineupRecord record, string? workshopId = null)
    {
        QueuedSave? sending = Snapshot(record, workshopId);

        if (sending == null)
        {
            return new IngestResult { Outcome = eIngestOutcome.Refused, Name = record.name };
        }

        lock (_queueLock)
        {
            _firstSends.Add(sending);
        }

        IngestResult result = await Post(sending);
        QueuedSave? evicted = null;

        lock (_queueLock)
        {
            _firstSends.Remove(sending);

            if (result.Outcome == eIngestOutcome.Held)
            {
                evicted = Enqueue(sending);
            }
        }

        if (evicted != null)
        {
            ReportEvicted(evicted);
        }

        if (sending.Withdrawn)
        {
            // Held, it is on the queue now, and that is where it gets settled.
            if (result.Outcome != eIngestOutcome.Held)
            {
                await DeleteWithdrawn(sending, result);
            }

            return Answer(sending, eIngestOutcome.Withdrawn);
        }

        if (result.Outcome == eIngestOutcome.Delivered)
        {
            // The panel is reachable again, so anything held back can go now.
            _ = Drain();
        }

        return result;
    }

    // The executes a player can load from the menu: theirs and their team's,
    // on the map the server is on. Null from a panel too old to be asked.
    public async Task<List<UtilityPlaybook>?> Playbooks(ulong steamId)
    {
        string? body = await SendText(HttpMethod.Get, $"/utility/playbooks?steam_id={steamId}", null);

        if (body == null)
        {
            return null;
        }

        try
        {
            return ReadList<UtilityPlaybook>(body, "playbooks");
        }
        catch (Exception error)
        {
            _logger.LogError(error, "unable to read the executes");

            return null;
        }
    }

    // The maps the menu offers, and whether this player may move the server
    // to one. Null from a panel too old to be asked.
    public async Task<PracticeMaps?> MapsFor(ulong steamId)
    {
        string? body = await SendText(
            HttpMethod.Get,
            $"/utility/practice-maps?steam_id={steamId}",
            null
        );

        if (body == null)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<PracticeMaps>(body, PracticeJson.Options);
        }
        catch (Exception error)
        {
            _logger.LogError(error, "unable to read the practice maps");

            return null;
        }
    }

    // Asks the panel to move this server, as the panel's own button does: the
    // panel then tells the server to change level. Null when it went through,
    // otherwise why not.
    public async Task<string?> ChangePracticeMap(ulong steamId, string map)
    {
        string body = JsonSerializer.Serialize(
            new { steam_id = steamId.ToString(), map_name = map },
            PracticeJson.Options
        );

        string? response = await SendText(HttpMethod.Post, "/utility/practice-map", body);

        if (response == null)
        {
            return "the website did not answer";
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(response);
            JsonElement root = document.RootElement;

            if (
                root.TryGetProperty("success", out JsonElement success)
                && success.ValueKind == JsonValueKind.True
            )
            {
                return null;
            }

            return
                root.TryGetProperty("error", out JsonElement error)
                && error.ValueKind == JsonValueKind.String
                ? error.GetString()
                : "the website refused";
        }
        catch (JsonException)
        {
            return "the website gave an answer this cannot read";
        }
    }

    // Raised off the game thread, with what the library said about how the
    // player is doing: their totals by lineup id, and how many in a row the
    // panel calls mastered. Either may be missing from an older panel.
    public event Action<ulong, Dictionary<string, UtilityPracticeResult>, int?>? LibraryProgress;

    public async Task<List<LineupRecord>?> Library(string map, ulong steamId)
    {
        string? body = await SendText(
            HttpMethod.Get,
            $"/utility/library?map={Uri.EscapeDataString(map)}&steam_id={steamId}",
            null
        );

        if (body == null)
        {
            return null;
        }

        try
        {
            List<UtilityLibraryRow>? rows = ReadList<UtilityLibraryRow>(body, "lineups", "utility");

            if (rows != null)
            {
                LibraryProgress?.Invoke(
                    steamId,
                    rows.Where(row => row.id != null && row.progress != null)
                        .GroupBy(row => row.id!)
                        .ToDictionary(group => group.Key, group => group.First().progress!),
                    ReadInt(body, "mastery_streak")
                );
            }

            return rows == null
                ? new List<LineupRecord>()
                : rows.Select(row => row.ToLineup()).ToList();
        }
        catch (Exception error)
        {
            _logger.LogError(error, "unable to read the lineup library");
            return null;
        }
    }

    // A library row carries no flight path and no measured bloom, so both cost
    // one more call.
    public async Task<UtilityTrajectoryArtifact?> Trajectory(string id, ulong steamId)
    {
        byte[]? body = await Send(
            HttpMethod.Get,
            $"/utility/{Uri.EscapeDataString(id)}/trajectory?steam_id={steamId}",
            null
        );

        if (body == null)
        {
            return null;
        }

        try
        {
            return UtilityTrajectoryArtifact.Parse(body);
        }
        catch (Exception error)
        {
            _logger.LogError(error, "unable to read the trajectory for {id}", id);
            return null;
        }
    }

    // The only way the panel learns anybody is on this server. A match server
    // reports connects over the match-events socket; a practice server has no
    // such socket, and without this every session reads as empty and gets
    // reaped out from under whoever is throwing.
    // The relay rides along rather than getting a heartbeat of its own: it is
    // the same fact about the same server on the same schedule. The caller
    // never sends this while the relay is pending: the report says the server
    // is up, and until then it is not.
    public async Task Occupancy(IReadOnlyCollection<ulong> steamIds, SteamRelayReport relay)
    {
        string body = JsonSerializer.Serialize(
            new
            {
                steam_ids = steamIds.Select(id => id.ToString()).ToArray(),
                on_steam_relay = relay.OnRelay,
                steam_relay = relay.Address,
            },
            PracticeJson.Options
        );

        await SendText(HttpMethod.Post, "/utility/occupancy", body);
    }

    // Fire and forget on map load. A failure is not retried: the next map load
    // reports again, and a map nobody ever loads again does not need callouts.
    public async Task Callouts(string map, IReadOnlyCollection<MapCalloutPayload> callouts)
    {
        if (string.IsNullOrEmpty(map) || callouts.Count == 0)
        {
            return;
        }

        string body = JsonSerializer.Serialize(
            new MapCalloutsPayload { map = map, callouts = callouts.ToList() },
            PracticeJson.Options
        );

        await SendText(HttpMethod.Post, "/utility/callouts", body);
    }

    // NotRunning is the panel's answer for a server nobody has opened a
    // session on: the normal state of an idle practice server, not a failure.
    public readonly record struct SessionFetch(PracticeSessionData? Session, bool NotRunning);

    // The panel calls this server up the moment it asks for its session, and
    // hands out a connect string straight after. So where it can be reached
    // goes with the question, not on the next occupancy report.
    public async Task<SessionFetch> Session(
        string? map,
        string? workshopId,
        SteamRelayReport relay
    )
    {
        // Send answers null without a word when it is not configured, which
        // would read as a failed fetch with no reason given.
        if (!_config.IsConnected())
        {
            _logger.LogWarning("no panel url or api password; cannot fetch the practice session");
            return default;
        }

        var query = new List<string>();

        // Always, and empty on an official map: a plugin that sends no key at all
        // is one the panel leaves alone, because it cannot say which level it is on.
        query.Add($"workshop_id={Uri.EscapeDataString(workshopId ?? "")}");

        if (!string.IsNullOrEmpty(map))
        {
            query.Add($"map={Uri.EscapeDataString(map)}");
        }

        query.Add($"on_steam_relay={(relay.OnRelay ? "true" : "false")}");

        if (!string.IsNullOrEmpty(relay.Address))
        {
            query.Add($"steam_relay={Uri.EscapeDataString(relay.Address)}");
        }

        string route = $"/utility/session?{string.Join("&", query)}";

        var outcome = new SendOutcome { Expected = NotRunning };
        string? body = await SendText(HttpMethod.Get, route, null, outcome);

        if (body == null)
        {
            return new SessionFetch(null, NotRunning(outcome.Status, outcome.Reason));
        }

        try
        {
            return new SessionFetch(
                JsonSerializer
                    .Deserialize<UtilitySessionRow>(body, PracticeJson.Options)
                    ?.ToSession(),
                false
            );
        }
        catch (Exception error)
        {
            _logger.LogError(error, "unable to read the practice session");
            return default;
        }
    }

    // Matched on the message too: any other 404, a wrong panel url or a panel
    // without this route, is a real failure.
    private static bool NotRunning(int status, string reason)
    {
        return status == 404
            && reason.Contains("not running a practice session", StringComparison.Ordinal);
    }

    // The panel recomputes the distance from the lineup it owns, so this is a
    // report and not a claim. A result that could not be delivered goes on the
    // same retry queue a save does -- nobody is waiting to be told about it by
    // then, which is why only the live attempt answers.
    public async Task<UtilityPracticeResult?> PracticeResult(UtilityPracticeResultPayload payload)
    {
        var outcome = new SendOutcome();
        UtilityPracticeResult? result = await PostResult(payload, outcome);

        if (result == null)
        {
            // Only worth keeping if asking again could go differently. A
            // refusal queued here is one the queue would replay at the head
            // forever, and everything behind it would never be delivered.
            if (!outcome.Rejected)
            {
                EnqueueResult(payload);
            }
            return null;
        }

        _ = Drain();

        return result;
    }

    // A render take's smoke, for the lineup it filmed. Fire and forget, and not
    // queued: the next render of the lineup records it again.
    public async Task RenderSmokeVoxels(string lineupId, SmokeVoxelPayload payload)
    {
        string body = JsonSerializer.Serialize(payload, PracticeJson.Options);

        await SendText(
            HttpMethod.Post,
            $"/utility/{Uri.EscapeDataString(lineupId)}/smoke-voxels",
            body
        );
    }

    // A lineup discovery the panel wants thrown, by its id. Only a render
    // server is ever told to run one.
    public async Task<DiscoveryJob?> DiscoveryJob(string id)
    {
        string? body = await SendText(HttpMethod.Get, $"/utility/discovery/{Uri.EscapeDataString(id)}/job", null);

        if (body == null)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<DiscoveryJob>(body, PracticeJson.Options);
        }
        catch (Exception error)
        {
            _logger.LogError(error, "unable to read discovery {id}", id);
            return null;
        }
    }

    public async Task<bool> DiscoveryResults(string id, List<DiscoveryOutcome> outcomes)
    {
        string body = JsonSerializer.Serialize(new { outcomes }, PracticeJson.Options);

        return await SendUntilTaken($"/utility/discovery/{Uri.EscapeDataString(id)}/results", body);
    }

    public async Task<bool> DiscoverySmoke(string id, string resultId, SmokeVoxelPayload smoke)
    {
        string body = JsonSerializer.Serialize(
            new { result_id = resultId, smoke_voxels = smoke },
            PracticeJson.Options
        );

        return await SendText(HttpMethod.Post, $"/utility/discovery/{Uri.EscapeDataString(id)}/smoke", body)
            != null;
    }

    public async Task<bool> DiscoveryDone(string id, string? error)
    {
        string body = JsonSerializer.Serialize(new { error }, PracticeJson.Options);

        return await SendUntilTaken($"/utility/discovery/{Uri.EscapeDataString(id)}/done", body);
    }

    public async Task<bool> Delete(string id, string steamId)
    {
        string route =
            $"/utility/{Uri.EscapeDataString(id)}?steam_id={Uri.EscapeDataString(steamId)}";

        return await SendText(HttpMethod.Delete, route, null) != null;
    }

    // A send that lost its answer may have landed, so a withdrawn save that
    // leaves without a word from the panel may still be there. Only the panel
    // turning it down says it is not.
    private async Task DeleteWithdrawn(QueuedSave save, IngestResult sent)
    {
        if (sent.PanelRefused || !save.Sent)
        {
            return;
        }

        if (sent.Id == null || !await Delete(sent.Id, save.Author))
        {
            WithdrawnDeleteFailed?.Invoke(save.Author, save.Name);
        }
    }

    private void ReportEvicted(QueuedSave evicted)
    {
        if (evicted.Withdrawn)
        {
            if (evicted.Sent)
            {
                WithdrawnDeleteFailed?.Invoke(evicted.Author, evicted.Name);
            }

            return;
        }

        SaveRetried?.Invoke(evicted.Record, Answer(evicted, eIngestOutcome.Refused));
    }

    // A player deleted a save the panel has not answered for. It still goes
    // out: a send that lost its answer may have landed, and sending it again is
    // how to learn the id that has to be deleted.
    public void Withdraw(string clientId)
    {
        lock (_queueLock)
        {
            foreach (QueuedSave queued in _firstSends.Concat(_retryQueue))
            {
                if (queued.Record.client_id == clientId)
                {
                    queued.Withdrawn = true;
                }
            }
        }
    }

    // Retries oldest first: a player's saves replay in the order they threw
    // them, so the library reads the way the session went.
    public async Task Drain()
    {
        if (!_config.IsConnected() || !await _draining.WaitAsync(0))
        {
            return;
        }

        try
        {
            while (true)
            {
                QueuedSave? queued;
                lock (_queueLock)
                {
                    if (!_retryQueue.TryPeek(out queued))
                    {
                        break;
                    }
                }

                IngestResult sent = await Post(queued);

                if (sent.Outcome == eIngestOutcome.Held && ++queued.Attempts < MaxAttempts)
                {
                    return;
                }

                // Delivered, refused outright or given up on -- either way it
                // leaves the queue, so one bad save cannot hold up the ones
                // behind it.
                Settle(_retryQueue, queued);

                if (queued.Withdrawn)
                {
                    await DeleteWithdrawn(queued, sent);
                    continue;
                }

                SaveRetried?.Invoke(
                    queued.Record,
                    sent.Outcome == eIngestOutcome.Held
                        ? Answer(queued, eIngestOutcome.Refused)
                        : sent
                );
            }

            while (true)
            {
                QueuedResult? queued;
                lock (_queueLock)
                {
                    if (!_resultQueue.TryPeek(out queued))
                    {
                        return;
                    }
                }

                var outcome = new SendOutcome();

                if (
                    await PostResult(queued.Payload, outcome) == null
                    && !outcome.Rejected
                    && ++queued.Attempts < MaxAttempts
                )
                {
                    return;
                }

                // Delivered, refused outright or given up on -- either way it
                // leaves the queue, so one bad payload cannot hold up the ones
                // behind it.
                Settle(_resultQueue, queued);
            }
        }
        finally
        {
            _draining.Release();
        }
    }

    // By reference: Enqueue may have evicted this one while it was being sent,
    // and the head now is something that has not been.
    private void Settle<T>(Queue<T> queue, T queued)
        where T : class
    {
        lock (_queueLock)
        {
            if (queue.TryPeek(out T? head) && ReferenceEquals(head, queued))
            {
                queue.Dequeue();
            }
        }
    }

    // Hands back what had to go to make room. The player was told that one
    // would retry, and the caller tells them otherwise outside the lock.
    private QueuedSave? Enqueue(QueuedSave queued)
    {
        lock (_queueLock)
        {
            QueuedSave? evicted = null;

            if (_retryQueue.Count >= MaxQueued)
            {
                _retryQueue.TryDequeue(out evicted);
            }

            _retryQueue.Enqueue(queued);

            return evicted;
        }
    }

    private void EnqueueResult(UtilityPracticeResultPayload payload)
    {
        lock (_queueLock)
        {
            while (_resultQueue.Count >= MaxQueued)
            {
                _resultQueue.TryDequeue(out _);
            }

            _resultQueue.Enqueue(new QueuedResult { Payload = payload });
        }
    }

    // Metadata only. Geometry is deliberately not sendable: a lineup that moves
    // silently turns every scored attempt against it into a measurement of
    // something else, and the row keeps its id precisely so that history stays
    // attached.
    public enum eEditOutcome
    {
        Saved,
        NotYours,
        AlreadyPractised,
        Failed,
    }

    public sealed class EditResult
    {
        public eEditOutcome Outcome { get; init; }

        // The author's own hit rate on this lineup was cleared, which is worth
        // saying out loud rather than letting them discover it.
        public bool ProgressReset { get; init; }
    }

    public async Task<EditResult> Update(
        string lineupId,
        ulong steamId,
        string name,
        string? description,
        string visibility
    )
    {
        return await Patch(
            lineupId,
            new Dictionary<string, object?>
            {
                ["steam_id"] = steamId.ToString(),
                ["name"] = name,
                ["description"] = description,
                ["visibility"] = visibility,
            }
        );
    }

    public async Task<EditResult> UpdateBots(
        string lineupId,
        ulong steamId,
        IReadOnlyList<LineupBot> bots
    )
    {
        return await Patch(
            lineupId,
            new Dictionary<string, object?> { ["steam_id"] = steamId.ToString(), ["bots"] = bots }
        );
    }

    private async Task<EditResult> Patch(string lineupId, Dictionary<string, object?> payload)
    {
        string body;

        try
        {
            body = JsonSerializer.Serialize(payload, PracticeJson.Options);
        }
        catch (Exception error)
        {
            _logger.LogError(error, "unable to serialize an edit for {lineup}", lineupId);

            return new EditResult { Outcome = eEditOutcome.Failed };
        }

        var outcome = new SendOutcome();
        string? response = await SendText(
            new HttpMethod("PATCH"),
            $"/utility/{Uri.EscapeDataString(lineupId)}",
            body,
            outcome
        );

        if (response != null)
        {
            return new EditResult
            {
                Outcome = eEditOutcome.Saved,
                ProgressReset = Flag(response, "progress_reset"),
            };
        }

        // Both refusals are 403 and mean completely different things to the
        // player. Read the machine-readable reason, never the prose: the
        // wording is the panel's to change.
        if (outcome.Status == 403)
        {
            return new EditResult
            {
                Outcome = Reason(outcome.Reason) == "already_practised"
                    ? eEditOutcome.AlreadyPractised
                    : eEditOutcome.NotYours,
            };
        }

        return new EditResult { Outcome = eEditOutcome.Failed };
    }

    private static string Reason(string json)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(json);

            return document.RootElement.TryGetProperty("reason", out JsonElement value)
                && value.ValueKind == JsonValueKind.String
                ? value.GetString() ?? ""
                : "";
        }
        catch
        {
            return "";
        }
    }

    private static bool Flag(string json, string property)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(json);

            return document.RootElement.TryGetProperty(property, out JsonElement value)
                && value.ValueKind == JsonValueKind.True;
        }
        catch
        {
            return false;
        }
    }

    private QueuedSave? Snapshot(LineupRecord record, string? workshopId)
    {
        try
        {
            UtilityIngestPayload payload = UtilityIngestPayload.From(record);
            payload.client_id = Guid.NewGuid().ToString();
            payload.map = record.map;
            payload.workshop_id = string.IsNullOrEmpty(workshopId) ? null : workshopId;

            return new QueuedSave
            {
                Record = record,
                Body = JsonSerializer.Serialize(payload, PracticeJson.Options),
                Map = record.map,
                Name = record.name,
                Author = record.author_steam_id,
            };
        }
        catch (Exception error)
        {
            // Unserializable means it will never succeed; dropping it beats
            // wedging the queue behind it.
            _logger.LogError(error, "unable to serialize lineup {client_id}", record.client_id);
            return null;
        }
    }

    private static IngestResult Answer(QueuedSave save, eIngestOutcome outcome, string? id = null)
    {
        return new IngestResult { Outcome = outcome, Id = id, Name = save.Name };
    }

    private async Task<IngestResult> Post(QueuedSave save)
    {
        if (string.IsNullOrEmpty(Map))
        {
            return Answer(save, eIngestOutcome.Held);
        }

        // One already sent may have landed, and only the panel can say: it answers
        // a save it has before it looks at the map. Refusing here would tell a
        // player a saved lineup was not saved.
        if (!save.Sent && save.Map != Map)
        {
            _logger.LogWarning(
                "not sending lineup {client_id}: saved on {saved}, the server is on {map}",
                save.Record.client_id,
                save.Map,
                Map
            );
            return Answer(save, eIngestOutcome.Refused);
        }

        save.Sent = true;

        var outcome = new SendOutcome();
        string? response = await SendText(HttpMethod.Post, "/utility/ingest", save.Body, outcome);

        if (response == null)
        {
            return outcome.Rejected
                ? new IngestResult
                {
                    Outcome = eIngestOutcome.Refused,
                    Name = save.Name,
                    PanelRefused = true,
                }
                : Answer(save, eIngestOutcome.Held);
        }

        try
        {
            return Answer(
                save,
                eIngestOutcome.Delivered,
                JsonSerializer.Deserialize<IngestResponse>(response, PracticeJson.Options)?.id
            );
        }
        catch (Exception error)
        {
            // The panel answered, so it has the lineup. Only the id is missing,
            // which is not worth a send that a panel without client_id would
            // save a second time.
            _logger.LogError(error, "unable to read the ingest response");
            return Answer(save, eIngestOutcome.Delivered);
        }
    }

    private async Task<UtilityPracticeResult?> PostResult(
        UtilityPracticeResultPayload payload,
        SendOutcome? outcome = null
    )
    {
        payload.server_id = string.IsNullOrEmpty(_config.ServerId) ? null : _config.ServerId;

        string body;

        try
        {
            body = JsonSerializer.Serialize(payload, PracticeJson.Options);
        }
        catch (Exception error)
        {
            _logger.LogError(error, "unable to serialize a practice result");

            if (outcome != null)
            {
                outcome.Rejected = true;
            }

            return null;
        }

        string? response = await SendText(
            HttpMethod.Post,
            "/utility/practice-result",
            body,
            outcome
        );

        if (response == null)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<UtilityPracticeResult>(response, PracticeJson.Options);
        }
        catch (Exception error)
        {
            _logger.LogError(error, "unable to read the practice result");
            return null;
        }
    }

    // Accepts either a bare array or an envelope naming one, so a wrapper key
    // on the API side is not a silently empty library.
    private static int? ReadInt(string body, string property)
    {
        using JsonDocument document = JsonDocument.Parse(body);

        return
            document.RootElement.ValueKind == JsonValueKind.Object
            && document.RootElement.TryGetProperty(property, out JsonElement value)
            && value.ValueKind == JsonValueKind.Number
            && value.TryGetInt32(out int number)
            ? number
            : null;
    }

    private static List<T>? ReadList<T>(string body, params string[] properties)
    {
        using JsonDocument document = JsonDocument.Parse(body);

        if (document.RootElement.ValueKind == JsonValueKind.Array)
        {
            return document.RootElement.Deserialize<List<T>>(PracticeJson.Options);
        }

        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (string property in properties)
        {
            if (
                document.RootElement.TryGetProperty(property, out JsonElement value)
                && value.ValueKind == JsonValueKind.Array
            )
            {
                return value.Deserialize<List<T>>(PracticeJson.Options);
            }
        }

        return null;
    }

    // Why a request failed, for the two callers that queue what they could not
    // deliver. A 4xx is the panel saying this request is wrong and will stay
    // wrong; retrying one forever is how a single rejected throw stopped every
    // later one from ever being scored.
    private sealed class SendOutcome
    {
        public bool Rejected { get; set; }

        // The edit endpoint answers 403 for two different refusals a player can
        // act on, so the status and the body both have to survive the call.
        public int Status { get; set; }
        public string Reason { get; set; } = "";

        // An answer the caller expects and handles, logged at Debug only.
        public Func<int, string, bool>? Expected { get; init; }
    }

    // The panel ignores a report it already has, so one lost on the way there or
    // back is safe to send again.
    private async Task<bool> SendUntilTaken(string path, string body)
    {
        foreach (int wait in new[] { 0, 2, 5, 10 })
        {
            await Task.Delay(TimeSpan.FromSeconds(wait));

            var outcome = new SendOutcome();

            if (await SendText(HttpMethod.Post, path, body, outcome) != null)
            {
                return true;
            }

            if (outcome.Rejected)
            {
                return false;
            }
        }

        return false;
    }

    private async Task<string?> SendText(
        HttpMethod method,
        string path,
        string? body,
        SendOutcome? outcome = null
    )
    {
        byte[]? response = await Send(method, path, body, outcome);

        if (response == null)
        {
            return null;
        }

        try
        {
            return PracticeJson.Text(response);
        }
        catch (Exception error)
        {
            // A truncated or half-written gzip body throws out here rather than
            // inside Send, where every other failure is already turned into "no
            // answer". Callers read a null the same way; a throw escapes into
            // whichever discarded task made the call and is never seen again.
            _logger.LogError(error, "unreadable response body from {path}", path);
            return null;
        }
    }

    private async Task<byte[]?> Send(
        HttpMethod method,
        string path,
        string? body,
        SendOutcome? outcome = null
    )
    {
        if (!_config.IsConnected())
        {
            return null;
        }

        try
        {
            using var request = new HttpRequestMessage(method, Url(path));

            if (!string.IsNullOrEmpty(_config.ServerApiPassword))
            {
                request.Headers.TryAddWithoutValidation(
                    "x-server-api-password",
                    _config.ServerApiPassword
                );
            }

            if (body != null)
            {
                request.Content = new StringContent(body, Encoding.UTF8, "application/json");
            }

            using var timeout = new CancellationTokenSource(RequestTimeout);
            using HttpResponseMessage response = await HttpClientProvider.Client.SendAsync(
                request,
                timeout.Token
            );

            if (!response.IsSuccessStatusCode)
            {
                // The status alone says a request failed; the body says why.
                // "player is not in this match lineup" and "this server has no
                // live match" are both 400 and mean completely different things.
                string reason = "";

                try
                {
                    reason = await response.Content.ReadAsStringAsync();
                }
                catch
                {
                    // A failure we cannot read is still a failure worth logging.
                }

                _logger.Log(
                    outcome?.Expected?.Invoke((int)response.StatusCode, reason) == true
                        ? LogLevel.Debug
                        : LogLevel.Warning,
                    "{method} {path} returned {status}: {reason}",
                    method.Method,
                    path,
                    (int)response.StatusCode,
                    reason.Length > 500 ? reason.Substring(0, 500) : reason
                );

                if (outcome != null)
                {
                    int status = (int)response.StatusCode;

                    outcome.Status = status;
                    outcome.Reason = reason;

                    // A refusal is the panel saying this payload is wrong, and
                    // it will still be wrong next time -- so it is dropped
                    // rather than queued. 401 and 403 are NOT that: a rotated
                    // plugin key, or a pod that came up before the panel
                    // authorised it, refuses every request until the credential
                    // is right and then accepts them all. Treating those as
                    // refusals threw away a player's whole session of scored
                    // attempts, and took the already-queued ones with it.
                    outcome.Rejected =
                        status >= 400
                        && status < 500
                        && status != 401
                        && status != 403
                        && status != 408
                        && status != 429;
                }

                return null;
            }

            return await response.Content.ReadAsByteArrayAsync();
        }
        catch (Exception error)
        {
            _logger.LogError(error, "{method} {path} failed", method.Method, path);
            return null;
        }
    }

    // Every utility endpoint resolves the session from the server rather than from
    // anything the caller names, and it needs the server id to do it.
    private string Url(string path)
    {
        if (string.IsNullOrEmpty(_config.ServerId))
        {
            return $"{_config.UtilityUrl}{path}";
        }

        string separator = path.Contains('?') ? "&" : "?";

        return $"{_config.UtilityUrl}{path}{separator}server_id={Uri.EscapeDataString(_config.ServerId)}";
    }
}
