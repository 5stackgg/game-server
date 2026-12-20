using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using FiveStack.Entities;
using FiveStack.Utilities;
using Microsoft.Extensions.Logging;
using SwiftlyS2.Shared;
using SwiftlyS2.Shared.Players;

namespace FiveStack;

public record PresignedUrlResponse
{
    [JsonPropertyName("presignedUrl")]
    public string? PresignedUrl { get; init; }
}

public class GameDemos
{
    private readonly ISwiftlyCore _core;
    private readonly GameServer _gameServer;
    private readonly MatchService _matchService;
    private readonly EnvironmentService _environmentService;
    private readonly ILogger<GameDemos> _logger;
    private string _rootDir = "/opt";

    private static readonly TimeSpan VoiceKept = TimeSpan.FromDays(7);
    private readonly TimeSpan _voiceUploadWait = TimeSpan.FromSeconds(60);

    // Without its extension. Null while this process has no demo recording.
    public string? Recording { get; private set; }

    public GameDemos(
        ISwiftlyCore core,
        ILogger<GameDemos> logger,
        GameServer gameServer,
        MatchService matchService,
        EnvironmentService environmentService
    )
    {
        _core = core;
        _logger = logger;
        _gameServer = gameServer;
        _matchService = matchService;
        _environmentService = environmentService;

        if (
            !Directory.Exists(_rootDir)
            || new DirectoryInfo(_rootDir).Attributes.HasFlag(FileAttributes.ReadOnly)
        )
        {
            _rootDir = _core.GameDirectory;
        }
    }

    public void Start()
    {
        MatchData? match = _matchService.GetCurrentMatch()?.GetMatchData();

        if (match == null)
        {
            return;
        }

        string lockFilePath = GetLockFilePath(match.id);
        if (File.Exists(lockFilePath))
        {
            _logger.LogInformation("Demo is already recording");
            return;
        }

        File.Create(lockFilePath).Dispose();

        _gameServer.MessageEach(MessageType.Alert, localizer => localizer["demos.recording"]);

        Directory.CreateDirectory(GetMatchDemoPath());

        // The node connector removes an empty demo folder untouched for an hour, and
        // tv_record writes nothing into a folder that has gone.
        try
        {
            Directory.SetLastWriteTimeUtc(GetMatchDemoPath(), DateTime.UtcNow);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, $"Unable to mark {GetMatchDemoPath()} as changed now");
        }

        string demoPath =
            $"{GetMatchDemoPath()}/{MatchUtility.GetSafeMatchPrefix(match)}_{DateTime.Now.ToString("yyyyMMdd-HHmm")}-{_core.Engine.GlobalVars.MapName}";
        _logger.LogInformation($"Recording demo to {demoPath}");

