using System.Text.RegularExpressions;
using FiveStack.Entities;

namespace FiveStack.Utilities
{
    // The round timers an organizer can set on a match, and change while it is live.
    public static class RoundTimers
    {
        private static readonly (
            string Cvar,
            Func<MatchOptions, int?> Option,
            Func<MatchOptions, int> Shipped
        )[] Timers =
        [
            ("mp_round_restart_delay", options => options.round_restart_delay, _ => 7),
            ("mp_freezetime", options => options.freeze_time, ShippedFreezeTime),
        ];

        // What the shipped type cfgs set, for an admin's cfg that replaced one and leaves it out.
        private static int ShippedFreezeTime(MatchOptions options)
        {
            return options.type switch
            {
                "Wingman" or "Duel" => 10,
                "Rush" => 11,
                _ => 20,
            };
        }

        public static string[] Commands(MatchOptions options)
        {
            return Timers
                .Where(timer => timer.Option(options).HasValue)
                .Select(timer => $"{timer.Cvar} {timer.Option(options)!.Value}")
                .ToArray();
        }

        // A timer that was cleared goes back to what the cfgs set, the last one exec'd winning.
        public static string[] Changes(
            MatchOptions before,
            MatchOptions after,
            Func<IEnumerable<string>> cfgs
        )
        {
            List<string> commands = [];

            foreach (var timer in Timers)
            {
                int? value = timer.Option(after);
                if (value == timer.Option(before))
                {
                    continue;
                }

                string wanted =
                    value?.ToString()
                    ?? CfgValue(timer.Cvar, cfgs())
                    ?? timer.Shipped(after).ToString();
                commands.Add($"{timer.Cvar} {wanted}");
            }

            return commands.ToArray();
        }

        private static string? CfgValue(string cvar, IEnumerable<string> cfgs)
        {
            return cfgs
                .SelectMany(cfg =>
                    Regex.Matches(
                        cfg,
                        $@"(?<=^(?:(?!//)[^\n])*)(?<!\w){Regex.Escape(cvar)}\s+""?(\d*\.?\d+)",
                        RegexOptions.Multiline
                    )
                )
                .LastOrDefault()
                ?.Groups[1]
                .Value;
        }
    }
}
