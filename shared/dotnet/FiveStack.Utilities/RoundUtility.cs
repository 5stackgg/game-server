namespace FiveStack.Utilities
{
    public static class RoundUtility
    {
        // The game counts a round as played the moment it ends, while players can
        // still die, throw and defuse until the next one starts.
        public static int Played(int totalRoundsPlayed, bool roundOver)
        {
            return Math.Max(1, roundOver ? totalRoundsPlayed : totalRoundsPlayed + 1);
        }
    }
}
