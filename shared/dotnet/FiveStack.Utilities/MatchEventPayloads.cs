using System.Globalization;
using FiveStack.Enums;

namespace FiveStack.Utilities
{
    public static class MatchEventPayloads
    {
        // An api that predates the marker never reads it, and one that does sets
        // the replay's rounds aside on the Warmup and leaves the marked reset alone,
        // so a reset that lands after the replay's first round can't undo it.
        public const string ReplayKey = "replay";

        public static Dictionary<string, object> RestoreRound(
            int round,
            Guid mapId,
            bool replay = false
        )
        {
            var data = new Dictionary<string, object>
            {
                { "round", round },
                { "match_map_id", mapId },
            };

            if (replay)
            {
                data[ReplayKey] = true;
            }

            return data;
        }

        public static Dictionary<string, object> RoundLive(
            DateTime time,
            Guid mapId,
            int round,
            int tick
        )
        {
            return new Dictionary<string, object>
            {
                { "time", time },
                { "match_map_id", mapId },
                { "round", round },
                { "tick", tick },
            };
        }

        // The next round goes live no sooner than the round restart delay and the freeze
        // time after a round ends, so the api knows how long a replay after it may run.
        public static Dictionary<string, object> RoundEnd(
            DateTime time,
            Guid mapId,
            int round,
            int tick,
            double? restartDelaySeconds,
            double? freezeSeconds
        )
        {
            var data = new Dictionary<string, object>
            {
                { "time", time },
                { "match_map_id", mapId },
                { "round", round },
                { "tick", tick },
            };

            if (restartDelaySeconds >= 0 && freezeSeconds >= 0)
            {
                double seconds = restartDelaySeconds.Value + freezeSeconds.Value;
                data["next_live_ms"] = (int)Math.Round(seconds * 1000);
            }

            return data;
        }

        public static double? Seconds(string? value)
        {
            return double.TryParse(
                    value,
                    NumberStyles.Float,
                    CultureInfo.InvariantCulture,
                    out double parsed
                )
                && double.IsFinite(parsed)
                && parsed >= 0
                ? parsed
                : null;
        }

        public static Dictionary<string, object> TimeoutStarted(
            DateTime time,
            Guid mapId,
            int round,
            int lineup,
            int seconds
        )
        {
            return TimeoutPayload(time, mapId, round, lineup, "start", seconds);
        }

        public static Dictionary<string, object> TimeoutEnded(
            DateTime time,
            Guid mapId,
            int round,
            int lineup
        )
        {
            return TimeoutPayload(time, mapId, round, lineup, "end", null);
        }

        private static Dictionary<string, object> TimeoutPayload(
            DateTime time,
            Guid mapId,
            int round,
            int lineup,
            string state,
            int? seconds
        )
        {
            return new Dictionary<string, object>
            {
                { "time", time },
                { "match_map_id", mapId },
                { "round", round },
                { "lineup", lineup },
                { "state", state },
                { "seconds", seconds! },
            };
        }

        public static Dictionary<string, object> MapStatus(
            eMapStatus status,
            Guid? winningLineupId,
            DateTime time,
            Guid? mapId,
            bool replay = false,
            ePauseReason? pauseReason = null,
            bool takenOver = false
        )
        {
            var data = new Dictionary<string, object>
            {
                { "status", status.ToString() },
                { "winning_lineup_id", winningLineupId?.ToString() ?? "" },
                { "time", time },
            };

            if (mapId != null)
            {
                data["match_map_id"] = mapId.Value.ToString();
            }

            if (replay && status == eMapStatus.Warmup)
            {
                data[ReplayKey] = true;
            }

            if (pauseReason != null && status == eMapStatus.Paused)
            {
                data["pause_reason"] = pauseReason.Value.ToString();
            }

            if (takenOver && status == eMapStatus.Paused)
            {
                data["pause_taken_over"] = true;
            }

            return data;
        }
    }
}
