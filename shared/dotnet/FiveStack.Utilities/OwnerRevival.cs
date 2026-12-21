namespace FiveStack.Utilities;

public enum eOwnerRevival
{
    Wait,
    Respawn,
    GiveUp,
}

// When to respawn the dead bot that owns the grenades, and when to stop.
// Asking twice for the same respawn restarts it, so the asks are spread out.
public class OwnerRevival
{
    public const int EveryTicks = 16;
    public const int Tries = 10;

    private int _tries;
    private int _askedTick;

    public eOwnerRevival Next(int tick)
    {
        if (_tries > 0 && tick - _askedTick < EveryTicks)
        {
            return eOwnerRevival.Wait;
        }

        if (_tries >= Tries)
        {
            return eOwnerRevival.GiveUp;
        }

        _tries++;
        _askedTick = tick;
        return eOwnerRevival.Respawn;
    }

    public void Alive()
    {
        _tries = 0;
    }
}
