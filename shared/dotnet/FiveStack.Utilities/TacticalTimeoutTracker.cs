namespace FiveStack.Utilities
{
    public readonly record struct TacticalTimeoutChange(bool Terrorist, bool Started);

    // CS2 fires no event when a tactical timeout starts or ends, and only runs
    // one in freeze time: one called mid-round waits for the next freeze time.
    public class TacticalTimeoutTracker
    {
        public const float WatchSeconds = 0.5f;

        private bool? _terrorist;

        public bool Running => _terrorist != null;

        public TacticalTimeoutChange? Observe(
            bool terroristActive,
            bool ctActive,
            bool freezePeriod
        )
        {
            if (_terrorist is bool terrorist)
            {
                if (terrorist ? terroristActive : ctActive)
                {
                    return null;
                }

                _terrorist = null;
                return new TacticalTimeoutChange(terrorist, false);
            }

            if (!freezePeriod || terroristActive == ctActive)
            {
                return null;
            }

            _terrorist = terroristActive;
            return new TacticalTimeoutChange(terroristActive, true);
        }

        public TacticalTimeoutChange? End()
        {
            if (_terrorist == null)
            {
                return null;
            }

            bool terrorist = _terrorist.Value;
            _terrorist = null;
            return new TacticalTimeoutChange(terrorist, false);
        }

        public void Forget()
        {
            _terrorist = null;
        }

        public bool KeepWatching(bool freezePeriod)
        {
            return freezePeriod || Running;
        }

        public static int Lineup(bool lineup1Terrorist, bool terroristCalled)
        {
            return lineup1Terrorist == terroristCalled ? 1 : 2;
        }
    }
}
