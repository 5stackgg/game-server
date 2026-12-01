using FiveStack.Enums;

namespace FiveStack.Utilities;

public static class PauseReasonUtility
{
    // Null for an api that keeps no reasons, and for a reason only a newer plugin knows.
    public static ePauseReason? Kept(string? reason)
    {
        return Enum.TryParse(reason, out ePauseReason kept)
            && Enum.IsDefined(kept)
            && kept.ToString() == reason
            && kept < 0
            ? kept
            : null;
    }
}
