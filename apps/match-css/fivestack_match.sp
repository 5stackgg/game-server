// The match commands CS:GO has and Counter-Strike: Source does not, under the
// same names, and the match written to a log in the form CS:GO writes it in.
// The panel runs a match on this server the way it runs one on CS:GO.

#include <sourcemod>
#include <sdktools>
#include <cstrike>

#pragma semicolon 1
#pragma newdecls required

#define DIR "5stack-match"
#define T CS_TEAM_T
#define CT CS_TEAM_CT
#define MAX_MONEY 16000

public Plugin myinfo =
{
	name = "5Stack Match",
	author = "5Stack.gg",
	description = "Runs matches from the 5Stack panel",
	version = "1.0.0",
	url = "https://5stack.gg"
};

// Why the game is about to restart.
enum Restart
{
	Restart_None,
	Restart_New,
	Restart_Warmup,
	Restart_Side,
	Restart_Load,
	Restart_Resume
}

// The game's own settings that this plugin holds at another value at times.
enum Held
{
	Held_FreezeTime,
	Held_BuyTime,
	Held_StartMoney,
	Held_MaxRounds,
	Held_Pausable,
	Held_Count
}

static const char HELD_NAMES[Held_Count][] = {
	"mp_freezetime", "mp_buytime", "mp_startmoney", "mp_maxrounds", "sv_pausable"
};

ConVar g_held[Held_Count];
float g_wanted[Held_Count];
bool g_settingHeld;

ConVar cv_restart;
ConVar cv_ctPistol;
ConVar cv_tPistol;
ConVar cv_freeArmor;
ConVar cv_maxMoney;
ConVar cv_giveC4;
ConVar cv_halftime;
ConVar cv_halftimeDuration;
ConVar cv_halftimePause;
ConVar cv_clinch;
ConVar cv_overtime;
ConVar cv_overtimeRounds;
ConVar cv_overtimeMoney;
ConVar cv_teamName1;
ConVar cv_teamName2;
ConVar cv_backupAuto;
ConVar cv_backupFile;
ConVar cv_timeoutTime;
ConVar cv_matchRestartDelay;

char g_map[PLATFORM_MAX_PATH];
char g_logPath[PLATFORM_MAX_PATH];
File g_log;
int g_clockBase;
float g_engineBase;
float g_clockLead;

bool g_warmup;
bool g_live;
bool g_over;
bool g_freeze;
bool g_roundOver;
// Which teams had players as the round's freeze time ended.
bool g_present[4];
Restart g_restart;
bool g_ownRestart;
CSRoundEndReason g_reason;
Handle g_sideTimer;

int g_rounds;
int g_score[4];
int g_startedAt;

bool g_paused;
bool g_halfPause;
bool g_timeoutWanted[4];
int g_timeoutSide;
float g_timeoutEnds;
float g_freezeLeft;

KeyValues g_loaded;

int g_team[MAXPLAYERS + 1];
int g_kills[MAXPLAYERS + 1];
int g_deaths[MAXPLAYERS + 1];
int g_damage[MAXPLAYERS + 1][MAXPLAYERS + 1];
float g_blindUntil[MAXPLAYERS + 1];
int g_blindBy[MAXPLAYERS + 1];
int g_flasher;

public void OnPluginStart()
{
	for (int i = 0; i < view_as<int>(Held_Count); i++)
	{
		g_held[i] = FindConVar(HELD_NAMES[i]);
		g_wanted[i] = g_held[i].FloatValue;
		g_held[i].AddChangeHook(OnHeldChanged);
	}

	cv_restart = FindConVar("mp_restartgame");
	cv_restart.AddChangeHook(OnRestartChanged);

	cv_ctPistol = CreateConVar("mp_ct_default_secondary", "weapon_usp");
	cv_tPistol = CreateConVar("mp_t_default_secondary", "weapon_glock");
	cv_freeArmor = CreateConVar("mp_free_armor", "0");
	cv_maxMoney = CreateConVar("mp_maxmoney", "16000");
	cv_giveC4 = CreateConVar("mp_give_player_c4", "1");
	cv_halftime = CreateConVar("mp_halftime", "0");
	cv_halftimeDuration = CreateConVar("mp_halftime_duration", "15");
	cv_halftimePause = CreateConVar("mp_halftime_pausematch", "0");
	cv_clinch = CreateConVar("mp_match_can_clinch", "1");
	cv_overtime = CreateConVar("mp_overtime_enable", "0");
	cv_overtimeRounds = CreateConVar("mp_overtime_maxrounds", "6");
	cv_overtimeMoney = CreateConVar("mp_overtime_startmoney", "10000");
	cv_teamName1 = CreateConVar("mp_teamname_1", "");
	cv_teamName2 = CreateConVar("mp_teamname_2", "");
	cv_backupAuto = CreateConVar("mp_backup_round_auto", "0");
	cv_backupFile = CreateConVar("mp_backup_round_file", "backup");
	cv_timeoutTime = CreateConVar("mp_team_timeout_time", "30");
	cv_matchRestartDelay = CreateConVar("mp_match_restart_delay", "300");

	RegServerCmd("mp_warmup_start", Command_WarmupStart);
	RegServerCmd("mp_warmup_end", Command_WarmupEnd);
	RegServerCmd("mp_pause_match", Command_Pause);
	RegServerCmd("mp_unpause_match", Command_Unpause);
	RegServerCmd("mp_swapteams", Command_SwapTeams);
	RegServerCmd("timeout_ct_start", Command_TimeoutCT);
	RegServerCmd("timeout_terrorist_start", Command_TimeoutT);
	RegServerCmd("mp_backup_restore_list_files", Command_ListBackups);
	RegServerCmd("mp_backup_restore_load_file", Command_LoadBackup);
	RegServerCmd("logaddress_add_http", Command_AddLogAddress);
	RegServerCmd("logaddress_list_http", Command_ListLogAddresses);
	RegServerCmd("fivestack_status", Command_Status);

	AddCommandListener(Listener_Refuse, "pause");
	AddCommandListener(Listener_Refuse, "setpause");

	HookEvent("round_start", Event_RoundStart, EventHookMode_PostNoCopy);
	HookEvent("round_freeze_end", Event_FreezeEnd, EventHookMode_PostNoCopy);
	HookEvent("round_end", Event_RoundEnd, EventHookMode_PostNoCopy);
	HookEvent("player_team", Event_PlayerTeam);
	HookEvent("player_spawn", Event_PlayerSpawn);
	HookEvent("player_hurt", Event_PlayerHurt);
	HookEvent("player_death", Event_PlayerDeath);
	HookEvent("player_disconnect", Event_PlayerDisconnect, EventHookMode_Pre);
	HookEvent("weapon_fire", Event_WeaponFire);
	HookEvent("player_blind", Event_PlayerBlind);
	HookEvent("flashbang_detonate", Event_Flashbang, EventHookMode_Pre);
	HookEvent("bomb_planted", Event_BombPlanted);
	HookEvent("bomb_defused", Event_BombDefused);

	CreateDirectory(DIR, 511);
	CreateDirectory(DIR ... "/log", 511);
	CreateDirectory(DIR ... "/addresses", 511);
	CreateDirectory(DIR ... "/backup", 511);

	g_clockBase = GetTime();
	g_engineBase = GetEngineTime();

	CreateTimer(0.2, Timer_Tick, _, TIMER_REPEAT);
	CreateTimer(1.0, Timer_Notice, _, TIMER_REPEAT);
}

