// Who may join a CS:GO or CS:S community server, and who may do what on it, as
// the 5Stack panel has it. The panel sends the list over RCON and compares its
// version with every ping, so nothing here is set by hand. Admins written in
// the server's own files keep what they have. Bans are made on the panel.

#include <sourcemod>

#pragma semicolon 1
#pragma newdecls required

#define VERSION "1.1.0"

// A player is the two halves of STEAM_x:y:z, y and then z in base 36.
#define MAX_ID 16
#define MAX_ENTRY 32
#define MAX_VERSION 32
#define MAX_MESSAGE 192

// How long Steam may take to vouch for a player.
#define VALIDATE_SECONDS 30.0

// How long a seat waits for its player after a map change.
#define RETURN_SECONDS 180.0

// A listed player: the level, the immunity, and whether they have priority.
#define LEVEL(%1) ((%1) & 0xFF)
#define IMMUNITY(%1) (((%1) >> 8) & 0xFF)
#define PRIORITY (1 << 16)

#define FULL_MESSAGE "Server full. Reserved seats are for Supporters."

public Plugin myinfo =
{
	name = "5Stack Access",
	author = "5Stack.gg",
	description = "Who may join and moderate, from the 5Stack panel",
	version = VERSION,
	url = "https://5stack.gg"
};

// The list in force, and the one being received.
StringMap g_List;
StringMap g_Staged;
char g_Version[MAX_VERSION] = "none";
char g_StagedVersion[MAX_VERSION];
char g_Message[MAX_MESSAGE];
char g_StagedMessage[MAX_MESSAGE];
bool g_Restricted;
// The seats everyone shares when some are reserved on top of them, else 0.
int g_OpenSeats;
// The user ID of who has a seat. A map change keeps the ID, and so the seat.
int g_Seated[MAXPLAYERS + 1];
float g_ReturnBy;

// What a level may do, each on top of the one before. Never bans, cvars, RCON,
// the server password or root.
static const int LEVEL_FLAGS[] =
{
	0,
	ADMFLAG_GENERIC | ADMFLAG_KICK | ADMFLAG_SLAY | ADMFLAG_CHAT,
	ADMFLAG_CHANGEMAP | ADMFLAG_VOTE,
	ADMFLAG_CONFIG | ADMFLAG_CHEATS | ADMFLAG_CUSTOM1 | ADMFLAG_CUSTOM2 | ADMFLAG_CUSTOM3
		| ADMFLAG_CUSTOM4 | ADMFLAG_CUSTOM5 | ADMFLAG_CUSTOM6
};

// Surf's zone and record commands ask for RCON rights, which nobody gets here:
// the highest level edits zones without them.
static const char SURF_COMMANDS[][] =
{
	"sm_zones", "sm_addzone", "sm_mapzones", "sm_delzone", "sm_deletezone", "sm_deleteallzones",
	"sm_modifier", "sm_addspawn", "sm_delspawn", "sm_zoneedit", "sm_editzone", "sm_modifyzone",
	"sm_hookzone", "sm_tptozone", "sm_settier", "sm_setmaptier", "sm_dumpzones", "sm_editmi",
	"sm_recalcmap", "sm_maptimer_checkpoints", "sm_delete", "sm_deleterecord", "sm_deleterecords",
	"sm_deleteall", "sm_deletereplay", "shavit_admin"
};

public APLRes AskPluginLoad2(Handle myself, bool late, char[] error, int err_max)
{
	g_List = new StringMap();
	g_Staged = new StringMap();
	return APLRes_Success;
}

public void OnPluginStart()
{
	RegServerCmd("fivestack_access_status", Command_Status, "The list this server has");
	RegServerCmd("fivestack_access_begin", Command_Begin, "Starts a new list from the panel");
	RegServerCmd("fivestack_access_add", Command_Add, "Adds players to the new list");
	RegServerCmd("fivestack_access_remove", Command_Remove, "Takes players off the new list");
	RegServerCmd("fivestack_access_message", Command_Message, "What a refused player reads");
	RegServerCmd("fivestack_access_commit", Command_Commit, "Puts the new list in force");

	// Left by setup-csgo.sh on a restricted server: closed until a list is in force.
	char marker[PLATFORM_MAX_PATH];
	BuildPath(Path_SM, marker, sizeof(marker), "data/5stack-restricted");
	if (FileExists(marker))
	{
		g_Restricted = true;
		g_Message = "This server is still loading who may join. Try again in a minute.";
	}

	// Not fired by a map change, unlike OnClientDisconnect.
	HookEvent("player_disconnect", Event_PlayerDisconnect, EventHookMode_Pre);

	RequestFrame(AddSurfOverrides);
}

public void OnMapStart()
{
	g_ReturnBy = GetEngineTime() + RETURN_SECONDS;
}

public Action Event_PlayerDisconnect(Event event, const char[] name, bool dontBroadcast)
{
	int userid = event.GetInt("userid");
	for (int client = 1; client <= MaxClients; client++)
	{
		if (g_Seated[client] == userid)
		{
			g_Seated[client] = 0;
		}
	}
	return Plugin_Continue;
}

