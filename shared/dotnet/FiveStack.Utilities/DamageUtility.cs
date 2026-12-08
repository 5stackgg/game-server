namespace FiveStack.Utilities
{
    public static class DamageUtility
    {
        // dmg_health leaves out the fraction CS2 carries to the next hit, so a hit
        // can take one point more; only the health left decides that point.
        public static int HealthTaken(int reported, int healthBefore, int healthAfter)
        {
            if (healthBefore - healthAfter == reported + 1)
            {
                return reported + 1;
            }

            return Math.Min(reported, healthBefore);
        }

        public static string HitGroupToString(int hitGroup)
        {
            switch (hitGroup)
            {
                case 0:
                    return "Body";
                case 1:
                    return "Head";
                case 2:
                    return "Chest";
                case 3:
                    return "Stomach";
                case 4:
                    return "Left Arm";
                case 5:
                    return "Right Arm";
                case 6:
                    return "Left Leg";
                case 7:
                    return "Right Leg";
                case 10:
                    return "Gear";
                default:
                    return "Unknown";
            }
        }
    }
}