// ---- The log

public void OnGameFrame()
{
	// GetTime counts whole seconds, so the largest lead it has over the engine's
	// clock is the one it has as a second begins.
	float lead = float(GetTime() - g_clockBase) - (GetEngineTime() - g_engineBase);
	if (lead > g_clockLead)
	{
		g_clockLead = lead;
	}
}

void Stamp(char[] buffer, int length)
{
	float now = GetEngineTime() - g_engineBase + g_clockLead;
	int seconds = RoundToFloor(now);
	int ms = RoundToFloor((now - float(seconds)) * 1000.0);
	char day[32];
	FormatTime(day, sizeof(day), "%m/%d/%Y - %H:%M:%S", g_clockBase + seconds);
	FormatEx(buffer, length, "%s.%03d", day, ms > 999 ? 999 : ms);
}

void Log(const char[] format, any ...)
{
	if (g_log == null)
	{
		return;
	}

	char message[1024];
	VFormat(message, sizeof(message), format, 2);
	OneLine(message);

	char stamp[40];
	Stamp(stamp, sizeof(stamp));
	g_log.WriteLine("%s - %s", stamp, message);
	g_log.Flush();
}

void OneLine(char[] text)
{
	for (int i = 0; text[i] != '\0'; i++)
	{
		if (text[i] > 0 && text[i] < 32)
		{
			text[i] = ' ';
		}
	}
}

void OpenLog()
{
	static int count;
	delete g_log;
	FormatEx(g_logPath, sizeof(g_logPath), DIR ... "/log/%d-%d.log", GetTime(), ++count);
	g_log = OpenFile(g_logPath, "w");

	File list = OpenFile(DIR ... "/logs", "a");
	if (list != null)
	{
		list.WriteLine("%s", g_logPath[strlen(DIR ... "/")]);
		delete list;
	}
}

void TeamLabel(int team, char[] buffer, int length)
{
	strcopy(buffer, length, team == T ? "TERRORIST" : team == CT ? "CT" : team == CS_TEAM_SPECTATOR ? "Spectator" : "Unassigned");
}

void PlayerId(int client, char[] buffer, int length)
{
	char steam[32];
	if (IsFakeClient(client))
	{
		strcopy(steam, sizeof(steam), "BOT");
	}
	else if (!GetClientAuthId(client, AuthId_Steam3, steam, sizeof(steam), false))
	{
		strcopy(steam, sizeof(steam), "STEAM_ID_PENDING");
	}
	FormatEx(buffer, length, "%N<%d><%s>", client, GetClientUserId(client), steam);
}

void Token(int client, char[] buffer, int length)
{
	char id[128];
	char team[16];
	PlayerId(client, id, sizeof(id));
	TeamLabel(GetClientTeam(client), team, sizeof(team));
	FormatEx(buffer, length, "\"%s<%s>\"", id, team);
}

void PlacedToken(int client, char[] buffer, int length)
{
	char token[160];
	float at[3];
	Token(client, token, sizeof(token));
	GetClientAbsOrigin(client, at);
	FormatEx(buffer, length, "%s [%d %d %d]", token, RoundToNearest(at[0]), RoundToNearest(at[1]), RoundToNearest(at[2]));
}

void LogTeam(int client, int team)
{
	if (team == g_team[client])
	{
		return;
	}

	char id[128];
	char from[16];
	char to[16];
	PlayerId(client, id, sizeof(id));
	TeamLabel(g_team[client], from, sizeof(from));
	TeamLabel(team, to, sizeof(to));
	g_team[client] = team;
	Log("\"%s\" switched from team <%s> to <%s>", id, from, to);
}

// ---- Settings held at another value

float HeldNow(Held which)
{
	switch (which)
	{
		case Held_FreezeTime:
			return g_warmup ? 0.0 : g_wanted[which];
		// CS:GO counts it in seconds, this game in minutes.
		case Held_BuyTime:
			return g_wanted[which] >= 5.0 ? g_wanted[which] / 60.0 : g_wanted[which];
		case Held_StartMoney:
			return g_restart == Restart_Side && g_rounds >= RoundToNearest(g_wanted[Held_MaxRounds]) ? cv_overtimeMoney.FloatValue : g_wanted[which];
		// Either would end the map or stop the server on the game's own terms.
		case Held_MaxRounds, Held_Pausable:
			return 0.0;
	}
	return g_wanted[which];
}

void ApplyHeld()
{
	g_settingHeld = true;
	for (int i = 0; i < view_as<int>(Held_Count); i++)
	{
		float value = HeldNow(view_as<Held>(i));
		if (g_held[i].FloatValue != value)
		{
			g_held[i].FloatValue = value;
		}
	}
	g_settingHeld = false;
}

public void OnHeldChanged(ConVar convar, const char[] before, const char[] after)
{
	if (g_settingHeld)
	{
		return;
	}
	for (int i = 0; i < view_as<int>(Held_Count); i++)
	{
		if (g_held[i] == convar)
		{
			g_wanted[i] = StringToFloat(after);
		}
	}
	ApplyHeld();
}

int MaxRounds()
{
	return RoundToNearest(g_wanted[Held_MaxRounds]);
}

int MaxMoney()
{
	return cv_maxMoney.IntValue > MAX_MONEY ? MAX_MONEY : cv_maxMoney.IntValue;
}

// ---- The course of a map

public void OnMapStart()
{
	GetCurrentMap(g_map, sizeof(g_map));
	OpenLog();
	Log("Loading map \"%s\"", g_map);
	Log("Started map \"%s\"", g_map);

	g_warmup = false;
	g_live = false;
	g_over = false;
	g_freeze = false;
	g_roundOver = false;
	g_restart = Restart_None;
	g_sideTimer = null;
	ClearPauses();
	ClearGame();
	delete g_loaded;
	// The panel tells by this that the server is no longer in the game it set up.
	cv_backupFile.SetString("backup");
}

public void OnConfigsExecuted()
{
	ApplyHeld();
}

public void OnMapEnd()
{
	delete g_log;
}

void ClearPauses()
{
	g_paused = false;
	g_halfPause = false;
	g_timeoutWanted[T] = false;
	g_timeoutWanted[CT] = false;
	g_timeoutSide = 0;
}

void ClearGame()
{
	g_rounds = 0;
	g_score[T] = 0;
	g_score[CT] = 0;
	for (int i = 1; i <= MaxClients; i++)
	{
		g_kills[i] = 0;
		g_deaths[i] = 0;
	}
}

