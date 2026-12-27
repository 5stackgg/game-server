namespace FiveStack.Utilities
{
    // CS2 holds a TV's whole delay in memory and writes it out at once when its recording stops: over 1 GB at 115s,
    // enough to run a match pod out of memory. CSTV instance 1 has no delay, so the demo is recorded there.
    // Lowering tv_delay first is no way out: CS2 skips what it held, and the demo has a hole.
    public static class DemoRecording
    {
        public const string LaunchFlag = "-addhltv1";
        public const float CheckAfterSeconds = 5.0f;

        // A plain tv_stoprecord leaves instance 1 recording. It can also hold the server for over a second, so it goes
        // last: the demo on instance 1 would stay open that long after its map is marked over.
        public static readonly string[] StopCommands =
        {
            "tv_stoprecord -instance 1",
            "tv_stoprecord",
        };

        public static string RecordCommand(string path, bool undelayed)
        {
            return undelayed ? $"tv_record {path} -instance 1" : $"tv_record {path}";
        }

        // tv_enable1 is 1 in the match configs even on a server started without instance 1.
        public static bool HasUndelayedTv(string commandLine)
        {
            return commandLine.Split('\0').Contains(LaunchFlag);
        }

        public static bool HasUndelayedTv()
        {
            try
            {
                return HasUndelayedTv(File.ReadAllText("/proc/self/cmdline"));
            }
            catch (Exception)
            {
                return false;
            }
        }
    }
}
