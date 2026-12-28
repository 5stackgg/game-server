// The match commands CS:GO has and Counter-Strike 1.6 does not, under the same
// names, and the match written to a log in the form CS:GO writes it in. The
// panel runs a match on this server the way it runs one on CS:GO.
// apps/match-css has the same for Counter-Strike: Source.

#include <amxmodx>
#include <cstrike>
#include <reapi>

#pragma semicolon 1
#pragma dynamic 32768

#define DIR "5stack-match"
#define PLAYERS 33
#define MAX_IDS 64
#define TASK_SETTLE 5100
#define TASK_PLACE 5200
#define MAX_MONEY 16000

const T = 1;
const CT = 2;

// Why the game is about to restart.
enum
{
	Restart_None,
	Restart_New,
	Restart_Warmup,
	Restart_Side,
	Restart_Load,
	Restart_Resume
};

// The game's own settings that this plugin holds at another value at times.
enum
{
	Held_FreezeTime,
	Held_BuyTime,
	Held_StartMoney,
	Held_MaxRounds,
	Held_Pausable,
	Held_RoundInfinite,
	Held_ForceRespawn,
	Held_JoinTime,
	Held_ItemTime,
	Held_Count
};

new const HELD_NAMES[Held_Count][] = {
	"mp_freezetime", "mp_buytime", "mp_startmoney", "mp_maxrounds", "pausable",
	"mp_round_infinite", "mp_forcerespawn", "mp_roundrespawn_time", "mp_item_staytime"
};

new g_held[Held_Count];
new Float:g_wanted[Held_Count];
new bool:g_settingHeld;

new cv_maxMoney;
new cv_ctPistol;
new cv_tPistol;
new cv_halftime;
new cv_halftimeDuration;
new cv_halftimePause;
new cv_clinch;
new cv_overtime;
new cv_overtimeRounds;
new cv_overtimeMoney;
new cv_teamName1;
new cv_teamName2;
new cv_backupAuto;
new cv_backupFile;
new cv_timeoutTime;
new cv_matchRestartDelay;

new g_map[64];
new g_log;
new g_clockBase;
new Float:g_gameBase;
new g_clockLead;

new bool:g_warmup;
new bool:g_live;
new bool:g_freeze;
new bool:g_roundOver;
new bool:g_commencing;
// Which teams had players as the round's freeze time ended.
new bool:g_present[4];
new bool:g_swap;
new g_restart;

new g_rounds;
new g_score[4];
new g_startedAt;

new bool:g_paused;
new bool:g_halfPause;
new bool:g_timeoutWanted[4];
new g_timeoutSide;
new Float:g_timeoutEnds;
new Float:g_freezeLeft;

new bool:g_loaded;
new g_loadedRound;
new g_loadedScore[4];
new g_loadedStart;
new g_loadedLosses[3];
new g_loadedPlayers[PLAYERS][512];

new g_team[PLAYERS];
new g_kills[PLAYERS];
new g_deaths[PLAYERS];
new bool:g_connectLogged[PLAYERS];
new bool:g_enterLogged[PLAYERS];
new Float:g_healthBefore[PLAYERS];
new Float:g_armorBefore[PLAYERS];
new g_hitBy[PLAYERS];
new g_hitWeapon[PLAYERS][32];

new g_ids[2][MAX_IDS];
new g_idCount[2];
new bool:g_lineupKnown[2];
new bool:g_firstIsCT = true;
new g_openSeats;
new g_seats;
// Asked for a team by the game, and without one yet.
new bool:g_choosing[PLAYERS];

public plugin_init()
{
	register_plugin("5Stack Match", "1.0.0", "5Stack.gg");

	for (new i = 0; i < Held_Count; i++)
	{
		g_held[i] = get_cvar_pointer(HELD_NAMES[i]);
		g_wanted[i] = get_pcvar_float(g_held[i]);
		hook_cvar_change(g_held[i], "OnHeldChanged");
	}

	cv_maxMoney = get_cvar_pointer("mp_maxmoney");
	cv_ctPistol = register_cvar("mp_ct_default_secondary", "weapon_usp");
	cv_tPistol = register_cvar("mp_t_default_secondary", "weapon_glock18");
	cv_halftime = register_cvar("mp_halftime", "0");
	cv_halftimeDuration = register_cvar("mp_halftime_duration", "15");
	cv_halftimePause = register_cvar("mp_halftime_pausematch", "0");
	cv_clinch = register_cvar("mp_match_can_clinch", "1");
	cv_overtime = register_cvar("mp_overtime_enable", "0");
	cv_overtimeRounds = register_cvar("mp_overtime_maxrounds", "6");
	cv_overtimeMoney = register_cvar("mp_overtime_startmoney", "10000");
	cv_teamName1 = register_cvar("mp_teamname_1", "");
	cv_teamName2 = register_cvar("mp_teamname_2", "");
	cv_backupAuto = register_cvar("mp_backup_round_auto", "0");
	cv_backupFile = register_cvar("mp_backup_round_file", "backup");
	cv_timeoutTime = register_cvar("mp_team_timeout_time", "30");
	cv_matchRestartDelay = register_cvar("mp_match_restart_delay", "300");
	hook_cvar_change(cv_ctPistol, "OnPistolChanged");
	hook_cvar_change(cv_tPistol, "OnPistolChanged");

	register_srvcmd("mp_restartgame", "Command_RestartGame");
	register_srvcmd("mp_warmup_start", "Command_WarmupStart");
	register_srvcmd("mp_warmup_end", "Command_WarmupEnd");
	register_srvcmd("mp_pause_match", "Command_Pause");
	register_srvcmd("mp_unpause_match", "Command_Unpause");
	register_srvcmd("mp_swapteams", "Command_SwapTeams");
	register_srvcmd("timeout_ct_start", "Command_TimeoutCT");
	register_srvcmd("timeout_terrorist_start", "Command_TimeoutT");
	register_srvcmd("mp_backup_restore_list_files", "Command_ListBackups");
	register_srvcmd("mp_backup_restore_load_file", "Command_LoadBackup");
	register_srvcmd("logaddress_add_http", "Command_AddLogAddress");
	register_srvcmd("logaddress_list_http", "Command_ListLogAddresses");
	register_srvcmd("kickid", "Command_Kick");
	register_srvcmd("fivestack_status", "Command_Status");
	register_srvcmd("fivestack_exec", "Command_Exec");
	register_srvcmd("fivestack_lineup", "Command_Lineup");
	register_clcmd("say", "Command_Say");
	register_clcmd("say_team", "Command_SayTeam");

	RegisterHookChain(RG_CSGameRules_RestartRound, "RestartRound_Pre", false);
	RegisterHookChain(RG_CSGameRules_RestartRound, "RestartRound_Post", true);
	RegisterHookChain(RG_CSGameRules_OnRoundFreezeEnd, "FreezeEnd_Post", true);
	RegisterHookChain(RG_RoundEnd, "RoundEnd_Pre", false);
	RegisterHookChain(RG_RoundEnd, "RoundEnd_Post", true);
	RegisterHookChain(RG_CBasePlayer_Spawn, "Spawn_Post", true);
	RegisterHookChain(RG_CBasePlayer_TakeDamage, "TakeDamage_Pre", false);
	RegisterHookChain(RG_CBasePlayer_TakeDamage, "TakeDamage_Post", true);
	RegisterHookChain(RG_CSGameRules_SendDeathMessage, "DeathMessage_Pre", false);
	RegisterHookChain(RG_PlayerBlind, "PlayerBlind_Post", true);
	RegisterHookChain(RG_ThrowHeGrenade, "ThrowHeGrenade_Post", true);
	RegisterHookChain(RG_ThrowFlashbang, "ThrowFlashbang_Post", true);
	RegisterHookChain(RG_ThrowSmokeGrenade, "ThrowSmokeGrenade_Post", true);
	RegisterHookChain(RG_PlantBomb, "PlantBomb_Post", true);
	RegisterHookChain(RG_CGrenade_DefuseBombEnd, "DefuseBombEnd_Post", true);
	RegisterHookChain(RG_ShowVGUIMenu, "ShowMenu_Pre", false);
	RegisterHookChain(RG_HandleMenu_ChooseTeam, "ChooseTeam_Pre", false);

	new const folders[][] = { DIR, DIR + "/log", DIR + "/addresses", DIR + "/backup" };
	for (new i = 0; i < sizeof(folders); i++)
	{
		if (!dir_exists(folders[i]))
		{
			mkdir(folders[i]);
		}
	}

	g_clockBase = get_systime();
	g_gameBase = get_gametime();

	get_mapname(g_map, charsmax(g_map));
	OpenLog();
	Log("Loading map ^"%s^"", g_map);
	Log("Started map ^"%s^"", g_map);

	// The panel tells by this that the server is no longer in the game it set up.
	set_pcvar_string(cv_backupFile, "backup");

	set_task(0.2, "Task_Tick", .flags = "b");
	set_task(1.0, "Task_Notice", .flags = "b");
}