void RestartGame(Restart why)
{
	if (g_sideTimer != null)
	{
		delete g_sideTimer;
	}
	g_restart = why;
	ApplyHeld();
	g_ownRestart = true;
	// Not "1": the game takes up to a second to act on it, and the panel's own
	// "mp_restartgame 1" in that second would change nothing and go unseen.
	cv_restart.SetString("1.0");
	g_ownRestart = false;
}

public void OnRestartChanged(ConVar convar, const char[] before, const char[] after)
{
	int seconds = StringToInt(after);
	if (seconds <= 0 || g_ownRestart)
	{
		return;
	}
	if (g_sideTimer != null)
	{
		delete g_sideTimer;
	}
	g_restart = Restart_New;
	ApplyHeld();
	Log("World triggered \"Restart_Round_(%d_second%s)\"", seconds, seconds == 1 ? "" : "s");
}

public void Event_RoundStart(Event event, const char[] name, bool dontBroadcast)
{
	// A round that was due anyway can begin before the game acts on
	// mp_restartgame. What was asked for comes with the restart itself.
	if (g_restart != Restart_None && cv_restart.FloatValue > 0.0)
	{
		return;
	}

	Restart why = g_restart;
	g_restart = Restart_None;
	g_freeze = true;
	g_roundOver = false;
	g_present[T] = false;
	g_present[CT] = false;
	g_freezeLeft = g_held[Held_FreezeTime].FloatValue;
	ForgetHits();

	switch (why)
	{
		case Restart_New:
		{
			ClearGame();
			g_live = !g_warmup;
			g_over = false;
			g_timeoutWanted[T] = false;
			g_timeoutWanted[CT] = false;
			g_timeoutSide = 0;
			g_startedAt = GetTime();
			delete g_loaded;
			Log("World triggered \"Match_Start\" on \"%s\"", g_map);
		}
		case Restart_Warmup:
		{
			ClearGame();
			delete g_loaded;
		}
		case Restart_Load:
		{
			ReadScores();
			Log("World triggered \"Match_Reloaded\"");
		}
		case Restart_Resume:
		{
			ReadScores();
		}
	}

	ApplyHeld();
	ShowScores();

	if (g_warmup)
	{
		return;
	}

	LogTeamNames();
	Log("Starting Freeze period");

	if (g_halfPause)
	{
		g_halfPause = false;
		g_paused = true;
		Log("Match pause is enabled - mp_halftime_pausematch");
	}

	RequestFrame(Frame_RoundReady, why == Restart_Load || why == Restart_Resume);
}

// The game has handed out its money and weapons by now, and nobody has bought.
void Frame_RoundReady(bool replayed)
{
	for (int i = 1; i <= MaxClients; i++)
	{
		if (IsClientInGame(i) && GetClientTeam(i) >= T)
		{
			PutBack(i);
		}
	}
	// A replayed round has its backup, with players who may not be back yet.
	if (cv_backupAuto.BoolValue && g_live && !(replayed && HasBackup()))
	{
		SaveBackup();
	}
}

public void Event_FreezeEnd(Event event, const char[] name, bool dontBroadcast)
{
	bool began = g_freeze;
	g_freeze = false;
	if (g_restart != Restart_None)
	{
		return;
	}
	delete g_loaded;
	if (!began || g_warmup)
	{
		return;
	}
	Log("World triggered \"Round_Start\"");
	if (g_live)
	{
		g_present[T] = Count(T) > 0;
		g_present[CT] = Count(CT) > 0;
		char names[2][64];
		SideName(CT, names[0], sizeof(names[]));
		SideName(T, names[1], sizeof(names[]));
		PrintToChatAll("[5Stack] %s %d - %d %s", names[0], g_score[CT], g_score[T], names[1]);
	}
}

// Half of a period: the regular rounds, or one overtime.
bool AtPeriodHalf()
{
	int max = MaxRounds();
	if (g_rounds < max)
	{
		return cv_halftime.BoolValue && g_rounds == max / 2;
	}
	int overtime = OvertimeRounds();
	return (g_rounds - max) % overtime == overtime / 2;
}

bool AtOvertimeStart()
{
	int max = MaxRounds();
	return g_rounds >= max && (g_rounds - max) % OvertimeRounds() == 0;
}

int OvertimeRounds()
{
	return cv_overtimeRounds.IntValue > 1 ? cv_overtimeRounds.IntValue : 6;
}

bool MatchDecided()
{
	int max = MaxRounds();
	if (max <= 0)
	{
		return false;
	}

	int most = g_score[T] > g_score[CT] ? g_score[T] : g_score[CT];
	int played = g_rounds;
	int half = max / 2;
	if (g_rounds > max || (g_rounds == max && g_score[T] == g_score[CT] && cv_overtime.BoolValue))
	{
		if (g_rounds == max)
		{
			return false;
		}
		int overtime = OvertimeRounds();
		int number = (g_rounds - max - 1) / overtime;
		played = g_rounds - max - number * overtime;
		half = max / 2 + number * (overtime / 2) + overtime / 2;
		max = overtime;
	}

	if (cv_clinch.BoolValue && most > half)
	{
		return true;
	}
	return played >= max && (g_score[T] != g_score[CT] || !cv_overtime.BoolValue);
}

int Count(int team)
{
	int count = 0;
	for (int i = 1; i <= MaxClients; i++)
	{
		if (IsClientInGame(i) && GetClientTeam(i) == team)
		{
			count++;
		}
	}
	return count;
}

// The game's own win reward, for a round it did not give to this team itself.
void Reward(int team)
{
	int most = MaxMoney();
	int reward = GameRules_GetProp("m_bMapHasBombTarget") != 0 ? 3250 : 3000;
	for (int i = 1; i <= MaxClients; i++)
	{
		if (IsClientInGame(i) && GetClientTeam(i) == team)
		{
			int money = GetEntProp(i, Prop_Send, "m_iAccount") + reward;
			SetEntProp(i, Prop_Send, "m_iAccount", money > most ? most : money);
		}
	}
}

// A team that leaves once the round is under way loses it. One that was gone
// before that gets the round again when it is back.
void CheckWalkover()
{
	for (int side = T; side <= CT; side++)
	{
		int other = side == T ? CT : T;
		if (!g_present[side] || Count(side) > 0 || Count(other) == 0)
		{
			continue;
		}
		g_present[side] = false;
		ConVar wait = FindConVar("mp_round_restart_delay");
		float delay = wait != null && wait.FloatValue > 0.0 ? wait.FloatValue : 5.0;
		Reward(other);
		CS_TerminateRound(delay, other == CT ? CSRoundEnd_CTWin : CSRoundEnd_TerroristWin);
		return;
	}
}

