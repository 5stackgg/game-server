namespace FiveStack.Utilities;

public enum eRehearsalStep
{
    Joining,
    Settling,
    Flying,
    Reading,
    Ready,
    GaveUp,
}

public enum eRehearsalAct
{
    Wait,
    Place,
    Throw,
    Read,
    GiveUp,
}

// When each part of finding out who a flash blinds happens. A round starting
// puts everybody back to their spawn and takes the grenade out of the air, so
// it goes back to waiting for the bots and does it again.
public class FlashRehearsal
{
    // The pod waits fifteen seconds for a lineup to be staged, and the thrower
    // still has to be stood on their spot after this.
    public const float MostSeconds = 9f;

    private static readonly int MostTicks = RenderDirectorUtility.Ticks(MostSeconds);
    private static readonly int JoinTicks = RenderDirectorUtility.Ticks(3f);
    private static readonly int SettleTicks = RenderDirectorUtility.Ticks(0.4f);
    private static readonly int FlightTicks = RenderDirectorUtility.Ticks(5f);
    private static readonly int ReadTicks = RenderDirectorUtility.Ticks(0.15f);

    // From a round starting until everybody in it is on their feet.
    public static readonly int RoundTicks = RenderDirectorUtility.Ticks(0.4f);

    private readonly int _wanted;
    private int _tick;
    private int _spent;
    private int _roundWait;

    public eRehearsalStep Step { get; private set; } = eRehearsalStep.Joining;
    public int Rounds { get; private set; }
    public string Why { get; private set; } = "";

    public FlashRehearsal(int wanted)
    {
        _wanted = wanted;
    }

    // What the engine is told to keep. Once the extras are kicked it follows the
    // bots: a kick can lower it too, and the engine then kicks those who stay.
    public int Quota(int here)
    {
        return Step == eRehearsalStep.Ready ? here : _wanted;
    }

    public bool Over => Step is eRehearsalStep.Ready or eRehearsalStep.GaveUp;

    public eRehearsalAct Next(int alive)
    {
        if (Over)
        {
            return eRehearsalAct.Wait;
        }

        _tick++;
        _spent++;

        if (_spent >= MostTicks)
        {
            return GiveUp($"no answer in {MostSeconds:0}s, {Rounds} round(s) started meanwhile");
        }

        if (_roundWait > 0)
        {
            _roundWait--;
            _tick = 0;
            return eRehearsalAct.Wait;
        }

        switch (Step)
        {
            case eRehearsalStep.Joining:
                if (alive < _wanted && _tick < JoinTicks)
                {
                    return eRehearsalAct.Wait;
                }

                if (alive == 0)
                {
                    return GiveUp("no bot joined");
                }

                Enter(eRehearsalStep.Settling);
                return eRehearsalAct.Place;
            case eRehearsalStep.Settling:
                if (_tick < SettleTicks)
                {
                    return eRehearsalAct.Wait;
                }

                Enter(eRehearsalStep.Flying);
                return eRehearsalAct.Throw;
            case eRehearsalStep.Flying:
                return _tick < FlightTicks ? eRehearsalAct.Wait : GiveUp("the trial throw never burst");
            default:
                if (_tick < ReadTicks)
                {
                    return eRehearsalAct.Wait;
                }

                Enter(eRehearsalStep.Ready);
                return eRehearsalAct.Read;
        }
    }

    public void Burst()
    {
        if (Step == eRehearsalStep.Flying)
        {
            Enter(eRehearsalStep.Reading);
        }
    }

    public void RoundStarted()
    {
        Rounds++;

        if (Over)
        {
            return;
        }

        Enter(eRehearsalStep.Joining);
        _roundWait = RoundTicks;
    }

    public eRehearsalAct GiveUp(string why)
    {
        Why = why;
        Enter(eRehearsalStep.GaveUp);

        return eRehearsalAct.GiveUp;
    }

    private void Enter(eRehearsalStep step)
    {
        Step = step;
        _tick = 0;
    }
}