public plugin_cfg()
{
	ApplyHeld();
	ApplyPistols();
}

// Plugins start anew on every map: the next one finds the settings as they were
// asked for.
public plugin_end()
{
	g_settingHeld = true;
	for (new i = 0; i < Held_Count; i++)
	{
		SetNumber(g_held[i], g_wanted[i]);
	}
	if (g_log)
	{
		fclose(g_log);
		g_log = 0;
	}
}

// ---- The log

public server_frame()
{
	// The system's clock counts whole seconds, so the largest lead it has over
	// the engine's is the one it has as a second begins.
	new lead = (get_systime() - g_clockBase) * 1000 - Elapsed();
	if (lead > g_clockLead)
	{
		g_clockLead = lead;
	}
}

// Milliseconds since the map started.
Elapsed()
{
	return floatround((get_gametime() - g_gameBase) * 1000.0);
}

Log(const format[], any:...)
{
	if (!g_log)
	{
		return;
	}

	static message[1024];
	vformat(message, charsmax(message), format, 2);
	OneLine(message);

	new day[32];
	new now = Elapsed() + g_clockLead;
	format_time(day, charsmax(day), "%m/%d/%Y - %H:%M:%S", g_clockBase + now / 1000);
	fprintf(g_log, "%s.%03d - %s^n", day, now % 1000, message);
	fflush(g_log);
}

OneLine(text[])
{
	for (new i = 0; text[i] != EOS; i++)
	{
		if (text[i] > 0 && text[i] < 32)
		{
			text[i] = ' ';
		}
	}
}

OpenLog()
{
	new path[96];
	formatex(path, charsmax(path), DIR + "/log/%d-%d.log", g_clockBase, random_num(1000, 9999));
	g_log = fopen(path, "w");

	new list = fopen(DIR + "/logs", "a");
	if (list)
	{
		fprintf(list, "%s^n", path[strlen(DIR + "/")]);
		fclose(list);
	}
}

TeamLabel(team, buffer[], length)
{
	new const labels[][] = { "Unassigned", "TERRORIST", "CT", "Spectator" };
	copy(buffer, length, labels[team >= 0 && team < sizeof(labels) ? team : 0]);
}

PlayerId(client, buffer[], length)
{
	new steam[40];
	SteamId(client, steam, charsmax(steam));
	formatex(buffer, length, "%n<%d><%s>", client, get_user_userid(client), steam);
}

SteamId(client, buffer[], length)
{
	if (is_user_bot(client))
	{
		copy(buffer, length, "BOT");
		return;
	}
	get_user_authid(client, buffer, length);
}

TeamOf(client)
{
	return is_user_connected(client) ? get_member(client, m_iTeam) : 0;
}

Token(client, buffer[], length)
{
	new id[128], team[16];
	LogTeam(client);
	PlayerId(client, id, charsmax(id));
	TeamLabel(g_team[client], team, charsmax(team));
	formatex(buffer, length, "^"%s<%s>^"", id, team);
}

PlacedToken(client, buffer[], length)
{
	new token[160], Float:at[3];
	Token(client, token, charsmax(token));
	get_entvar(client, var_origin, at);
	formatex(buffer, length, "%s [%d %d %d]", token, floatround(at[0]), floatround(at[1]), floatround(at[2]));
}

// The game has many ways to move a player and no single one to hear of them.
LogTeam(client)
{
	new team = TeamOf(client);
	if (team == g_team[client] || !g_enterLogged[client])
	{
		return;
	}

	new id[128], from[16], to[16];
	PlayerId(client, id, charsmax(id));
	TeamLabel(g_team[client], from, charsmax(from));
	TeamLabel(team, to, charsmax(to));
	g_team[client] = team;
	Log("^"%s^" switched from team <%s> to <%s>", id, from, to);
}

LogTeams()
{
	for (new i = 1; i <= MaxClients; i++)
	{
		if (is_user_connected(i))
		{
			LogTeam(i);
		}
	}
}

// ---- Settings held at another value

Float:HeldNow(which)
{
	switch (which)
	{
		case Held_FreezeTime:
			return g_warmup ? 0.0 : g_wanted[which];
		// CS:GO counts it in seconds, this game in minutes.
		case Held_BuyTime:
			return g_warmup ? -1.0 : g_wanted[which] >= 5.0 ? g_wanted[which] / 60.0 : g_wanted[which];
		case Held_StartMoney:
			return g_restart == Restart_Side && g_rounds >= MaxRounds() ? get_pcvar_float(cv_overtimeMoney) : g_wanted[which];
		// Either would end the map or stop the server on the game's own terms.
		case Held_MaxRounds, Held_Pausable:
			return 0.0;
		case Held_RoundInfinite:
			return g_warmup ? 1.0 : g_wanted[which];
		case Held_ForceRespawn:
			return g_warmup ? 2.0 : g_wanted[which];
		case Held_JoinTime:
			return g_warmup ? -1.0 : g_wanted[which];
		// Everybody keeps dying and dropping: the weapons would fill the map.
		case Held_ItemTime:
			return g_warmup ? 5.0 : g_wanted[which];
	}
	return g_wanted[which];
}

ApplyHeld()
{
	g_settingHeld = true;
	for (new i = 0; i < Held_Count; i++)
	{
		new Float:value = HeldNow(i);
		if (get_pcvar_float(g_held[i]) != value)
		{
			SetNumber(g_held[i], value);
		}
	}
	g_settingHeld = false;
}

SetNumber(cvar, Float:value)
{
	if (value == float(floatround(value)))
	{
		set_pcvar_num(cvar, floatround(value));
	}
	else
	{
		set_pcvar_float(cvar, value);
	}
}

public OnHeldChanged(cvar, const before[], const after[])
{
	if (g_settingHeld)
	{
		return;
	}
	for (new i = 0; i < Held_Count; i++)
	{
		if (g_held[i] == cvar)
		{
			g_wanted[i] = str_to_float(after);
		}
	}
	ApplyHeld();
}

public OnPistolChanged(cvar, const before[], const after[])
{
	ApplyPistols();
}