public Action CS_OnTerminateRound(float &delay, CSRoundEndReason &reason)
{
	if (g_warmup)
	{
		return Plugin_Handled;
	}
	if (reason == CSRoundEnd_GameStart && g_roundOver && g_live && g_restart == Restart_None)
	{
		// Somebody is back on an empty team before the next round, and the game
		// starts over for them. A restart is on its way at halftime and after
		// the match. Otherwise everybody keeps what the round left them with.
		if (g_over || g_sideTimer != null)
		{
			return Plugin_Handled;
		}
		g_reason = reason;
		delete g_loaded;
		g_loaded = Snapshot();
		// Over an older file for this round, which a later replay would load.
		if (cv_backupAuto.BoolValue)
		{
			SaveBackup();
		}
		g_restart = Restart_Resume;
		return Plugin_Continue;
	}
	// Nothing counts once the match is decided.
	if (g_roundOver || !g_live || g_over || g_restart != Restart_None)
	{
		return Plugin_Continue;
	}

	g_reason = reason;
	// A team had nobody on it and has somebody again. The game starts over, so
	// the round is put back to how it began.
	if (reason == CSRoundEnd_GameStart)
	{
		g_roundOver = true;
		if (LoadBackup())
		{
			g_restart = Restart_Resume;
		}
		return Plugin_Continue;
	}

	int winner = Winner(reason);
	if (winner == 0)
	{
		return Plugin_Continue;
	}

	// No round goes to a team with nobody on it while the other team is there.
	Action result = Plugin_Continue;
	int other = winner == T ? CT : T;
	if (Count(winner) == 0 && Count(other) > 0)
	{
		winner = other;
		reason = winner == CT ? CSRoundEnd_CTWin : CSRoundEnd_TerroristWin;
		g_reason = reason;
		Reward(winner);
		result = Plugin_Changed;
	}

	g_roundOver = true;
	g_rounds++;
	g_score[winner]++;

	if (MatchDecided())
	{
		g_over = true;
		delay = cv_matchRestartDelay.FloatValue;
		return Plugin_Changed;
	}

	bool half = AtPeriodHalf();
	if (half || AtOvertimeStart())
	{
		// The game looks for a restart every five seconds and then takes one
		// more, which has to come before the round's own end.
		float wait = cv_halftimeDuration.FloatValue - 4.0;
		delay = cv_halftimeDuration.FloatValue + 8.0;
		g_sideTimer = CreateTimer(wait < 0.1 ? 0.1 : wait, Timer_ChangeSides, half, TIMER_FLAG_NO_MAPCHANGE);
		return Plugin_Changed;
	}
	return result;
}

int Winner(CSRoundEndReason reason)
{
	switch (reason)
	{
		case CSRoundEnd_TargetBombed, CSRoundEnd_TerroristsEscaped, CSRoundEnd_TerroristWin, CSRoundEnd_HostagesNotRescued, CSRoundEnd_VIPKilled, CSRoundEnd_VIPNotEscaped:
			return T;
		case CSRoundEnd_BombDefused, CSRoundEnd_CTWin, CSRoundEnd_HostagesRescued, CSRoundEnd_TargetSaved, CSRoundEnd_VIPEscaped, CSRoundEnd_CTStoppedEscape, CSRoundEnd_TerroristsStopped, CSRoundEnd_TerroristsNotEscaped:
			return CT;
	}
	return 0;
}

public void Event_RoundEnd(Event event, const char[] name, bool dontBroadcast)
{
	if (g_warmup || !g_live || !g_roundOver || g_reason == CSRoundEnd_GameStart)
	{
		return;
	}

	char notice[48];
	int winner = Winner(g_reason);
	switch (g_reason)
	{
		case CSRoundEnd_TargetBombed: notice = "SFUI_Notice_Target_Bombed";
		case CSRoundEnd_BombDefused: notice = "SFUI_Notice_Bomb_Defused";
		case CSRoundEnd_HostagesRescued: notice = "SFUI_Notice_All_Hostages_Rescued";
		case CSRoundEnd_TargetSaved: notice = "SFUI_Notice_Target_Saved";
		case CSRoundEnd_HostagesNotRescued: notice = "SFUI_Notice_Hostages_Not_Rescued";
		default: notice = winner == CT ? "SFUI_Notice_CTs_Win" : "SFUI_Notice_Terrorists_Win";
	}
	Log("Team \"%s\" triggered \"%s\" (CT \"%d\") (T \"%d\")", winner == CT ? "CT" : "TERRORIST", notice, g_score[CT], g_score[T]);
	Log("World triggered \"Round_End\"");
	RequestFrame(ShowScores);

	if (g_over)
	{
		Log("Game Over: competitive mg_active %s score %d:%d after %d min", g_map, g_score[CT], g_score[T], (GetTime() - g_startedAt) / 60);
		PrintToChatAll("[5Stack] The map is over: CT %d - %d T", g_score[CT], g_score[T]);
	}
}

// Both teams start with new money and nothing carried over, as after a restart,
// so the game restarts and is given the score back.
public Action Timer_ChangeSides(Handle timer, bool swap)
{
	g_sideTimer = null;
	KeepRecords();
	if (swap)
	{
		SwapPlayers();
		int score = g_score[T];
		g_score[T] = g_score[CT];
		g_score[CT] = score;
		if (cv_halftimePause.BoolValue && g_rounds < MaxRounds())
		{
			g_halfPause = true;
		}
	}
	RestartGame(Restart_Side);
	return Plugin_Stop;
}

void SwapPlayers()
{
	for (int i = 1; i <= MaxClients; i++)
	{
		if (!IsClientInGame(i) || GetClientTeam(i) < T)
		{
			continue;
		}
		int team = GetClientTeam(i) == T ? CT : T;
		CS_SwitchTeam(i, team);
		if (IsPlayerAlive(i))
		{
			CS_UpdateClientModel(i);
		}
		LogTeam(i, team);
	}
}

void KeepRecords()
{
	for (int i = 1; i <= MaxClients; i++)
	{
		if (IsClientInGame(i))
		{
			g_kills[i] = GetClientFrags(i);
			g_deaths[i] = GetClientDeaths(i);
		}
	}
}

// The game's own count is left alone: SourceMod finds it by an offset that a
// game update moves. It overwrites this one as a round ends.
void ShowScores()
{
	for (int team = T; team <= CT; team++)
	{
		SetTeamScore(team, g_score[team]);
	}
}

// Whether the team that started as CT is on the other side by now.
bool SidesChanged()
{
	int max = MaxRounds();
	if (max <= 0 || (!cv_halftime.BoolValue && g_rounds < max))
	{
		return false;
	}
	if (g_rounds < max)
	{
		return g_rounds >= max / 2;
	}
	int overtime = OvertimeRounds();
	int number = (g_rounds - max) / overtime;
	bool second = (g_rounds - max) % overtime >= overtime / 2;
	return number % 2 == 0 ? !second : second;
}

void SideName(int team, char[] buffer, int length)
{
	ConVar name = (team == CT) != SidesChanged() ? cv_teamName1 : cv_teamName2;
	name.GetString(buffer, length);
	if (buffer[0] == '\0')
	{
		strcopy(buffer, length, team == CT ? "CT" : "TERRORIST");
	}
}

