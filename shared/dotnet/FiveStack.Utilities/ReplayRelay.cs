using System.Security.Cryptography;
using FiveStack.Entities;

namespace FiveStack.Utilities
{
    public readonly record struct ReplayRelayPlan(bool Lock, bool Start, bool Stop, string? Warning);

    // CSTV instance 1 broadcasts with no delay, so it always carries a secret tv_password1 and never starts without one.
    public static class ReplayRelay
    {
        public const string Command = "css_replay_relay";
        public const string Password = "tv_password1";
        public const string Delay = "tv_delay1";
        public const string BroadcastUrl = "tv_broadcast_url1";
        public const string BroadcastOriginAuth = "tv_broadcast_origin_auth1";
        public const string BroadcastToggle = "tv_broadcast1";
        public const string Enable = "tv_enable1";
        public const string NotWanted = "Replay relay off: this match has no replay camera";
        public const string StartCommand = BroadcastToggle + " 1";
        public const string StopCommand = BroadcastToggle + " 0";

        public static bool Wanted(MatchData? match)
        {
            return match != null && match.options.replay_relay;
        }

        public static string Url(string relayUrl, Guid matchId)
        {
            return $"{relayUrl}/{matchId}-replay";
        }

        public static string OriginAuth(MatchData match)
        {
            return $"{match.id}:{match.password}";
        }

        public static ReplayRelayPlan Plan(bool wanted, string? relayUrl, Func<string, bool> exists)
        {
            string[] required = wanted
                ? new[] { Password, Delay, BroadcastUrl, BroadcastOriginAuth, BroadcastToggle }
                : new[] { Password };
            List<string> missing = required.Where(name => !exists(name)).ToList();
            bool noRelay = wanted && string.IsNullOrWhiteSpace(relayUrl);
            bool start = wanted && missing.Count == 0 && !noRelay;

            string? warning = null;

            if (missing.Count > 0)
            {
                warning = $"Replay relay off: this CS2 has no {string.Join(", ", missing)}";
            }
            else if (noRelay)
            {
                warning = "Replay relay off: there is no relay URL";
            }

            return new ReplayRelayPlan(
                exists(Password),
                start,
                !start && exists(BroadcastToggle),
                warning
            );
        }

        public static bool? On(string? value)
        {
            switch (value?.Trim().ToLowerInvariant())
            {
                case "1":
                case "true":
                    return true;
                case "0":
                case "false":
                    return false;
                default:
                    return null;
            }
        }

        // CS2 starts a CSTV instance only when a map loads, so tv_enable1 set later by a cfg leaves instance 1 down until the next map.
        public static string? InstanceOff(bool? enabled)
        {
            return enabled == false
                ? $"Replay relay will not start: {Enable} is 0, so CSTV instance 1 is not running. The server needs -addhltv1 +{Enable} 1 at launch"
                : null;
        }

        public static string NewPassword(string? matchPassword, Func<string>? generate = null)
        {
            generate ??= () => RandomNumberGenerator.GetHexString(32, lowercase: true);

            string password = generate();

            while (password == matchPassword)
            {
                password = generate();
            }

            return password;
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