public Action Command_Status(int args)
{
	PrintToServer("fivestack_access %s %s", VERSION, g_Version);
	return Plugin_Handled;
}

// The new list starts as a copy of the one in force when the panel sends only
// what changed since.
public Action Command_Begin(int args)
{
	char base[MAX_VERSION];
	GetCmdArg(1, g_StagedVersion, sizeof(g_StagedVersion));
	GetCmdArg(2, base, sizeof(base));

	delete g_Staged;
	g_Staged = !StrEqual(base, "none") && StrEqual(base, g_Version) ? g_List.Clone() : new StringMap();
	g_StagedMessage[0] = '\0';
	return Plugin_Handled;
}

public Action Command_Add(int args)
{
	if (!IsForStaged())
	{
		return Plugin_Handled;
	}

	char entry[MAX_ENTRY];
	char parts[4][MAX_ID];
	for (int i = 2; i <= args; i++)
	{
		GetCmdArg(i, entry, sizeof(entry));
		int count = ExplodeString(entry, "-", parts, sizeof(parts), sizeof(parts[]));
		int level = count > 1 ? StringToInt(parts[1]) : 0;
		int immunity = count > 2 ? StringToInt(parts[2]) : 0;
		if (parts[0][0] != '\0' && level >= 0 && level < sizeof(LEVEL_FLAGS))
		{
			bool priority = count > 3 && StringToInt(parts[3]) != 0;
			g_Staged.SetValue(parts[0], level | ((immunity & 0xFF) << 8) | (priority ? PRIORITY : 0));
		}
	}
	return Plugin_Handled;
}

public Action Command_Remove(int args)
{
	if (!IsForStaged())
	{
		return Plugin_Handled;
	}

	char id[MAX_ID];
	for (int i = 2; i <= args; i++)
	{
		GetCmdArg(i, id, sizeof(id));
		g_Staged.Remove(id);
	}
	return Plugin_Handled;
}

public Action Command_Message(int args)
{
	if (IsForStaged())
	{
		GetCmdArg(2, g_StagedMessage, sizeof(g_StagedMessage));
	}
	return Plugin_Handled;
}

public Action Command_Commit(int args)
{
	char restricted[4], count[12], reserved[4], open[4];
	GetCmdArg(2, restricted, sizeof(restricted));
	GetCmdArg(3, count, sizeof(count));
	GetCmdArg(4, reserved, sizeof(reserved));
	GetCmdArg(5, open, sizeof(open));

	if (!IsForStaged() || args < 3 || g_Staged.Size != StringToInt(count))
	{
		PrintToServer("fivestack_access bad %d", g_Staged.Size);
		return Plugin_Handled;
	}

	delete g_List;
	g_List = g_Staged;
	g_Staged = new StringMap();
	g_Version = g_StagedVersion;
	g_StagedVersion[0] = '\0';
	g_Message = g_StagedMessage;
	g_Restricted = StringToInt(restricted) != 0;
	g_OpenSeats = StringToInt(reserved) > 0 ? StringToInt(open) : 0;

	DumpAdminCache(AdminCache_Admins, true);
	for (int client = 1; client <= MaxClients; client++)
	{
		if (!IsClientConnected(client))
		{
			continue;
		}
		if (IsClientAuthorized(client))
		{
			if (HoldsSeat(client))
			{
				g_Seated[client] = GetClientUserId(client);
			}
			CheckClient(client);
		}
		else if (IsClientInGame(client))
		{
			ValidateLater(client);
		}
	}

	PrintToServer("fivestack_access ok %s", g_Version);
	return Plugin_Handled;
}

bool IsForStaged()
{
	char version[MAX_VERSION];
	GetCmdArg(1, version, sizeof(version));
	return version[0] != '\0' && StrEqual(version, g_StagedVersion);
}

public void OnClientAuthorized(int client, const char[] auth)
{
	CheckClient(client);
}

// Someone Steam never vouches for is not authorized, so nothing above sees them.
public void OnClientPutInServer(int client)
{
	if (!IsFakeClient(client))
	{
		// Playing by now, so a slow answer from Steam does not cost them the seat.
		if (HoldsSeat(client) && (!g_OpenSeats || TakenSeats() < g_OpenSeats))
		{
			g_Seated[client] = GetClientUserId(client);
		}
		ValidateLater(client);
	}
}

void ValidateLater(int client)
{
	CreateTimer(VALIDATE_SECONDS, Timer_Validate, GetClientUserId(client), TIMER_FLAG_NO_MAPCHANGE);
}

public Action Timer_Validate(Handle timer, int userid)
{
	int client = GetClientOfUserId(userid);
	if (client && !IsClientAuthorized(client))
	{
		CheckClient(client, false);
	}
	return Plugin_Stop;
}