void LogTeamNames()
{
	char name[64];
	SideName(CT, name, sizeof(name));
	Log("Team playing \"CT\": %s", name);
	SideName(T, name, sizeof(name));
	Log("Team playing \"TERRORIST\": %s", name);
}

// ---- Warmup

public Action Command_WarmupStart(int args)
{
	g_warmup = true;
	g_live = false;
	g_over = false;
	ClearPauses();
	RestartGame(Restart_Warmup);
	return Plugin_Handled;
}

public Action Command_WarmupEnd(int args)
{
	if (g_warmup)
	{
		g_warmup = false;
		ApplyHeld();
	}
	return Plugin_Handled;
}

void Revive(int client, float after)
{
	CreateTimer(after, Timer_Revive, GetClientUserId(client), TIMER_FLAG_NO_MAPCHANGE);
}

public Action Timer_Revive(Handle timer, int userid)
{
	int client = GetClientOfUserId(userid);
	if (g_warmup && client != 0 && IsClientInGame(client) && !IsPlayerAlive(client) && GetClientTeam(client) >= T && GetEntProp(client, Prop_Send, "m_iClass") > 0)
	{
		CS_RespawnPlayer(client);
	}
	return Plugin_Stop;
}

// ---- Pauses

public Action Command_Pause(int args)
{
	if (!g_paused)
	{
		g_paused = true;
		Log("Match pause is enabled - mp_pause_match");
	}
	PrintToServer("The match pauses in freeze time");
	return Plugin_Handled;
}

public Action Command_Unpause(int args)
{
	g_halfPause = false;
	if (g_paused)
	{
		g_paused = false;
		Log("Match pause is disabled - mp_unpause_match");
	}
	return Plugin_Handled;
}

public Action Command_TimeoutCT(int args)
{
	g_timeoutWanted[CT] = g_live;
	return Plugin_Handled;
}

public Action Command_TimeoutT(int args)
{
	g_timeoutWanted[T] = g_live;
	return Plugin_Handled;
}

void HoldFreeze()
{
	GameRules_SetPropFloat("m_fRoundStartTime", GetGameTime() + g_freezeLeft);
}

public Action Timer_Tick(Handle timer)
{
	if (g_log == null)
	{
		return Plugin_Continue;
	}

	int money = MaxMoney();
	for (int i = 1; i <= MaxClients; i++)
	{
		if (IsClientInGame(i) && GetClientTeam(i) >= T && (g_warmup || GetEntProp(i, Prop_Send, "m_iAccount") > money))
		{
			SetEntProp(i, Prop_Send, "m_iAccount", money);
		}
	}

	if (g_warmup)
	{
		// The round stays at its beginning: buying is open, and whoever joins
		// is let in.
		GameRules_SetPropFloat("m_fRoundStartTime", GetGameTime());
		return Plugin_Continue;
	}

	if (g_live && !g_over && !g_freeze && !g_roundOver && g_restart == Restart_None)
	{
		CheckWalkover();
	}
	if (!g_freeze || g_restart != Restart_None)
	{
		return Plugin_Continue;
	}

	if (g_timeoutSide == 0 && !g_paused)
	{
		for (int team = T; team <= CT; team++)
		{
			if (g_timeoutWanted[team] && g_timeoutSide == 0)
			{
				g_timeoutWanted[team] = false;
				g_timeoutSide = team;
				g_timeoutEnds = GetGameTime() + cv_timeoutTime.FloatValue;
				Log("Match pause is enabled - TimeOut%ss", team == CT ? "CT" : "T");
			}
		}
	}
	else if (g_timeoutSide != 0 && GetGameTime() >= g_timeoutEnds)
	{
		Log("Match pause is disabled - TimeOut%ss", g_timeoutSide == CT ? "CT" : "T");
		g_timeoutSide = 0;
	}

	if (g_paused || g_timeoutSide != 0)
	{
		HoldFreeze();
	}
	else
	{
		g_freezeLeft = GameRules_GetPropFloat("m_fRoundStartTime") - GetGameTime();
	}
	return Plugin_Continue;
}

public Action Timer_Notice(Handle timer)
{
	if (g_warmup)
	{
		PrintHintTextToAll("WARMUP");
	}
	else if (g_freeze && g_timeoutSide != 0)
	{
		char name[64];
		SideName(g_timeoutSide, name, sizeof(name));
		PrintHintTextToAll("TIMEOUT: %s\n%d", name, RoundToCeil(g_timeoutEnds - GetGameTime()));
	}
	else if (g_freeze && g_paused)
	{
		PrintHintTextToAll("MATCH PAUSED");
	}
	return Plugin_Continue;
}

public Action Listener_Refuse(int client, const char[] command, int args)
{
	return client == 0 ? Plugin_Continue : Plugin_Handled;
}

// ---- Sides

public Action Command_SwapTeams(int args)
{
	SwapPlayers();
	RestartGame(g_warmup ? Restart_Warmup : Restart_New);
	if (g_warmup)
	{
		// The panel waits for the players to have moved, warmup or not.
		Log("World triggered \"Match_Start\" on \"%s\"", g_map);
	}
	return Plugin_Handled;
}

// ---- What players carry

public Action CS_OnBuyCommand(int client, const char[] weapon)
{
	return MaxMoney() <= 0 ? Plugin_Handled : Plugin_Continue;
}

public Action CS_OnCSWeaponDrop(int client, int weapon)
{
	if (g_warmup)
	{
		CreateTimer(0.1, Timer_RemoveWeapon, EntIndexToEntRef(weapon), TIMER_FLAG_NO_MAPCHANGE);
	}
	return Plugin_Continue;
}

public Action Timer_RemoveWeapon(Handle timer, int ref)
{
	int weapon = EntRefToEntIndex(ref);
	if (weapon > 0 && IsValidEntity(weapon) && GetEntPropEnt(weapon, Prop_Send, "m_hOwnerEntity") == -1)
	{
		RemoveEntity(weapon);
	}
	return Plugin_Stop;
}

public void Event_PlayerSpawn(Event event, const char[] name, bool dontBroadcast)
{
	RequestFrame(Frame_Spawned, event.GetInt("userid"));
}

void Frame_Spawned(int userid)
{
	int client = GetClientOfUserId(userid);
	if (client == 0 || !IsClientInGame(client) || !IsPlayerAlive(client))
	{
		return;
	}

	char pistol[32];
	(GetClientTeam(client) == CT ? cv_ctPistol : cv_tPistol).GetString(pistol, sizeof(pistol));
	if (pistol[0] == '\0')
	{
		StripWeapons(client);
	}
	if (!cv_giveC4.BoolValue)
	{
		int c4 = GetPlayerWeaponSlot(client, CS_SLOT_C4);
		if (c4 != -1)
		{
			RemovePlayerItem(client, c4);
			RemoveEntity(c4);
		}
	}
	if (cv_freeArmor.IntValue > 0)
	{
		SetEntProp(client, Prop_Send, "m_ArmorValue", 100);
		SetEntProp(client, Prop_Send, "m_bHasHelmet", cv_freeArmor.IntValue > 1);
	}
	if (g_loaded != null && g_freeze && g_restart == Restart_None)
	{
		PutBack(client);
	}
}

