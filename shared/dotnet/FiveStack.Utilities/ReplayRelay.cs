using FiveStack.Entities;

namespace FiveStack.Utilities
{
    // The second CSTV instance broadcasts with no delay to a relay path only the
    // replay camera reads. With tv_delay1 0 a spectator on its own port would be
    // ghosting, so it takes no direct clients, and it stays off on a CS2 that
    // cannot say so.
    public sealed record ReplayRelay(bool Broadcast, string Url, string OriginAuth)
    {
        public const string Command = "css_replay_relay";
        public const string MaxClients = "tv_maxclients1";
        public const string Delay = "tv_delay1";
        public const string BroadcastUrl = "tv_broadcast_url1";
        public const string BroadcastOriginAuth = "tv_broadcast_origin_auth1";
        public const string BroadcastToggle = "tv_broadcast1";

        public static ReplayRelay For(MatchData match, string relayUrl)
        {
            return new ReplayRelay(
                match.options.use_playcast && match.options.replay_relay,
                $"{relayUrl}/{match.id}-replay",
                $"{match.id}:{match.password}"
            );
        }

        public IReadOnlyList<string> ConVars
        {
            get
            {
                if (!Broadcast)
                {
                    return [BroadcastToggle];
                }

                return [MaxClients, Delay, BroadcastUrl, BroadcastOriginAuth, BroadcastToggle];
            }
        }

        public string BroadcastCommand => $"{BroadcastToggle} {(Broadcast ? 1 : 0)}";

        public List<string> Missing(Func<string, bool> exists)
        {
            return ConVars.Where(name => !exists(name)).ToList();
        }

        public static string MissingWarning(IEnumerable<string> missing)
        {
            return $"Replay relay not started: this CS2 has no {string.Join(", ", missing)}";
        }

        public static bool? Toggle(string? arg)
        {
            switch (arg?.Trim())
            {
                case "1":
                    return true;
                case "0":
                    return false;
                default:
                    return null;
            }
        }
    }
}