// The panel asks for the pistols of CS:GO, or for none.
ApplyPistols()
{
	new pistol[32];
	get_pcvar_string(cv_ctPistol, pistol, charsmax(pistol));
	set_cvar_string("mp_ct_default_weapons_secondary", pistol[0] == EOS ? "" : "usp");
	get_pcvar_string(cv_tPistol, pistol, charsmax(pistol));
	set_cvar_string("mp_t_default_weapons_secondary", pistol[0] == EOS ? "" : "glock18");
}

MaxRounds()
{
	return floatround(Float:g_wanted[Held_MaxRounds]);
}

MaxMoney()
{
	return min(get_pcvar_num(cv_maxMoney), MAX_MONEY);
}

// ---- The course of a map

ClearPauses()
{
	g_paused = false;
	g_halfPause = false;
	ClearTimeouts();
}

ClearTimeouts()
{
	g_timeoutWanted[T] = false;
	g_timeoutWanted[CT] = false;
	g_timeoutSide = 0;
}

ClearGame()
{
	g_rounds = 0;
	g_score[T] = 0;
	g_score[CT] = 0;
	arrayset(g_kills, 0, sizeof(g_kills));
	arrayset(g_deaths, 0, sizeof(g_deaths));
}

RestartGame(why, Float:after)
{
	g_restart = why;
	g_swap = false;
	set_member_game(m_flRestartRoundTime, get_gametime() + after);
	set_member_game(m_bRoundTerminating, true);
}

public Command_RestartGame()
{
	new argument[16];
	read_argv(1, argument, charsmax(argument));
	new seconds = min(str_to_num(argument), 60);
	if (seconds > 0)
	{
		RestartGame(Restart_New, float(seconds));
		Log("World triggered ^"Restart_Round_(%d_second%s)^"", seconds, seconds == 1 ? "" : "s");
	}
	return PLUGIN_HANDLED;
}

public RestartRound_Pre()
{
	if (g_restart == Restart_None)
	{
		// Somebody used the game's own command.
		if (get_member_game(m_bCompleteReset) && !g_commencing)
		{
			g_restart = Restart_New;
			Log("World triggered ^"Restart_Round_(1_second)^"");
		}
	}
	else
	{
		set_member_game(m_bCompleteReset, true);
	}
	g_commencing = false;

	// Both teams start with new money and nothing carried over, as after a
	// restart, so the game restarts and is given the score back.
	if (g_restart == Restart_Side)
	{
		KeepRecords();
		if (g_swap)
		{
			SwapPlayers();
			new score = g_score[T];
			g_score[T] = g_score[CT];
			g_score[CT] = score;
			g_halfPause = get_pcvar_num(cv_halftimePause) != 0 && g_rounds < MaxRounds();
		}
	}
	ApplyHeld();
}

public RestartRound_Post()
{
	new why = g_restart;
	g_restart = Restart_None;
	g_swap = false;
	g_freeze = true;
	g_roundOver = false;
	g_present[T] = false;
	g_present[CT] = false;

	if (why != Restart_None)
	{
		// Both teams are there as far as the game is concerned. Otherwise it
		// starts over once more to begin "scoring".
		set_member_game(m_bNeededPlayers, false);
		set_member_game(m_bGameStarted, true);
	}
	if (g_live && why != Restart_New && (Count(T) == 0 || Count(CT) == 0))
	{
		// A team is missing. Once it is back the game starts over, and the
		// round is played again from its saved state.
		set_member_game(m_bGameStarted, false);
	}

	switch (why)
	{
		case Restart_New:
		{
			ClearGame();
			g_live = !g_warmup;
			ClearTimeouts();
			g_startedAt = get_systime();
			g_loaded = false;
			Log("World triggered ^"Match_Start^" on ^"%s^"", g_map);
		}
		case Restart_Warmup:
		{
			ClearGame();
			g_loaded = false;
		}
		case Restart_Load:
		{
			ReadScores();
			Log("World triggered ^"Match_Reloaded^"");
		}
		case Restart_Resume:
		{
			ReadScores();
		}
	}

	ApplyHeld();
	if (g_live)
	{
		rg_update_teamscores(g_score[CT], g_score[T], false);
	}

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

	g_freezeLeft = float(get_member_game(m_iRoundTimeSecs));
	for (new i = 1; i <= MaxClients; i++)
	{
		if (Playing(i))
		{
			PutBack(i);
		}
	}
	// A replayed round has its backup, with players who may not be back yet.
	new bool:replayed = why == Restart_Load || why == Restart_Resume;
	if (g_live && get_pcvar_num(cv_backupAuto) && !(replayed && HasBackup()))
	{
		SaveBackup();
	}
}

bool:Playing(client)
{
	new team = TeamOf(client);
	return team == T || team == CT;
}

public FreezeEnd_Post()
{
	new bool:began = g_freeze;
	g_freeze = false;
	if (g_restart != Restart_None)
	{
		return;
	}
	g_loaded = false;
	if (!began || g_warmup)
	{
		return;
	}
	Log("World triggered ^"Round_Start^"");
	if (g_live)
	{
		g_present[T] = Count(T) > 0;
		g_present[CT] = Count(CT) > 0;
		new names[2][64];
		SideName(CT, names[0], charsmax(names[]));
		SideName(T, names[1], charsmax(names[]));
		client_print(0, print_chat, "[5Stack] %s %d - %d %s", names[0], g_score[CT], g_score[T], names[1]);
	}
}

OvertimeRounds()
{
	new rounds = get_pcvar_num(cv_overtimeRounds);
	return rounds > 1 ? rounds : 6;
}

// Half of a period: the regular rounds, or one overtime.
bool:AtPeriodHalf()
{
	new most = MaxRounds();
	if (g_rounds < most)
	{
		return get_pcvar_num(cv_halftime) != 0 && g_rounds == most / 2;
	}
	new overtime = OvertimeRounds();
	return (g_rounds - most) % overtime == overtime / 2;
}

bool:AtOvertimeStart()
{
	new most = MaxRounds();
	return g_rounds >= most && (g_rounds - most) % OvertimeRounds() == 0;
}

bool:MatchDecided()
{
	new length = MaxRounds();
	if (length <= 0)
	{
		return false;
	}

	new bool:tied = g_score[T] == g_score[CT];
	new bool:overtimes = get_pcvar_num(cv_overtime) != 0;
	new most = max(g_score[T], g_score[CT]);
	new played = g_rounds;
	new half = length / 2;
	if (g_rounds == length && tied && overtimes)
	{
		return false;
	}
	if (g_rounds > length)
	{
		new overtime = OvertimeRounds();
		new number = (g_rounds - length - 1) / overtime;
		played = g_rounds - length - number * overtime;
		half = length / 2 + number * (overtime / 2) + overtime / 2;
		length = overtime;
	}

	if (get_pcvar_num(cv_clinch) && most > half)
	{
		return true;
	}
	return played >= length && (!tied || !overtimes);
}

Count(team)
{
	new count = 0;
	for (new i = 1; i <= MaxClients; i++)
	{
		if (TeamOf(i) == team)
		{
			count++;
		}
	}
	return count;
}