// All but the knife.
void StripWeapons(int client)
{
	int size = GetEntPropArraySize(client, Prop_Send, "m_hMyWeapons");
	int knife = GetPlayerWeaponSlot(client, CS_SLOT_KNIFE);
	for (int i = 0; i < size; i++)
	{
		int weapon = GetEntPropEnt(client, Prop_Send, "m_hMyWeapons", i);
		if (weapon > 0 && weapon != knife)
		{
			RemovePlayerItem(client, weapon);
			RemoveEntity(weapon);
		}
	}
	if (knife != -1)
	{
		EquipPlayerWeapon(client, knife);
	}
}

// ---- Round backups

bool BackupName(const char[] name)
{
	for (int i = 0; name[i] != '\0'; i++)
	{
		if (!IsCharAlpha(name[i]) && !IsCharNumeric(name[i]) && name[i] != '_' && name[i] != '-' && name[i] != '.')
		{
			return false;
		}
	}
	return name[0] != '\0' && name[0] != '.';
}

void BackupFile(char[] buffer, int length)
{
	char prefix[128];
	cv_backupFile.GetString(prefix, sizeof(prefix));
	FormatEx(buffer, length, "%s_round%02d.txt", prefix, g_rounds);
}

bool HasBackup()
{
	char file[160];
	char path[PLATFORM_MAX_PATH];
	BackupFile(file, sizeof(file));
	FormatEx(path, sizeof(path), DIR ... "/backup/%s", file);
	return BackupName(file) && FileExists(path);
}

void SaveBackup()
{
	char file[160];
	BackupFile(file, sizeof(file));
	if (!BackupName(file))
	{
		return;
	}

	KeyValues kv = Snapshot();
	char path[PLATFORM_MAX_PATH];
	FormatEx(path, sizeof(path), DIR ... "/backup/%s", file);
	kv.ExportToFile(path);
	delete kv;
}

KeyValues Snapshot()
{
	KeyValues kv = new KeyValues("SaveFile");
	kv.SetString("map", g_map);
	kv.SetNum("round", g_rounds);
	kv.SetNum("ct", g_score[CT]);
	kv.SetNum("t", g_score[T]);
	kv.SetNum("started", g_startedAt);
	for (int i = 1; i <= MaxClients; i++)
	{
		char key[64];
		if (!IsClientInGame(i) || GetClientTeam(i) < T || !BackupKey(i, key, sizeof(key)))
		{
			continue;
		}
		kv.JumpToKey(key, true);
		kv.SetNum("kills", GetClientFrags(i));
		kv.SetNum("deaths", GetClientDeaths(i));
		kv.SetNum("money", GetEntProp(i, Prop_Send, "m_iAccount"));
		kv.SetNum("armor", GetEntProp(i, Prop_Send, "m_ArmorValue"));
		kv.SetNum("helmet", GetEntProp(i, Prop_Send, "m_bHasHelmet"));
		kv.SetNum("defuser", GetEntProp(i, Prop_Send, "m_bHasDefuser"));
		kv.SetNum("dead", !IsPlayerAlive(i));
		SaveWeapons(i, kv);
		kv.Rewind();
	}
	return kv;
}

// A bot has no SteamID, and only plays on a server under test.
bool BackupKey(int client, char[] key, int length)
{
	if (IsFakeClient(client))
	{
		FormatEx(key, length, "bot_%N", client);
		return true;
	}
	return GetClientAuthId(client, AuthId_SteamID64, key, length);
}

void SaveWeapons(int client, KeyValues kv)
{
	int size = GetEntPropArraySize(client, Prop_Send, "m_hMyWeapons");
	int count = 0;
	for (int i = 0; i < size; i++)
	{
		int weapon = GetEntPropEnt(client, Prop_Send, "m_hMyWeapons", i);
		if (weapon <= 0)
		{
			continue;
		}
		char name[32];
		GetEntityClassname(weapon, name, sizeof(name));
		if (StrEqual(name, "weapon_knife") || StrEqual(name, "weapon_c4"))
		{
			continue;
		}
		int ammo = GetEntProp(weapon, Prop_Send, "m_iPrimaryAmmoType");
		int reserve = ammo >= 0 ? GetEntProp(client, Prop_Send, "m_iAmmo", _, ammo) : 0;
		char key[8];
		char value[64];
		FormatEx(key, sizeof(key), "w%d", count++);
		FormatEx(value, sizeof(value), "%s %d %d", name, GetEntProp(weapon, Prop_Send, "m_iClip1"), reserve);
		kv.SetString(key, value);
	}
}

void ReadScores()
{
	if (g_loaded == null)
	{
		return;
	}
	g_loaded.Rewind();
	g_rounds = g_loaded.GetNum("round");
	g_score[CT] = g_loaded.GetNum("ct");
	g_score[T] = g_loaded.GetNum("t");
	g_startedAt = g_loaded.GetNum("started", GetTime());
	g_live = true;
	g_over = false;
}

// What the backup, or the half that just ended, has for a player.
void PutBack(int client)
{
	char key[64];
	if (g_loaded != null && BackupKey(client, key, sizeof(key)))
	{
		g_loaded.Rewind();
		if (g_loaded.JumpToKey(key))
		{
			g_kills[client] = g_loaded.GetNum("kills");
			g_deaths[client] = g_loaded.GetNum("deaths");
			SetEntProp(client, Prop_Send, "m_iAccount", g_loaded.GetNum("money"));
			// Somebody who died keeps the money only.
			if (IsPlayerAlive(client) && g_loaded.GetNum("dead") == 0)
			{
				SetEntProp(client, Prop_Send, "m_ArmorValue", g_loaded.GetNum("armor"));
				SetEntProp(client, Prop_Send, "m_bHasHelmet", g_loaded.GetNum("helmet"));
				if (GetClientTeam(client) == CT)
				{
					SetEntProp(client, Prop_Send, "m_bHasDefuser", g_loaded.GetNum("defuser"));
				}
				GiveWeapons(client);
			}
			// Once is enough: they may have bought by the time they spawn again.
			g_loaded.DeleteThis();
		}
	}

	if (g_live && GetClientFrags(client) == 0 && GetClientDeaths(client) == 0)
	{
		SetEntProp(client, Prop_Data, "m_iFrags", g_kills[client]);
		SetEntProp(client, Prop_Data, "m_iDeaths", g_deaths[client]);
	}
}

