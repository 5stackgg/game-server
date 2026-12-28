// Puts each player of a match on their lineup's side in CS:GO and Counter-Strike:
// Source, where the console can't. The panel sends the lineups:
//   fivestack_lineup <1|2> <CT|T> <open seats> <seats a side> <account id>...
//   fivestack_lineup 0

#include <sourcemod>
#include <sdktools>
#include <cstrike>

#pragma semicolon 1
#pragma newdecls required

#define T CS_TEAM_T
#define CT CS_TEAM_CT
#define MAX_IDS 64

public Plugin myinfo =
{
	name = "5Stack Teams",
	author = "EsportAdria",
	description = "Puts players on their lineup's side",
	version = "1.0.0",
	url = "https://github.com/EsportAdria"
};

int g_ids[2][MAX_IDS];
int g_count[2];
bool g_known[2];
bool g_firstIsCT = true;
int g_openSeats;
int g_seats;

// Past the message of the day, so the game is asking for a team.
bool g_choosing[MAXPLAYERS + 1];
Handle g_settle;

public void OnPluginStart()
{
	RegServerCmd("fivestack_lineup", Command_Lineup);
	AddCommandListener(Listener_JoinTeam, "jointeam");
	if (GetEngineVersion() == Engine_CSGO)
	{
		HookEvent("player_connect_full", Event_ConnectFull);
	}
	else
	{
		AddCommandListener(Listener_JoinGame, "joingame");
	}
}

public void OnClientPutInServer(int client)
{
	g_choosing[client] = false;
}

Action Command_Lineup(int argc)
{
	char arg[16];
	GetCmdArg(1, arg, sizeof(arg));
	int lineup = StringToInt(arg) - 1;
	if (lineup != 0 && lineup != 1)
	{
		g_known[0] = false;
		g_known[1] = false;
		return Plugin_Handled;
	}
	if (argc < 4)
	{
		return Plugin_Handled;
	}

	GetCmdArg(2, arg, sizeof(arg));
	g_firstIsCT = StrEqual(arg, "CT") == (lineup == 0);
	GetCmdArg(3, arg, sizeof(arg));
	g_openSeats = StringToInt(arg);
	GetCmdArg(4, arg, sizeof(arg));
	g_seats = StringToInt(arg);

	g_count[lineup] = 0;
	for (int i = 5; i <= argc && g_count[lineup] < MAX_IDS; i++)
	{
		GetCmdArg(i, arg, sizeof(arg));
		g_ids[lineup][g_count[lineup]++] = ParseAccount(arg);
	}
	g_known[lineup] = true;

	// The two lineups come one after the other.
	delete g_settle;
	g_settle = CreateTimer(0.5, Timer_Settle);
	return Plugin_Handled;
}

// An account id can be past what a cell holds as a positive number, and the
// game gives it wrapped around in the same way.
int ParseAccount(const char[] text)
{
	int account = 0;
	for (int i = 0; text[i] >= '0' && text[i] <= '9'; i++)
	{
		account = account * 10 + (text[i] - '0');
	}
	return account;
}

bool Active()
{
	return g_known[0] && g_known[1];
}

bool IsPlayer(int client)
{
	return client > 0 && IsClientInGame(client) && !IsFakeClient(client);
}

int LineupOf(int client)
{
	int account = GetSteamAccountID(client, false);
	if (account == 0)
	{
		return -1;
	}
	for (int lineup = 0; lineup < 2; lineup++)
	{
		for (int i = 0; i < g_count[lineup]; i++)
		{
			if (g_ids[lineup][i] == account)
			{
				return lineup;
			}
		}
	}
	return -1;
}

// The side most of the two lineups already stand for, so that they can never
// both be sent to the same one. Halves and swaps move them on their own.
int SideOf(int lineup, int except = 0)
{
	int score = 0;
	for (int i = 1; i <= MaxClients; i++)
	{
		if (i == except || !IsPlayer(i) || GetClientTeam(i) < T)
		{
			continue;
		}
		int other = LineupOf(i);
		if (other != -1)
		{
			score += (GetClientTeam(i) == CT) == (other == 0) ? 1 : -1;
		}
	}
	bool firstIsCT = score == 0 ? g_firstIsCT : score > 0;
	return firstIsCT == (lineup == 0) ? CT : T;
}

bool IsFull(int lineup, int except)
{
	int playing = 0;
	for (int i = 1; i <= MaxClients; i++)
	{
		if (i != except && IsPlayer(i) && GetClientTeam(i) >= T && LineupOf(i) == lineup)
		{
			playing++;
		}
	}
	return playing >= g_seats;
}