// A team that leaves once the round is under way loses it. One that was gone
// before that gets the round again when it is back.
CheckWalkover()
{
	for (new side = T; side <= CT; side++)
	{
		new other = side == T ? CT : T;
		if (!g_present[side] || Count(side) > 0 || Count(other) == 0)
		{
			continue;
		}
		g_present[side] = false;
		new Float:delay = get_cvar_float("mp_round_restart_delay");
		rg_round_end(delay > 0.0 ? delay : 5.0, other == CT ? WINSTATUS_CTS : WINSTATUS_TERRORISTS,
			other == CT ? ROUND_CTS_WIN : ROUND_TERRORISTS_WIN, .trigger = true);
		// The game's own win reward, which ending the round by hand leaves out.
		new bool:bomb = get_member_game(m_bMapHasBombTarget);
		if (other == CT)
		{
			set_member_game(m_iAccountCT, get_member_game(m_iAccountCT)
				+ rg_get_account_rules(bomb ? RR_BOMB_DEFUSED : RR_CTS_WIN));
		}
		else
		{
			set_member_game(m_iAccountTerrorist, get_member_game(m_iAccountTerrorist)
				+ rg_get_account_rules(bomb ? RR_BOMB_EXPLODED : RR_TERRORISTS_WIN));
		}
		// Somebody back before the next round joins it, and the game does not
		// start over for them.
		set_member_game(m_bGameStarted, true);
		return;
	}
}

// No round goes to a team with nobody on it while the other team is there.
public RoundEnd_Pre(WinStatus:status, ScenarioEventEndRound:event, Float:delay)
{
	if (g_warmup || g_roundOver || !g_live || g_restart != Restart_None)
	{
		return HC_CONTINUE;
	}
	if (status != WINSTATUS_CTS && status != WINSTATUS_TERRORISTS)
	{
		return HC_CONTINUE;
	}
	new winner = status == WINSTATUS_CTS ? CT : T;
	new other = winner == CT ? T : CT;
	if (Count(winner) == 0 && Count(other) > 0)
	{
		SetHookChainArg(1, ATYPE_INTEGER, other == CT ? WINSTATUS_CTS : WINSTATUS_TERRORISTS);
		SetHookChainArg(2, ATYPE_INTEGER, other == CT ? ROUND_CTS_WIN : ROUND_TERRORISTS_WIN);
	}
	return HC_CONTINUE;
}

public RoundEnd_Post(WinStatus:status, ScenarioEventEndRound:event, Float:delay)
{
	if (event == ROUND_GAME_COMMENCE)
	{
		g_commencing = true;
	}
	if (g_warmup || g_roundOver || !g_live || g_restart != Restart_None)
	{
		return;
	}
	// Nothing counts once the match is decided.
	if (MatchDecided())
	{
		return;
	}

	// A team had nobody on it and has somebody again. The game starts over, so
	// the round is put back to how it began.
	if (event == ROUND_GAME_COMMENCE)
	{
		g_roundOver = true;
		if (LoadBackup())
		{
			g_restart = Restart_Resume;
		}
		return;
	}
	if (status != WINSTATUS_CTS && status != WINSTATUS_TERRORISTS)
	{
		return;
	}

	new winner = status == WINSTATUS_CTS ? CT : T;
	g_roundOver = true;
	g_rounds++;
	g_score[winner]++;

	new notice[48];
	switch (event)
	{
		case ROUND_TARGET_BOMB: notice = "SFUI_Notice_Target_Bombed";
		case ROUND_BOMB_DEFUSED: notice = "SFUI_Notice_Bomb_Defused";
		case ROUND_ALL_HOSTAGES_RESCUED: notice = "SFUI_Notice_All_Hostages_Rescued";
		case ROUND_TARGET_SAVED: notice = "SFUI_Notice_Target_Saved";
		case ROUND_HOSTAGE_NOT_RESCUED: notice = "SFUI_Notice_Hostages_Not_Rescued";
		default: copy(notice, charsmax(notice), winner == CT ? "SFUI_Notice_CTs_Win" : "SFUI_Notice_Terrorists_Win");
	}
	Log("Team ^"%s^" triggered ^"%s^" (CT ^"%d^") (T ^"%d^")", winner == CT ? "CT" : "TERRORIST", notice, g_score[CT], g_score[T]);
	Log("World triggered ^"Round_End^"");

	if (MatchDecided())
	{
		RestartAfter(get_pcvar_float(cv_matchRestartDelay));
		Log("Game Over: competitive mg_active %s score %d:%d after %d min", g_map, g_score[CT], g_score[T], (get_systime() - g_startedAt) / 60);
		client_print(0, print_chat, "[5Stack] The map is over: CT %d - %d T", g_score[CT], g_score[T]);
		return;
	}

	new bool:half = AtPeriodHalf();
	if (half || AtOvertimeStart())
	{
		g_restart = Restart_Side;
		g_swap = half;
		RestartAfter(get_pcvar_float(cv_halftimeDuration));
	}
}

RestartAfter(Float:seconds)
{
	set_member_game(m_flRestartRoundTime, get_gametime() + floatmax(seconds, 0.1));
}

SwapPlayers()
{
	rg_swap_all_players();
	LogTeams();
}

KeepRecords()
{
	for (new i = 1; i <= MaxClients; i++)
	{
		if (is_user_connected(i))
		{
			g_kills[i] = Kills(i);
			g_deaths[i] = get_member(i, m_iDeaths);
		}
	}
}

Kills(client)
{
	return floatround(Float:get_entvar(client, var_frags));
}

// Whether the team that started as CT is on the other side by now.
bool:SidesChanged()
{
	new most = MaxRounds();
	if (most <= 0 || (!get_pcvar_num(cv_halftime) && g_rounds < most))
	{
		return false;
	}
	if (g_rounds < most)
	{
		return g_rounds >= most / 2;
	}
	new overtime = OvertimeRounds();
	new number = (g_rounds - most) / overtime;
	new bool:second = (g_rounds - most) % overtime >= overtime / 2;
	return number % 2 == 0 ? !second : second;
}

SideName(team, buffer[], length)
{
	get_pcvar_string((team == CT) != SidesChanged() ? cv_teamName1 : cv_teamName2, buffer, length);
	if (buffer[0] == EOS)
	{
		copy(buffer, length, team == CT ? "CT" : "TERRORIST");
	}
}

LogTeamNames()
{
	new name[64];
	SideName(CT, name, charsmax(name));
	Log("Team playing ^"CT^": %s", name);
	SideName(T, name, charsmax(name));
	Log("Team playing ^"TERRORIST^": %s", name);
}

// ---- Warmup

public Command_WarmupStart()
{
	g_warmup = true;
	g_live = false;
	ClearPauses();
	RestartGame(Restart_Warmup, 1.0);
	return PLUGIN_HANDLED;
}

public Command_WarmupEnd()
{
	if (g_warmup)
	{
		g_warmup = false;
		ApplyHeld();
	}
	return PLUGIN_HANDLED;
}

// ---- Pauses

public Command_Pause()
{
	if (!g_paused)
	{
		g_paused = true;
		Log("Match pause is enabled - mp_pause_match");
	}
	server_print("The match pauses in freeze time");
	return PLUGIN_HANDLED;
}

public Command_Unpause()
{
	g_halfPause = false;
	if (g_paused)
	{
		g_paused = false;
		Log("Match pause is disabled - mp_unpause_match");
	}
	return PLUGIN_HANDLED;
}

public Command_TimeoutCT()
{
	g_timeoutWanted[CT] = g_live;
	return PLUGIN_HANDLED;
}

public Command_TimeoutT()
{
	g_timeoutWanted[T] = g_live;
	return PLUGIN_HANDLED;
}

Float:FreezeLeft()
{
	return Float:get_member_game(m_fRoundStartTime) + float(get_member_game(m_iRoundTimeSecs)) - get_gametime();
}

HoldFreeze()
{
	new Float:start = get_gametime() + g_freezeLeft - float(get_member_game(m_iRoundTimeSecs));
	set_member_game(m_fRoundStartTime, start);
	set_member_game(m_fRoundStartTimeReal, start);
}