void GiveWeapons(int client)
{
	int c4 = GetPlayerWeaponSlot(client, CS_SLOT_C4);
	StripWeapons(client);
	if (c4 != -1)
	{
		GivePlayerItem(client, "weapon_c4");
	}

	for (int i = 0; i < 16; i++)
	{
		char key[8];
		char value[64];
		char parts[3][32];
		FormatEx(key, sizeof(key), "w%d", i);
		g_loaded.GetString(key, value, sizeof(value));
		if (value[0] == '\0')
		{
			return;
		}
		if (ExplodeString(value, " ", parts, sizeof(parts), sizeof(parts[])) != 3)
		{
			continue;
		}
		int weapon = GivePlayerItem(client, parts[0]);
		if (weapon == -1)
		{
			continue;
		}
		int ammo = GetEntProp(weapon, Prop_Send, "m_iPrimaryAmmoType");
		if (StringToInt(parts[1]) >= 0)
		{
			SetEntProp(weapon, Prop_Send, "m_iClip1", StringToInt(parts[1]));
		}
		if (ammo >= 0)
		{
			SetEntProp(client, Prop_Send, "m_iAmmo", StringToInt(parts[2]), _, ammo);
		}
	}
}

// The round being played, as it began.
bool LoadBackup()
{
	char file[160];
	BackupFile(file, sizeof(file));
	return cv_backupAuto.BoolValue && ReadBackup(file);
}

bool ReadBackup(const char[] file)
{
	if (!BackupName(file))
	{
		return false;
	}
	char path[PLATFORM_MAX_PATH];
	FormatEx(path, sizeof(path), DIR ... "/backup/%s", file);
	KeyValues kv = new KeyValues("SaveFile");
	char map[PLATFORM_MAX_PATH];
	if (FileExists(path) && kv.ImportFromFile(path))
	{
		kv.GetString("map", map, sizeof(map));
	}
	if (!StrEqual(map, g_map))
	{
		delete kv;
		return false;
	}
	delete g_loaded;
	g_loaded = kv;
	return true;
}

public Action Command_LoadBackup(int args)
{
	char file[160];
	GetCmdArg(1, file, sizeof(file));
	if (!ReadBackup(file))
	{
		PrintToServer("Failed to load file: %s", file);
		return Plugin_Handled;
	}

	g_warmup = false;
	g_over = false;
	g_timeoutWanted[T] = false;
	g_timeoutWanted[CT] = false;
	g_timeoutSide = 0;
	RestartGame(Restart_Load);
	PrintToServer("Loading backup file: %s", file);
	return Plugin_Handled;
}

public Action Command_ListBackups(int args)
{
	char prefix[128];
	cv_backupFile.GetString(prefix, sizeof(prefix));
	StrCat(prefix, sizeof(prefix), "_round");

	int count = 0;
	char file[PLATFORM_MAX_PATH];
	FileType type;
	DirectoryListing list = OpenDirectory(DIR ... "/backup");
	while (list != null && list.GetNext(file, sizeof(file), type))
	{
		if (type == FileType_File && StrContains(file, prefix) == 0)
		{
			PrintToServer("%s", file);
			count++;
		}
	}
	delete list;
	PrintToServer("%d backup files", count);
	return Plugin_Handled;
}

// ---- What the panel asks

// One file for each: match-log.sh sends the log there, and removes the file when
// the panel no longer wants it.
public Action Command_AddLogAddress(int args)
{
	static int count;
	char address[1024];
	GetCmdArg(1, address, sizeof(address));
	if (StrContains(address, "http") != 0 || StrContains(address, "\"") != -1 || HasLogAddress(address))
	{
		return Plugin_Handled;
	}

	char path[PLATFORM_MAX_PATH];
	FormatEx(path, sizeof(path), DIR ... "/addresses/%d-%d", GetTime(), ++count);
	File file = OpenFile(path, "w");
	if (file != null)
	{
		file.WriteLine("%s", address);
		delete file;
	}
	return Plugin_Handled;
}

bool HasLogAddress(const char[] address, bool print = false)
{
	bool found = false;
	char name[PLATFORM_MAX_PATH];
	char path[PLATFORM_MAX_PATH];
	char line[1024];
	FileType type;
	DirectoryListing list = OpenDirectory(DIR ... "/addresses");
	while (list != null && list.GetNext(name, sizeof(name), type))
	{
		FormatEx(path, sizeof(path), DIR ... "/addresses/%s", name);
		File file = type == FileType_File ? OpenFile(path, "r") : null;
		if (file != null && file.ReadLine(line, sizeof(line)))
		{
			TrimString(line);
			if (print)
			{
				PrintToServer("%s", line);
			}
			found = found || StrEqual(line, address);
		}
		delete file;
	}
	delete list;
	return found;
}

public Action Command_ListLogAddresses(int args)
{
	HasLogAddress("", true);
	return Plugin_Handled;
}

public Action Command_Status(int args)
{
	PrintToServer("map : %s", g_map);
	PrintToServer("# userid slot \"name\" uniqueid");
	for (int i = 1; i <= MaxClients; i++)
	{
		if (!IsClientConnected(i))
		{
			continue;
		}
		char steam[32];
		if (IsFakeClient(i))
		{
			strcopy(steam, sizeof(steam), "BOT");
		}
		else if (!GetClientAuthId(i, AuthId_Steam3, steam, sizeof(steam), false))
		{
			strcopy(steam, sizeof(steam), "STEAM_ID_PENDING");
		}
		char player[MAX_NAME_LENGTH];
		GetClientName(i, player, sizeof(player));
		OneLine(player);
		PrintToServer("# %d %d \"%s\" %s 0", GetClientUserId(i), i, player, steam);
	}
	PrintToServer("#end");
	return Plugin_Handled;
}

// ---- Players in the log

public void OnClientConnected(int client)
{
	g_team[client] = 0;
	g_kills[client] = 0;
	g_deaths[client] = 0;
	g_blindUntil[client] = 0.0;
	for (int i = 1; i <= MaxClients; i++)
	{
		g_damage[i][client] = 0;
		g_damage[client][i] = 0;
	}

	char id[128];
	char address[64];
	PlayerId(client, id, sizeof(id));
	GetClientIP(client, address, sizeof(address), false);
	Log("\"%s<>\" connected, address \"%s\"", id, IsFakeClient(client) ? "none" : address);
}

public void OnClientPutInServer(int client)
{
	char id[128];
	PlayerId(client, id, sizeof(id));
	Log("\"%s<>\" entered the game", id);
}

public Action Event_PlayerDisconnect(Event event, const char[] name, bool dontBroadcast)
{
	int client = GetClientOfUserId(event.GetInt("userid"));
	if (client == 0)
	{
		return Plugin_Continue;
	}
	char id[128];
	char team[16];
	char reason[128];
	PlayerId(client, id, sizeof(id));
	TeamLabel(g_team[client], team, sizeof(team));
	event.GetString("reason", reason, sizeof(reason));
	Log("\"%s<%s>\" disconnected (reason \"%s\")", id, team, reason);
	return Plugin_Continue;
}