void Put(int client, int side)
{
	FakeClientCommand(client, "jointeam %d", side);
	// The game allows one change a round.
	if (GetClientTeam(client) >= T && GetClientTeam(client) != side)
	{
		CS_SwitchTeam(client, side);
		if (IsPlayerAlive(client))
		{
			CS_UpdateClientModel(client);
		}
	}
}

void Watch(int client, const char[] reason)
{
	if (GetClientTeam(client) != CS_TEAM_SPECTATOR)
	{
		ChangeClientTeam(client, CS_TEAM_SPECTATOR);
	}
	PrintToChat(client, "[5Stack] %s", reason);
}

// Neither named for the match nor able to take an open seat. Without an account
// yet, the panel sorts them out.
bool OnlyWatches(int client)
{
	return g_openSeats == 0 && LineupOf(client) == -1 && GetSteamAccountID(client, false) != 0;
}

// Someone who has yet to pick a team.
void Place(int client)
{
	int lineup = LineupOf(client);
	if (lineup == -1)
	{
		if (OnlyWatches(client))
		{
			Watch(client, "You can only watch this match");
		}
		return;
	}
	if (IsFull(lineup, client))
	{
		WatchForLineup(client);
		return;
	}
	Put(client, SideOf(lineup, client));
}

void WatchForLineup(int client)
{
	char reason[64];
	FormatEx(reason, sizeof(reason), "Your lineup already has %d playing", g_seats);
	Watch(client, reason);
}

Action Timer_Settle(Handle timer)
{
	g_settle = null;
	if (!Active())
	{
		return Plugin_Stop;
	}

	int sides[2];
	sides[0] = SideOf(0);
	sides[1] = SideOf(1);
	for (int i = 1; i <= MaxClients; i++)
	{
		if (!IsPlayer(i))
		{
			continue;
		}

		int team = GetClientTeam(i);
		if (team < T)
		{
			if (team == CS_TEAM_NONE && g_choosing[i])
			{
				Place(i);
			}
			continue;
		}

		int lineup = LineupOf(i);
		if (lineup == -1)
		{
			if (OnlyWatches(i))
			{
				Watch(i, "You can only watch this match");
			}
		}
		else if (team != sides[lineup])
		{
			Put(i, sides[lineup]);
		}
	}
	return Plugin_Stop;
}

void Event_ConnectFull(Event event, const char[] name, bool dontBroadcast)
{
	int client = GetClientOfUserId(event.GetInt("userid"));
	if (client == 0 || !IsPlayer(client))
	{
		return;
	}

	g_choosing[client] = true;
	if (Active())
	{
		// Or the game picks a side for them after a few seconds.
		SetEntPropFloat(client, Prop_Send, "m_fForceTeam", 3600.0);
		CreateTimer(0.5, Timer_Place, GetClientUserId(client));
	}
}

Action Timer_Place(Handle timer, int userId)
{
	int client = GetClientOfUserId(userId);
	if (client != 0 && Active() && IsPlayer(client) && GetClientTeam(client) == CS_TEAM_NONE)
	{
		Place(client);
	}
	return Plugin_Stop;
}

Action Listener_JoinGame(int client, const char[] command, int argc)
{
	if (!IsPlayer(client))
	{
		return Plugin_Continue;
	}

	g_choosing[client] = true;
	if (!Active() || GetClientTeam(client) != CS_TEAM_NONE)
	{
		return Plugin_Continue;
	}
	Place(client);
	return GetClientTeam(client) == CS_TEAM_NONE ? Plugin_Continue : Plugin_Handled;
}

Action Listener_JoinTeam(int client, const char[] command, int argc)
{
	if (!IsPlayer(client) || !Active())
	{
		return Plugin_Continue;
	}

	char arg[8];
	GetCmdArg(1, arg, sizeof(arg));
	// The game reads the whole argument: only a plain digit goes through to it.
	int wanted = strlen(arg) == 1 ? StringToInt(arg) : CS_TEAM_NONE;
	if (wanted == CS_TEAM_SPECTATOR)
	{
		return Plugin_Continue;
	}

	int lineup = LineupOf(client);
	if (lineup == -1)
	{
		if (!OnlyWatches(client))
		{
			return Plugin_Continue;
		}
		Watch(client, "You can only watch this match");
		return Plugin_Handled;
	}

	int team = GetClientTeam(client);
	if (team < T && IsFull(lineup, client))
	{
		WatchForLineup(client);
		return Plugin_Handled;
	}

	int side = SideOf(lineup, client);
	if (wanted == side)
	{
		return Plugin_Continue;
	}
	if (team == side)
	{
		PrintToChat(client, "[5Stack] Your lineup plays as the %s", side == CT ? "Counter-Terrorists" : "Terrorists");
		return Plugin_Handled;
	}
	Put(client, side);
	return Plugin_Handled;
}