public Task_Tick()
{
	LogTeams();

	if (g_warmup)
	{
		new money = MaxMoney();
		for (new i = 1; i <= MaxClients; i++)
		{
			if (Playing(i) && get_member(i, m_iAccount) != money)
			{
				rg_add_account(i, money, AS_SET);
			}
		}
		return;
	}
	if (g_live && !g_freeze && !g_roundOver && g_restart == Restart_None && !MatchDecided())
	{
		CheckWalkover();
	}
	if (!g_freeze || g_restart != Restart_None)
	{
		return;
	}

	if (g_timeoutSide == 0 && !g_paused)
	{
		for (new team = T; team <= CT; team++)
		{
			if (g_timeoutWanted[team] && g_timeoutSide == 0)
			{
				g_timeoutWanted[team] = false;
				g_timeoutSide = team;
				g_timeoutEnds = get_gametime() + get_pcvar_float(cv_timeoutTime);
				Log("Match pause is enabled - TimeOut%ss", team == CT ? "CT" : "T");
			}
		}
	}
	else if (g_timeoutSide != 0 && get_gametime() >= g_timeoutEnds)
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
		g_freezeLeft = FreezeLeft();
	}
}

public Task_Notice()
{
	if (g_warmup)
	{
		client_print(0, print_center, "WARMUP");
	}
	else if (g_freeze && g_timeoutSide != 0)
	{
		new name[64];
		SideName(g_timeoutSide, name, charsmax(name));
		client_print(0, print_center, "TIMEOUT: %s^r%d", name, floatround(g_timeoutEnds - get_gametime(), floatround_ceil));
		ShowFreeze();
	}
	else if (g_freeze && g_paused)
	{
		client_print(0, print_center, "MATCH PAUSED");
		ShowFreeze();
	}
}

// The clock on the screen runs by itself.
ShowFreeze()
{
	static message;
	if (!message)
	{
		message = get_user_msgid("RoundTime");
	}
	message_begin(MSG_ALL, message);
	write_short(max(floatround(g_freezeLeft), 0));
	message_end();
}

// ---- Sides

public Command_SwapTeams()
{
	SwapPlayers();
	RestartGame(g_warmup ? Restart_Warmup : Restart_New, 1.0);
	if (g_warmup)
	{
		// The panel waits for the players to have moved, warmup or not.
		Log("World triggered ^"Match_Start^" on ^"%s^"", g_map);
	}
	return PLUGIN_HANDLED;
}

// ---- Lineups
// apps/teams-sourcemod does the same for the Source games.

// fivestack_lineup <1|2> <CT|T> <open seats> <seats a side> <account id>...
// fivestack_lineup 0
public Command_Lineup()
{
	new arg[16];
	new lineup = read_argv_int(1) - 1;
	if (lineup != 0 && lineup != 1)
	{
		g_lineupKnown[0] = false;
		g_lineupKnown[1] = false;
		return PLUGIN_HANDLED;
	}
	if (read_argc() < 5)
	{
		return PLUGIN_HANDLED;
	}

	read_argv(2, arg, charsmax(arg));
	g_firstIsCT = bool:equal(arg, "CT") == (lineup == 0);
	g_openSeats = read_argv_int(3);
	g_seats = read_argv_int(4);

	g_idCount[lineup] = 0;
	for (new i = 5; i < read_argc() && g_idCount[lineup] < MAX_IDS; i++)
	{
		read_argv(i, arg, charsmax(arg));
		g_ids[lineup][g_idCount[lineup]++] = ParseNumber(arg);
	}
	g_lineupKnown[lineup] = true;

	// The two lineups come one after the other.
	remove_task(TASK_SETTLE);
	set_task(0.5, "Task_Settle", TASK_SETTLE);
	return PLUGIN_HANDLED;
}

// An account id can be past what a cell holds as a positive number. Both sides
// of the comparison wrap around in the same way.
ParseNumber(const text[])
{
	new number = 0;
	for (new i = 0; text[i] >= '0' && text[i] <= '9'; i++)
	{
		number = number * 10 + (text[i] - '0');
	}
	return number;
}

bool:PlacesTeams()
{
	return g_lineupKnown[0] && g_lineupKnown[1];
}

bool:IsHuman(client)
{
	return IsPlayer(client) && !is_user_bot(client) && !is_user_hltv(client);
}

bool:Placed(client)
{
	return TeamOf(client) == T || TeamOf(client) == CT;
}

AccountOf(client)
{
	new steam[40];
	get_user_authid(client, steam, charsmax(steam));
	if (!equal(steam, "STEAM_", 6) || steam[7] != ':' || steam[9] != ':')
	{
		return 0;
	}
	return ParseNumber(steam[10]) * 2 + (steam[8] - '0');
}