// Whether they may be here at all, and then whether there is a seat for them.
void CheckClient(int client, bool vouched = true)
{
	if (!HoldsSeat(client))
	{
		return;
	}

	int value;
	if (!(vouched && FindClient(client, value)) && g_Restricted)
	{
		LogMessage("%L is not on the panel's list for this server", client);
		KickClient(client, "%s", g_Message);
		return;
	}
	CheckSeat(client, (value & PRIORITY) != 0);
}

// The ID of someone Steam has not vouched for is only what they say it is.
bool FindClient(int client, int &value)
{
	int account = IsClientAuthorized(client) ? GetSteamAccountID(client, false) : 0;
	if (!account)
	{
		return false;
	}

	char id[MAX_ID];
	AccountToId(account, id, sizeof(id));
	return g_List.GetValue(id, value);
}

bool HoldsSeat(int client)
{
	return IsClientConnected(client) && !IsFakeClient(client) && !IsClientSourceTV(client)
		&& !IsClientInKickQueue(client);
}

bool HasSeat(int client)
{
	return HoldsSeat(client) && g_Seated[client] == GetClientUserId(client);
}

// A seat also counts while its player is still loading the new map.
int TakenSeats()
{
	bool returning = GetEngineTime() < g_ReturnBy;
	int taken;
	for (int client = 1; client <= MaxClients; client++)
	{
		if (HasSeat(client) || (returning && g_Seated[client] && !IsClientConnected(client)))
		{
			taken++;
		}
	}
	return taken;
}

// The engine has room for the reserved seats too, so once the open ones are
// taken a newcomer needs priority. Nobody who has a seat is asked to leave it.
void CheckSeat(int client, bool priority)
{
	if (HasSeat(client))
	{
		return;
	}

	if (g_OpenSeats && !priority && TakenSeats() >= g_OpenSeats)
	{
		LogMessage("%L has no seat on the full server", client);
		KickClient(client, "%s", FULL_MESSAGE);
		return;
	}
	g_Seated[client] = GetClientUserId(client);
}

public void OnRebuildAdminCache(AdminCachePart part)
{
	if (part == AdminCache_Overrides)
	{
		RequestFrame(AddSurfOverrides);
	}
	else if (part == AdminCache_Admins)
	{
		AddAdmins();
	}
}

void AddAdmins()
{
	StringMapSnapshot ids = g_List.Snapshot();
	char id[MAX_ID], identity[MAX_ENTRY];
	for (int i = 0; i < ids.Length; i++)
	{
		int value;
		ids.GetKey(i, id, sizeof(id));
		g_List.GetValue(id, value);
		if (!(value & ~PRIORITY))
		{
			continue;
		}

		FormatEx(identity, sizeof(identity), "STEAM_1:%c:%d", id[0], StringToInt(id[1], 36));
		AdminId admin = FindAdminByIdentity(AUTHMETHOD_STEAM, identity);
		if (admin == INVALID_ADMIN_ID)
		{
			admin = CreateAdmin("5Stack panel");
			if (!admin.BindIdentity(AUTHMETHOD_STEAM, identity))
			{
				RemoveAdmin(admin);
				continue;
			}
		}

		int flags;
		for (int level = LEVEL(value); level > 0; level--)
		{
			flags |= LEVEL_FLAGS[level];
		}
		admin.SetBitFlags(flags, true);
		if (admin.ImmunityLevel < IMMUNITY(value))
		{
			admin.ImmunityLevel = IMMUNITY(value);
		}
	}
	delete ids;
}

// A frame after the rebuild, because the first to set a command keeps it and the
// server's own admin_overrides.cfg goes first.
public void AddSurfOverrides(any data)
{
	int flags;
	for (int i = 0; i < sizeof(SURF_COMMANDS); i++)
	{
		if (!GetCommandOverride(SURF_COMMANDS[i], Override_Command, flags))
		{
			AddCommandOverride(SURF_COMMANDS[i], Override_Command, ADMFLAG_CUSTOM1);
		}
	}
}

// Accounts over 31 bits are negative here, so the lowest bit is cut off without
// keeping the sign.
void AccountToId(int account, char[] id, int size)
{
	static const char DIGITS[] = "0123456789abcdefghijklmnopqrstuvwxyz";
	char reversed[MAX_ID];
	int length;
	int rest = account >>> 1;
	do
	{
		reversed[length++] = DIGITS[rest % 36];
		rest /= 36;
	}
	while (rest > 0);

	int at;
	id[at++] = (account & 1) ? '1' : '0';
	while (length > 0 && at < size - 1)
	{
		id[at++] = reversed[--length];
	}
	id[at] = '\0';
}

public Action OnBanClient(int client, int time, int flags, const char[] reason, const char[] kick_message, const char[] command, any source)
{
	SayBansArePanelOnly(source);
	return Plugin_Handled;
}

public Action OnBanIdentity(const char[] identity, int time, int flags, const char[] reason, const char[] command, any source)
{
	SayBansArePanelOnly(source);
	return Plugin_Handled;
}

void SayBansArePanelOnly(any source)
{
	int client = source;
	if (client > 0 && client <= MaxClients && IsClientInGame(client))
	{
		PrintToChat(client, "Bans are made on the panel.");
	}
}