        _gameServer.SendCommands([$"tv_record {demoPath}"]);
        Recording = demoPath;
    }

    // CS2 ends the recording with the map.
    public Task MapLoaded()
    {
        Recording = null;

        return Task.Run(DeleteOldVoice);
    }

    // What nothing took for a week goes, as on our own nodes. An open file is
    // locked, and stays.
    private void DeleteOldVoice()
    {
        DirectoryInfo demos = new($"{_rootDir}/demos");

        if (!demos.Exists)
        {
            return;
        }

        FileInfo[] files = demos.GetFiles(
            $"*{VoiceFile.Extension}",
            new EnumerationOptions { RecurseSubdirectories = true }
        );

        foreach (FileInfo file in files)
        {
            if (DateTime.UtcNow - file.LastWriteTimeUtc <= VoiceKept)
            {
                continue;
            }

            try
            {
                using FileStream closed = file.Open(
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.None
                );
                file.Delete();
                _logger.LogWarning("Deleted a voice file nothing took for a week: {File}", file);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "A voice file nothing took for a week stays: {File}", file);
            }
        }
    }

    public void Stop()
    {
        MatchData? match = _matchService.GetCurrentMatch()?.GetMatchData();

        if (match == null)
        {
            return;
        }

        string demoPath = GetMatchDemoPath();
        int demoCount = Directory.Exists(demoPath) ? Directory.GetFiles(demoPath, "*").Length : 0;

        File.Delete(GetLockFilePath(match.id));
        Recording = null;
        _core.Scheduler.NextTick(() =>
        {
            _logger.LogInformation(
                $"Stopping demo recording (match {match.id}): {demoCount} file(s) in {demoPath}"
            );
            _gameServer.SendCommands(["tv_stoprecord"]);
        });
    }

    public void StopTV()
    {
        _logger.LogInformation("Stopping TV broadcast");
        _gameServer.SendCommands(["tv_broadcast 0"]);
        _core.Scheduler.NextTick(() =>
        {
            _gameServer.SendCommands(["tv_stop"]);
        });
    }

    public async Task UploadDemos(Task voiceWritten)
    {
        string demoPath = GetMatchDemoPath();
        _logger.LogInformation($"Uploading demos from {demoPath}");

        if (!Directory.Exists(demoPath))
        {
            _logger.LogCritical($"Demo directory does not exist: {demoPath}");
            return;
        }

        string[] files = Directory.GetFiles(demoPath, "*");

        if (files.Length == 0)
        {
            _logger.LogWarning($"No demo files found in {demoPath}");
            return;
        }

        _logger.LogInformation($"Found {files.Length} demo file(s) in {demoPath}");

        foreach (string file in files.Where(file => !IsVoice(file)))
        {
            await Upload(file);
        }
        _logger.LogInformation("Uploaded all demos");

        // The map waits for its demo, never longer than this for its voice.
        await Task.WhenAny(
            UploadVoice(files.Where(IsVoice), voiceWritten),
            Task.Delay(_voiceUploadWait)
        );
    }

    // All at once, as this match may be gone from here after the wait.
    private async Task UploadVoice(IEnumerable<string> files, Task written)
    {
        await written;
        await Task.WhenAll(files.Select(Upload));
    }

    private static bool IsVoice(string file)
    {
        return file.EndsWith(VoiceFile.Extension);
    }

    // The api has the file already, or will never take it.
    private static bool IsSettled(HttpStatusCode answer)
    {
        return answer is HttpStatusCode.NotAcceptable or HttpStatusCode.Gone;
    }

    private async Task Upload(string file)
    {
        long size = new FileInfo(file).Length;
        _logger.LogInformation($"Uploading {file} ({size} bytes)");
        await UploadDemo(file);
    }

    public async Task UploadDemo(string filePath)
    {
        try
        {
            if (_environmentService.IsOfflineMode())
            {
                return;
            }

            MatchData? match = _matchService.GetCurrentMatch()?.GetMatchData();

            string? serverId = _environmentService.GetServerId();
            string? apiPassword = _environmentService.GetServerApiPassword();

            if (serverId == null || apiPassword == null || match == null)
            {
                return;
            }

            string demoName = Path.GetFileName(filePath);

            string? presignedUrl = await GetPresignedUrl(filePath);
            if (string.IsNullOrEmpty(presignedUrl))
            {
                _logger.LogCritical(
                    $"Failed to get presigned URL (match {match.id} map {match.current_match_map_id} demo {demoName})"
                );
                return;
            }

            // dedicated client: the S3 PUT needs an unbounded timeout
            using var httpClient = new HttpClient();
            httpClient.Timeout = System.Threading.Timeout.InfiniteTimeSpan;

            var fileInfo = new FileInfo(filePath);
            using (var fileStream = File.OpenRead(filePath))
            {
                var request = new HttpRequestMessage(HttpMethod.Put, presignedUrl);
                request.Content = new StreamContent(fileStream);
                request.Content.Headers.ContentType = new MediaTypeHeaderValue(
                    "application/octet-stream"
                );
                request.Content.Headers.ContentLength = fileInfo.Length;

                _logger.LogInformation(
                    $"PUT demo {demoName} ({fileInfo.Length} bytes) for match {match.id}"
                );

                var response = await httpClient.SendAsync(request);

                _logger.LogInformation(
                    $"demo PUT response {(int)response.StatusCode} {response.StatusCode} (match {match.id} demo {demoName})"
                );

                if (response.IsSuccessStatusCode)
                {
                    _logger.LogInformation($"demo uploaded (match {match.id} demo {demoName})");

                    var notifyEndpoint =
                        $"{_environmentService.GetDemosUrl()}/demos/{match.id}/uploaded";
                    var notifyRequest = new
                    {
                        demo = demoName,
                        mapId = match.current_match_map_id,
                        size = fileInfo.Length,
                    };

                    var notifyHttpRequest = new HttpRequestMessage(HttpMethod.Post, notifyEndpoint)
                    {
                        Content = JsonContent.Create(notifyRequest),
                    };
                    notifyHttpRequest.Headers.Authorization = new AuthenticationHeaderValue(
                        "Bearer",
                        apiPassword
                    );
                    var notifyResponse = await HttpClientProvider.Client.SendAsync(
                        notifyHttpRequest
                    );

                    _logger.LogInformation(
                        $"demo uploaded notify response {(int)notifyResponse.StatusCode} {notifyResponse.StatusCode} (match {match.id} demo {demoName})"
                    );

                    if (
                        notifyResponse.IsSuccessStatusCode
                        || (IsVoice(filePath) && IsSettled(notifyResponse.StatusCode))
                    )
                    {
                        File.Delete(filePath);
                    }
                    else
                    {
                        _logger.LogCritical(
                            $"Failed to notify about demo upload: {notifyResponse.StatusCode}"
                        );
                    }
                }
                else
                {
                    _logger.LogCritical($"unable to upload demo {response.StatusCode}");
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogCritical(ex, "An error occurred during file upload");
        }
    }

    private async Task<string?> GetPresignedUrl(string filePath)
    {
        MatchData? match = _matchService.GetCurrentMatch()?.GetMatchData();

        if (match == null)
        {
            return null;
        }

        string? apiPassword = _environmentService.GetServerApiPassword();
        if (apiPassword == null)
        {
            return null;
        }

        string endpoint = $"{_environmentService.GetDemosUrl()}/demos/{match.id}/pre-signed";

        var requestBody = new
        {
            demo = Path.GetFileName(filePath),
            mapId = _matchService.GetCurrentMatch()?.GetMatchData()?.current_match_map_id,
        };

        var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = JsonContent.Create(requestBody),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiPassword);

        var response = await HttpClientProvider.Client.SendAsync(request);

        _logger.LogInformation(
            $"presigned url response {(int)response.StatusCode} {response.StatusCode} (match {match.id} map {match.current_match_map_id} demo {Path.GetFileName(filePath)})"
        );

        switch (response.StatusCode)
        {
            case HttpStatusCode.Conflict:
                _logger.LogInformation("match map is not finished");
                break;
            case HttpStatusCode.NotAcceptable:
                _logger.LogInformation("demo is already uploaded");
                File.Delete(filePath);
                break;
            case HttpStatusCode.Gone:
                _logger.LogInformation("match map not found");
                File.Delete(filePath);
                break;
        }

        if (!response.IsSuccessStatusCode)
        {
            _logger.LogCritical($"unable to get presigned url: {response.StatusCode}");
            return null;
        }

        var responseContent = await response.Content.ReadFromJsonAsync<PresignedUrlResponse>();

        return responseContent?.PresignedUrl;
    }

    private string GetMatchDemoPath()
    {
        MatchData? match = _matchService.GetCurrentMatch()?.GetMatchData();
        if (match == null || match.current_match_map_id == null)
        {
            return $"{_rootDir}/demos";
        }

        return $"{_rootDir}/demos/{match.id}/{match.current_match_map_id}";
    }

    private string GetLockFilePath(Guid matchId)
    {
        return $"{_rootDir}/.recording-demo-{matchId}";
    }
}