LineupOf(client)
{
	new account = AccountOf(client);
	for (new lineup = 0; account != 0 && lineup < 2; lineup++)
	{
		for (new i = 0; i < g_idCount[lineup]; i++)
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
SideOf(lineup, except = 0)
{
	new score = 0;
	for (new i = 1; i <= MaxClients; i++)
	{
		if (i == except || !IsHuman(i) || !Placed(i))
		{
			continue;
		}
		new other = LineupOf(i);
		if (other != -1)
		{
			score += (TeamOf(i) == CT) == (other == 0) ? 1 : -1;
		}
	}
	new bool:firstIsCT = score == 0 ? g_firstIsCT : score > 0;
	return firstIsCT == (lineup == 0) ? CT : T;
}

bool:IsFull(lineup, except)
{
	new playing = 0;
	for (new i = 1; i <= MaxClients; i++)
	{
		if (i != except && IsHuman(i) && Placed(i) && LineupOf(i) == lineup)
		{
			playing++;
		}
	}
	return playing >= g_seats;
}

// The team this player may join: 0 for whichever they like, 3 to watch.
TeamFor(client, bool:tell)
{
	new lineup = LineupOf(client);
	if (lineup == -1)
	{
		// Without an account yet, the panel sorts them out.
		if (g_openSeats > 0 || AccountOf(client) == 0)
		{
			return 0;
		}
		if (tell)
		{
			client_print(client, print_chat, "[5Stack] You can only watch this match");
		}
		return 3;
	}
	if (!Placed(client) && IsFull(lineup, client))
	{
		if (tell)
		{
			client_print(client, print_chat, "[5Stack] Your lineup already has %d playing", g_seats);
		}
		return 3;
	}
	return SideOf(lineup, client);
}

Put(client, team)
{
	// The game refuses the command while the class menu is open.
	set_member(client, m_iMenu, 0);
	if (team == 3)
	{
		// The living may only leave for the spectators in freeze time.
		if (is_user_alive(client))
		{
			user_silentkill(client);
		}
		engclient_cmd(client, "jointeam", "6");
		return;
	}
	engclient_cmd(client, "jointeam", team == CT ? "2" : "1");
	// The game allows one change a round.
	if (Placed(client) && TeamOf(client) != team)
	{
		rg_set_user_team(client, TeamName:team);
	}
}

public Task_Settle()
{
	if (!PlacesTeams())
	{
		return;
	}

	new sides[2];
	sides[0] = SideOf(0);
	sides[1] = SideOf(1);
	for (new i = 1; i <= MaxClients; i++)
	{
		if (!IsHuman(i))
		{
			continue;
		}
		if (!Placed(i))
		{
			if (g_choosing[i] && TeamOf(i) == 0)
			{
				PlaceLater(i);
			}
			continue;
		}

		new lineup = LineupOf(i);
		new team = lineup == -1 ? TeamFor(i, true) : sides[lineup];
		if (team != 0 && team != TeamOf(i))
		{
			Put(i, team);
		}
	}
}

PlaceLater(client)
{
	remove_task(TASK_PLACE + client);
	set_task(0.1, "Task_Place", TASK_PLACE + client);
}

public Task_Place(task)
{
	new client = task - TASK_PLACE;
	if (!PlacesTeams() || !IsHuman(client) || TeamOf(client) != 0)
	{
		return;
	}
	new team = TeamFor(client, true);
	if (team != 0)
	{
		Put(client, team);
	}
}

public ShowMenu_Pre(client, VGUIMenu:menu)
{
	if (menu != VGUI_Menu_Team || !IsHuman(client) || TeamOf(client) != 0)
	{
		return HC_CONTINUE;
	}
	g_choosing[client] = true;
	if (!PlacesTeams() || TeamFor(client, false) == 0)
	{
		return HC_CONTINUE;
	}
	// The game is still about to note that it asked.
	PlaceLater(client);
	return HC_SUPERCEDE;
}

public ChooseTeam_Pre(client, MenuChooseTeam:slot)
{
	if (!PlacesTeams() || !IsHuman(client) || slot == MenuChoose_Spec)
	{
		return HC_CONTINUE;
	}

	new team = TeamFor(client, true);
	if (team == 0 || _:slot == team)
	{
		return HC_CONTINUE;
	}
	if (team == TeamOf(client))
	{
		if (team == CT)
		{
			client_print(client, print_chat, "[5Stack] Your lineup plays as the Counter-Terrorists");
		}
		else if (team == T)
		{
			client_print(client, print_chat, "[5Stack] Your lineup plays as the Terrorists");
		}
		SetHookChainReturn(ATYPE_INTEGER, 0);
		return HC_SUPERCEDE;
	}
	if (team == 3)
	{
		team = _:MenuChoose_Spec;
	}
	SetHookChainArg(2, ATYPE_INTEGER, team);
	return HC_CONTINUE;
}

// ---- Round backups

public Spawn_Post(client)
{
	if (g_loaded && g_freeze && g_restart == Restart_None && is_user_alive(client) && Playing(client))
	{
		PutBack(client);
	}
}

bool:BackupName(const name[])
{
	for (new i = 0; name[i] != EOS; i++)
	{
		if (!isalnum(name[i]) && name[i] != '_' && name[i] != '-' && name[i] != '.')
		{
			return false;
		}
	}
	return name[0] != EOS && name[0] != '.';
}

BackupFile(buffer[], length)
{
	new prefix[128];
	get_pcvar_string(cv_backupFile, prefix, charsmax(prefix));
	formatex(buffer, length, "%s_round%02d.txt", prefix, g_rounds);
}

bool:HasBackup()
{
	new file[160], path[224];
	BackupFile(file, charsmax(file));
	formatex(path, charsmax(path), DIR + "/backup/%s", file);
	return BackupName(file) && file_exists(path);
}

// A line for the round, then one for each player:
//   id kills deaths money armor armor-type defuser shield [weapon clip reserve]...
SaveBackup()
{
	new file[160], path[224];
	BackupFile(file, charsmax(file));
	if (!BackupName(file))
	{
		return;
	}
	formatex(path, charsmax(path), DIR + "/backup/%s", file);
	new out = fopen(path, "w");
	if (!out)
	{
		return;
	}

	fprintf(out, "%s %d %d %d %d %d %d %d^n", g_map, g_rounds, g_score[CT], g_score[T], g_startedAt,
		get_member_game(m_iNumConsecutiveCTLoses), get_member_game(m_iNumConsecutiveTerroristLoses), get_member_game(m_iLoserBonus));
	for (new i = 1; i <= MaxClients; i++)
	{
		new key[64];
		if (!Playing(i) || !BackupKey(i, key, charsmax(key)))
		{
			continue;
		}
		new ArmorType:type;
		new armor = rg_get_user_armor(i, type);
		fprintf(out, "%s %d %d %d %d %d %d %d", key, Kills(i), get_member(i, m_iDeaths), get_member(i, m_iAccount),
			armor, _:type, get_member(i, m_bHasDefuser) ? 1 : 0, get_member(i, m_bOwnsShield) ? 1 : 0);

		new weapons[32], count;
		get_user_weapons(i, weapons, count);
		for (new j = 0; j < count; j++)
		{
			if (weapons[j] == CSW_KNIFE || weapons[j] == CSW_C4)
			{
				continue;
			}
			new name[32], clip, reserve;
			get_weaponname(weapons[j], name, charsmax(name));
			get_user_ammo(i, weapons[j], clip, reserve);
			fprintf(out, " %s %d %d", name, clip, reserve);
		}
		fprintf(out, "^n");
	}
	fclose(out);
}

// A bot has no SteamID, and only plays on a server under test.
bool:BackupKey(client, key[], length)
{
	if (is_user_bot(client))
	{
		formatex(key, length, "bot_%n", client);
		for (new i = 0; key[i] != EOS; i++)
		{
			if (key[i] == ' ' || key[i] == '^"')
			{
				key[i] = '_';
			}
		}
		return true;
	}
	get_user_authid(client, key, length);
	return is_user_authorized(client) != 0;
}

ReadScores()
{
	if (!g_loaded)
	{
		return;
	}
	g_rounds = g_loadedRound;
	g_score[CT] = g_loadedScore[CT];
	g_score[T] = g_loadedScore[T];
	g_startedAt = g_loadedStart;
	g_live = true;
	set_member_game(m_iNumConsecutiveCTLoses, g_loadedLosses[0]);
	set_member_game(m_iNumConsecutiveTerroristLoses, g_loadedLosses[1]);
	set_member_game(m_iLoserBonus, g_loadedLosses[2]);
}

Number(const text[], &at)
{
	new word[32];
	at = argparse(text, at, word, charsmax(word));
	return at == -1 ? 0 : str_to_num(word);
}

// What the backup, or the half that just ended, has for a player.
PutBack(client)
{
	new key[64], saved[64];
	if (g_loaded && BackupKey(client, key, charsmax(key)))
	{
		for (new i = 0; i < PLAYERS; i++)
		{
			new at = argparse(g_loadedPlayers[i], 0, saved, charsmax(saved));
			if (at != -1 && equal(saved, key))
			{
				PutBackPlayer(client, g_loadedPlayers[i], at);
				// Once is enough: they may have bought by the time they spawn again.
				g_loadedPlayers[i][0] = EOS;
				break;
			}
		}
	}

	if (g_live && (g_kills[client] || g_deaths[client]) && Kills(client) == 0 && get_member(client, m_iDeaths) == 0)
	{
		set_entvar(client, var_frags, float(g_kills[client]));
		cs_set_user_deaths(client, g_deaths[client]);
	}
}

PutBackPlayer(client, const saved[], at)
{
	g_kills[client] = Number(saved, at);
	g_deaths[client] = Number(saved, at);
	rg_add_account(client, Number(saved, at), AS_SET);
	if (!is_user_alive(client))
	{
		return;
	}

	new armor = Number(saved, at);
	rg_set_user_armor(client, armor, ArmorType:Number(saved, at));
	new bool:defuser = Number(saved, at) != 0;
	if (TeamOf(client) == CT && defuser != bool:get_member(client, m_bHasDefuser))
	{
		rg_give_defusekit(client, defuser);
	}
	new bool:shield = Number(saved, at) != 0;

	rg_remove_items_by_slot(client, PRIMARY_WEAPON_SLOT);
	rg_remove_items_by_slot(client, PISTOL_SLOT);
	rg_remove_items_by_slot(client, GRENADE_SLOT);
	if (shield)
	{
		rg_give_shield(client);
	}
	new name[32];
	while ((at = argparse(saved, at, name, charsmax(name))) != -1 && name[0] != EOS)
	{
		new clip = Number(saved, at);
		new reserve = Number(saved, at);
		new weapon = get_weaponid(name);
		if (!weapon || !rg_give_item(client, name))
		{
			continue;
		}
		if (clip >= 0 && weapon != CSW_HEGRENADE && weapon != CSW_FLASHBANG && weapon != CSW_SMOKEGRENADE)
		{
			rg_set_user_ammo(client, WeaponIdType:weapon, clip);
		}
		rg_set_user_bpammo(client, WeaponIdType:weapon, reserve);
	}
}

// The round being played, as it began.
bool:LoadBackup()
{
	new file[160];
	BackupFile(file, charsmax(file));
	return get_pcvar_num(cv_backupAuto) != 0 && ReadBackup(file);
}

bool:ReadBackup(const file[])
{
	new path[224], line[512], map[64];
	formatex(path, charsmax(path), DIR + "/backup/%s", file);
	if (!BackupName(file) || !file_exists(path))
	{
		return false;
	}
	new saved = fopen(path, "r");
	if (!saved)
	{
		return false;
	}

	fgets(saved, line, charsmax(line));
	trim(line);
	new at = argparse(line, 0, map, charsmax(map));
	if (at == -1 || !equali(map, g_map))
	{
		fclose(saved);
		return false;
	}
	g_loadedRound = Number(line, at);
	g_loadedScore[CT] = Number(line, at);
	g_loadedScore[T] = Number(line, at);
	g_loadedStart = Number(line, at);
	for (new i = 0; i < sizeof(g_loadedLosses); i++)
	{
		g_loadedLosses[i] = Number(line, at);
	}
	for (new i = 0; i < PLAYERS; i++)
	{
		g_loadedPlayers[i][0] = EOS;
		if (!feof(saved))
		{
			fgets(saved, g_loadedPlayers[i], charsmax(g_loadedPlayers[]));
			trim(g_loadedPlayers[i]);
		}
	}
	fclose(saved);
	g_loaded = true;
	return true;
}

public Command_LoadBackup()
{
	new file[160];
	read_argv(1, file, charsmax(file));
	if (!ReadBackup(file))
	{
		server_print("Failed to load file: %s", file);
		return PLUGIN_HANDLED;
	}

	g_warmup = false;
	ClearTimeouts();
	RestartGame(Restart_Load, 1.0);
	server_print("Loading backup file: %s", file);
	return PLUGIN_HANDLED;
}

public Command_ListBackups()
{
	new prefix[128], file[160], FileType:type, count;
	get_pcvar_string(cv_backupFile, prefix, charsmax(prefix));
	add(prefix, charsmax(prefix), "_round");

	new list = open_dir(DIR + "/backup", file, charsmax(file), type);
	if (list)
	{
		do
		{
			if (type == FileType_File && contain(file, prefix) == 0)
			{
				server_print("%s", file);
				count++;
			}
		}
		while (next_file(list, file, charsmax(file), type));
		close_dir(list);
	}
	server_print("%d backup files", count);
	return PLUGIN_HANDLED;
}

// ---- What the panel asks

// One file for each: match-log.sh sends the log there, and removes the file when
// the panel no longer wants it.
public Command_AddLogAddress()
{
	static count;
	new address[512];
	read_argv(1, address, charsmax(address));
	if (contain(address, "http") != 0 || contain(address, "^"") != -1 || HasLogAddress(address, false))
	{
		return PLUGIN_HANDLED;
	}

	new path[96];
	formatex(path, charsmax(path), DIR + "/addresses/%d-%d", get_systime(), ++count);
	new file = fopen(path, "w");
	if (file)
	{
		fprintf(file, "%s^n", address);
		fclose(file);
	}
	return PLUGIN_HANDLED;
}

bool:HasLogAddress(const address[], bool:print)
{
	new bool:found, name[64], path[128], line[512], FileType:type;
	new list = open_dir(DIR + "/addresses", name, charsmax(name), type);
	if (!list)
	{
		return false;
	}
	do
	{
		if (type != FileType_File)
		{
			continue;
		}
		formatex(path, charsmax(path), DIR + "/addresses/%s", name);
		new file = fopen(path, "r");
		if (!file)
		{
			continue;
		}
		fgets(file, line, charsmax(line));
		fclose(file);
		trim(line);
		if (print)
		{
			server_print("%s", line);
		}
		found = found || equal(line, address);
	}
	while (next_file(list, name, charsmax(name), type));
	close_dir(list);
	return found;
}

public Command_ListLogAddresses()
{
	HasLogAddress("", true);
	return PLUGIN_HANDLED;
}

public Command_Status()
{
	server_print("map : %s", g_map);
	server_print("# userid slot ^"name^" uniqueid");
	for (new i = 1; i <= MaxClients; i++)
	{
		if (!is_user_connected(i) && !is_user_connecting(i))
		{
			continue;
		}
		new steam[40];
		SteamId(i, steam, charsmax(steam));
		new player[MAX_NAME_LENGTH];
		get_user_name(i, player, charsmax(player));
		OneLine(player);
		server_print("# %d %d ^"%s^" %s 0", get_user_userid(i), i, player, steam);
	}
	server_print("#end");
	return PLUGIN_HANDLED;
}

public Command_Kick()
{
	new target[40], reason[128];
	read_argv(1, target, charsmax(target));
	read_argv(2, reason, charsmax(reason));
	for (new i = 1; i <= MaxClients; i++)
	{
		if ((is_user_connected(i) || is_user_connecting(i)) && get_user_userid(i) == str_to_num(target))
		{
			rh_drop_client(i, reason);
			break;
		}
	}
	return PLUGIN_HANDLED;
}

// RCON on this engine runs one command for each message. This runs several, and
// their answers go back in one.
public Command_Exec()
{
	new commands[512];
	read_args(commands, charsmax(commands));
	server_cmd("%s", commands);
	// A map change unloads this plugin, so it waits until this command is done.
	if (contain(commands, "changelevel") == -1)
	{
		server_exec();
	}
	return PLUGIN_HANDLED;
}

// ---- Players in the log

public client_connect(client)
{
	g_team[client] = 0;
	g_kills[client] = 0;
	g_deaths[client] = 0;
	g_hitBy[client] = 0;
	g_connectLogged[client] = false;
	g_enterLogged[client] = false;
	g_choosing[client] = false;
}

public client_authorized(client, const authid[])
{
	LogConnected(client);
	if (is_user_connected(client))
	{
		LogEntered(client);
	}
}

public client_putinserver(client)
{
	if (is_user_bot(client))
	{
		LogConnected(client);
	}
	if (g_connectLogged[client])
	{
		LogEntered(client);
	}
}

LogConnected(client)
{
	if (g_connectLogged[client])
	{
		return;
	}
	new id[128], address[64];
	g_connectLogged[client] = true;
	PlayerId(client, id, charsmax(id));
	get_user_ip(client, address, charsmax(address));
	Log("^"%s<>^" connected, address ^"%s^"", id, is_user_bot(client) ? "none" : address);
}

LogEntered(client)
{
	if (g_enterLogged[client])
	{
		return;
	}
	new id[128];
	g_enterLogged[client] = true;
	PlayerId(client, id, charsmax(id));
	Log("^"%s<>^" entered the game", id);
}

public client_disconnected(client, bool:drop, message[], maxlen)
{
	if (!g_connectLogged[client])
	{
		return;
	}
	new id[128], team[16];
	PlayerId(client, id, charsmax(id));
	TeamLabel(g_team[client], team, charsmax(team));
	Log("^"%s<%s>^" disconnected (reason ^"%s^")", id, team, message[0] == EOS ? "Disconnect" : message);
	g_connectLogged[client] = false;
	g_enterLogged[client] = false;
	g_team[client] = 0;
}

public Command_Say(client)
{
	LogSay(client, "say");
	return PLUGIN_CONTINUE;
}

public Command_SayTeam(client)
{
	LogSay(client, "say_team");
	return PLUGIN_CONTINUE;
}

LogSay(client, const command[])
{
	new text[192], token[160];
	read_args(text, charsmax(text));
	remove_quotes(text);
	if (text[0] == EOS || !is_user_connected(client))
	{
		return;
	}
	Token(client, token, charsmax(token));
	Log("%s %s ^"%s^"", token, command, text);
}

bool:IsPlayer(client)
{
	return client >= 1 && client <= MaxClients && is_user_connected(client);
}

public TakeDamage_Pre(victim, inflictor, attacker, Float:damage, type)
{
	g_hitBy[victim] = 0;
	if (!IsPlayer(attacker) || !IsPlayer(victim) || attacker == victim)
	{
		return;
	}

	new weapon[32];
	if (inflictor == attacker)
	{
		new id = get_user_weapon(attacker);
		if (id)
		{
			get_weaponname(id, weapon, charsmax(weapon));
			replace_string(weapon, charsmax(weapon), "weapon_", "");
		}
	}
	else if (!is_nullent(inflictor) && FClassnameIs(inflictor, "grenade"))
	{
		if (get_member(inflictor, m_Grenade_bIsC4))
		{
			return;
		}
		copy(weapon, charsmax(weapon), "hegrenade");
	}
	copy(g_hitWeapon[victim], charsmax(g_hitWeapon[]), weapon);
	g_healthBefore[victim] = Float:get_entvar(victim, var_health);
	g_armorBefore[victim] = Float:get_entvar(victim, var_armorvalue);
	g_hitBy[victim] = attacker;
}

public TakeDamage_Post(victim)
{
	LogHit(victim);
}

// Called as the damage is done, or as it kills: the hit comes before the kill.
LogHit(victim)
{
	new attacker = g_hitBy[victim];
	g_hitBy[victim] = 0;
	if (!attacker || !IsPlayer(attacker) || !IsPlayer(victim))
	{
		return;
	}

	new Float:health = floatmax(Float:get_entvar(victim, var_health), 0.0);
	new Float:armor = floatmax(Float:get_entvar(victim, var_armorvalue), 0.0);
	new damage = floatround(g_healthBefore[victim] - health);
	new armorDamage = floatround(g_armorBefore[victim] - armor);
	if (damage <= 0 && armorDamage <= 0)
	{
		return;
	}

	new const groups[][] = { "generic", "head", "chest", "stomach", "left arm", "right arm", "left leg", "right leg" };
	new group = equal(g_hitWeapon[victim], "hegrenade") ? 0 : get_member(victim, m_LastHitGroup);
	new from[200], to[200];
	PlacedToken(attacker, from, charsmax(from));
	PlacedToken(victim, to, charsmax(to));
	Log("%s attacked %s with ^"%s^" (damage ^"%d^") (damage_armor ^"%d^") (health ^"%d^") (armor ^"%d^") (hitgroup ^"%s^")",
		from, to, g_hitWeapon[victim], damage, armorDamage, floatround(health), floatround(armor),
		groups[group >= 0 && group < sizeof(groups) ? group : 0]);
}

public DeathMessage_Pre(killer, victim, assister, inflictor, const weapon[], DeathMessageFlags:flags, KillRarity:rarity)
{
	if (!IsPlayer(victim))
	{
		return;
	}
	LogHit(victim);

	new from[200], to[200], name[32];
	PlacedToken(victim, to, charsmax(to));
	copy(name, charsmax(name), equal(weapon, "grenade") ? "hegrenade" : weapon);
	new bool:bomb = inflictor > MaxClients && !is_nullent(inflictor) && FClassnameIs(inflictor, "grenade") && get_member(inflictor, m_Grenade_bIsC4);
	if (!IsPlayer(killer) || killer == victim || bomb)
	{
		Log("%s committed suicide with ^"%s^"", to, bomb ? "planted_c4" : name[0] == EOS || equal(name, "worldspawn") ? "world" : name);
		return;
	}

	new const marks[][] = { "headshot", "attackerblind", "noscope", "penetrated", "throughsmoke" };
	new how[96];
	for (new i = 0; i < sizeof(marks); i++)
	{
		if (_:rarity & (1 << i))
		{
			format(how, charsmax(how), "%s%s%s", how, how[0] == EOS ? "" : " ", marks[i]);
		}
	}
	if (rarity & KILLRARITY_INAIR)
	{
		format(how, charsmax(how), "%s%sattackerinair", how, how[0] == EOS ? "" : " ");
	}
	if (how[0] != EOS)
	{
		format(how, charsmax(how), " (%s)", how);
	}
	PlacedToken(killer, from, charsmax(from));
	Log("%s killed %s with ^"%s^"%s", from, to, name, how);

	if (IsPlayer(assister) && assister != killer && TeamOf(assister) != TeamOf(victim))
	{
		Token(assister, from, charsmax(from));
		Token(victim, to, charsmax(to));
		Log("%s %s killing %s", from, rarity & KILLRARITY_ASSISTEDFLASH ? "flash-assisted" : "assisted", to);
	}
}

public PlayerBlind_Post(victim, inflictor, attacker, Float:fadeTime, Float:fadeHold, alpha)
{
	if (!IsPlayer(victim) || !IsPlayer(attacker) || !is_user_alive(victim))
	{
		return;
	}
	new Float:duration = Float:get_member(victim, m_blindUntilTime) - get_gametime();
	if (duration <= 0.0)
	{
		return;
	}
	new to[160], from[160];
	Token(victim, to, charsmax(to));
	Token(attacker, from, charsmax(from));
	Log("%s blinded for %.2f by %s from flashbang entindex %d", to, duration, from, inflictor);
}

public ThrowHeGrenade_Post(client)
{
	LogThrow(client, "hegrenade");
}

public ThrowFlashbang_Post(client)
{
	LogThrow(client, "flashbang");
}

public ThrowSmokeGrenade_Post(client)
{
	LogThrow(client, "smokegrenade");
}

LogThrow(client, const grenade[])
{
	if (!IsPlayer(client))
	{
		return;
	}
	new token[160], Float:at[3];
	Token(client, token, charsmax(token));
	get_entvar(client, var_origin, at);
	Log("%s threw %s [%d %d %d]", token, grenade, floatround(at[0]), floatround(at[1]), floatround(at[2]));
}

public PlantBomb_Post(client)
{
	if (IsPlayer(client))
	{
		new token[160];
		Token(client, token, charsmax(token));
		Log("%s triggered ^"Planted_The_Bomb^"", token);
	}
}

public DefuseBombEnd_Post(bomb, client, bool:defused)
{
	if (defused && IsPlayer(client))
	{
		new token[160];
		Token(client, token, charsmax(token));
		Log("%s triggered ^"Defused_The_Bomb^"", token);
	}
}