public void Event_PlayerTeam(Event event, const char[] name, bool dontBroadcast)
{
	int client = GetClientOfUserId(event.GetInt("userid"));
	if (client == 0 || event.GetBool("disconnect"))
	{
		return;
	}
	LogTeam(client, event.GetInt("team"));
	if (g_warmup)
	{
		Revive(client, 1.0);
	}
}

public void OnClientSayCommand_Post(int client, const char[] command, const char[] args)
{
	if (client == 0)
	{
		return;
	}
	char token[160];
	Token(client, token, sizeof(token));
	Log("%s %s \"%s\"", token, StrEqual(command, "say_team") ? "say_team" : "say", args);
}

bool Placed(int userid, int &client)
{
	client = GetClientOfUserId(userid);
	return client != 0 && IsClientInGame(client);
}

void ForgetHits()
{
	for (int i = 1; i <= MaxClients; i++)
	{
		g_blindUntil[i] = 0.0;
		for (int j = 1; j <= MaxClients; j++)
		{
			g_damage[i][j] = 0;
		}
	}
}

public void Event_PlayerHurt(Event event, const char[] name, bool dontBroadcast)
{
	int attacker;
	int victim;
	if (!Placed(event.GetInt("attacker"), attacker) || !Placed(event.GetInt("userid"), victim) || attacker == victim)
	{
		return;
	}

	static const char groups[][] = { "generic", "head", "chest", "stomach", "left arm", "right arm", "left leg", "right leg" };
	int group = event.GetInt("hitgroup");
	int damage = event.GetInt("dmg_health");
	char from[200];
	char to[200];
	char weapon[32];
	PlacedToken(attacker, from, sizeof(from));
	PlacedToken(victim, to, sizeof(to));
	event.GetString("weapon", weapon, sizeof(weapon));
	g_damage[attacker][victim] += damage;

	Log("%s attacked %s with \"%s\" (damage \"%d\") (damage_armor \"%d\") (health \"%d\") (armor \"%d\") (hitgroup \"%s\")",
		from, to, weapon, damage, event.GetInt("dmg_armor"), event.GetInt("health"), event.GetInt("armor"),
		group >= 0 && group < sizeof(groups) ? groups[group] : "generic");
}

public void Event_PlayerDeath(Event event, const char[] name, bool dontBroadcast)
{
	int attacker;
	int victim;
	if (!Placed(event.GetInt("userid"), victim))
	{
		return;
	}

	char to[200];
	char weapon[32];
	PlacedToken(victim, to, sizeof(to));
	event.GetString("weapon", weapon, sizeof(weapon));

	if (g_warmup)
	{
		Revive(victim, 2.0);
	}

	if (!Placed(event.GetInt("attacker"), attacker) || attacker == victim)
	{
		Log("%s committed suicide with \"%s\"", to, weapon[0] == '\0' ? "world" : weapon);
		return;
	}

	char from[200];
	PlacedToken(attacker, from, sizeof(from));
	Log("%s killed %s with \"%s\"%s", from, to, weapon, event.GetBool("headshot") ? " (headshot)" : "");

	char dead[160];
	Token(victim, dead, sizeof(dead));
	int most = 0;
	for (int i = 1; i <= MaxClients; i++)
	{
		if (i != attacker && IsClientInGame(i) && GetClientTeam(i) != GetClientTeam(victim) && g_damage[i][victim] > 40 && (most == 0 || g_damage[i][victim] > g_damage[most][victim]))
		{
			most = i;
		}
	}

	char helper[160];
	int flasher = g_blindBy[victim];
	if (most != 0)
	{
		Token(most, helper, sizeof(helper));
		Log("%s assisted killing %s", helper, dead);
	}
	if (flasher != 0 && flasher != attacker && flasher != most && g_blindUntil[victim] > GetGameTime() && IsClientInGame(flasher) && GetClientTeam(flasher) != GetClientTeam(victim))
	{
		Token(flasher, helper, sizeof(helper));
		Log("%s flash-assisted killing %s", helper, dead);
	}
}

public void Event_WeaponFire(Event event, const char[] name, bool dontBroadcast)
{
	char weapon[32];
	int client;
	event.GetString("weapon", weapon, sizeof(weapon));
	if ((!StrEqual(weapon, "flashbang") && !StrEqual(weapon, "hegrenade") && !StrEqual(weapon, "smokegrenade")) || !Placed(event.GetInt("userid"), client))
	{
		return;
	}
	char token[160];
	float at[3];
	Token(client, token, sizeof(token));
	GetClientAbsOrigin(client, at);
	Log("%s threw %s [%d %d %d]", token, weapon, RoundToNearest(at[0]), RoundToNearest(at[1]), RoundToNearest(at[2]));
}

public Action Event_Flashbang(Event event, const char[] name, bool dontBroadcast)
{
	g_flasher = event.GetInt("userid");
	return Plugin_Continue;
}

// The game says who was blinded and not by whom: the flashbang that went off in
// the same frame says that.
public void Event_PlayerBlind(Event event, const char[] name, bool dontBroadcast)
{
	RequestFrame(Frame_Blinded, event.GetInt("userid"));
}

void Frame_Blinded(int userid)
{
	int victim;
	int flasher;
	if (!Placed(userid, victim) || !Placed(g_flasher, flasher) || !IsPlayerAlive(victim))
	{
		return;
	}
	float duration = GetEntPropFloat(victim, Prop_Send, "m_flFlashDuration");
	g_blindBy[victim] = flasher;
	g_blindUntil[victim] = GetGameTime() + duration;
	char to[160];
	char from[160];
	Token(victim, to, sizeof(to));
	Token(flasher, from, sizeof(from));
	Log("%s blinded for %.2f by %s from flashbang entindex 0", to, duration, from);
}

public void Event_BombPlanted(Event event, const char[] name, bool dontBroadcast)
{
	int client;
	if (!Placed(event.GetInt("userid"), client))
	{
		return;
	}
	char token[160];
	Token(client, token, sizeof(token));
	Log("%s triggered \"Planted_The_Bomb\" at bombsite %s", token, NearA(client) ? "A" : "B");
}

bool NearA(int client)
{
	int manager = FindEntityByClassname(-1, "cs_player_manager");
	if (manager == -1)
	{
		return true;
	}
	float at[3];
	float a[3];
	float b[3];
	GetClientAbsOrigin(client, at);
	GetEntPropVector(manager, Prop_Send, "m_bombsiteCenterA", a);
	GetEntPropVector(manager, Prop_Send, "m_bombsiteCenterB", b);
	return GetVectorDistance(at, a) <= GetVectorDistance(at, b);
}

public void Event_BombDefused(Event event, const char[] name, bool dontBroadcast)
{
	int client;
	if (!Placed(event.GetInt("userid"), client))
	{
		return;
	}
	char token[160];
	Token(client, token, sizeof(token));
	Log("%s triggered \"Defused_The_Bomb\"", token);
}
