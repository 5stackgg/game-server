using FiveStack.Entities;

namespace FiveStack.Utilities;

public static class MapLoadUtility
{
    // A workshop id only says where to fetch a map the install does not ship;
    // when the client has its own copy, that is the one a match plays. A map
    // named after its workshop id is workshop-only: SwiftlyS2's IsMapValid
    // passes any downloaded id, and changelevel cannot load one.
    public static bool LoadsFromWorkshop(Map map, Func<string, bool> isMapValid)
    {
        return !string.IsNullOrEmpty(map.workshop_map_id)
            && (PracticeMapChangeUtility.IsWorkshopId(map.name) || !isMapValid(map.name));
    }

    public static string ChangeCommand(Map map, Func<string, bool> isMapValid)
    {
        return LoadsFromWorkshop(map, isMapValid)
            ? $"host_workshop_map {map.workshop_map_id}"
            : $"changelevel \"{map.name}\"";
    }

    // The change a load is: the map and the mode it loads in. Not the command,
    // which turns from host_workshop_map to changelevel once the download lands.
    public static string ChangeKey(Map map, IEnumerable<string> gameModeCommands)
    {
        string identity = string.IsNullOrEmpty(map.workshop_map_id)
            ? map.name.ToLowerInvariant()
            : map.workshop_map_id;

        return string.Join("; ", [identity, .. gameModeCommands]);
    }

    public static bool IsLoaded(
        Map map,
        string currentMapName,
        string currentWorkshopId,
        Func<string, bool> isMapValid
    )
    {
        if (LoadsFromWorkshop(map, isMapValid))
        {
            return map.workshop_map_id == currentWorkshopId;
        }

        return string.Equals(currentMapName, map.name, StringComparison.OrdinalIgnoreCase);
    }
}
