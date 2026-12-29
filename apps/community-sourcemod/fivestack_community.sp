/**
 * 5Stack Community
 *
 * What CS:S and CS:GO community servers tell the panel: what players write in
 * chat, and who plays with which numbers. The plugin leaves both as JSON files
 * in <game>/5stack-community, and community-report.sh sends them on in order.
 *
 *   <when>-<number>-chat.ini    lines that were written
 *   <when>-<number>-roster.ini  everybody's numbers at that moment
 *
 * <when> is the start of the map: of the rosters of one map only the last counts.
 *
 * The numbers are totals for one connection, so a report that is lost or sent
 * twice changes nothing. They follow the rules of the CS2 plugin: nothing in
 * warmup, nothing by or against bots.
 */

#include <sourcemod>
#include <sdktools>
#include <cstrike>
#undef REQUIRE_PLUGIN
#include <basecomm>
#define REQUIRE_PLUGIN

#pragma semicolon 1
#pragma newdecls required

#define VERSION "1.0.0"
#define DIR "5stack-community"
// The engine hands players any file they ask for, except a few
// kinds; .ini is one of those, and the reports have addresses in them.
#define PART DIR ... "/part.ini"
#define ROSTER_EVERY 20.0
#define CHAT_WAITING 200
#define DEPARTED_KEPT 64
#define DEPARTED_SECONDS 600
#define WEAPONS 48
// How long a new map may stay empty before its players count as gone.
#define LOADING_SECONDS 120

public Plugin myinfo =
{
	name = "5Stack Community",
	author = "5Stack.gg",
	description = "Sends chat and player stats of community servers to the panel",
	version = VERSION,
	url = "https://5stack.gg"
};

enum
{
	Kills, Deaths, Assists, Headshots, Damage, RoundsPlayed, RoundsWon, Mvps, Streak,
	BestStreak, Shots, Hits,
	HitsHead, HitsNeck, HitsChest, HitsStomach, HitsLeftArm, HitsRightArm, HitsLeftLeg, HitsRightLeg,
	DamageTaken, TeamDamage, HeDamage, MolotovDamage,
	FlashAssists, EnemiesFlashed, TeamFlashed, FlashDuration,
	KnifeKills, ZeusKills, HeKills, MolotovKills,
	NoScopeKills, ThruSmokeKills, ThruWallKills, BlindedKills,
	TeamKills, Suicides, BombPlants, BombDefuses, HostageRescues,
	Counters
};

// The panel's names, in the order above; the ones before BestStreak stand
// beside the stats and Streak is the plugin's own.
static const char g_names[Counters][] = {
	"kills", "deaths", "assists", "headshots", "damage", "rounds_played", "rounds_won", "mvps", "",
	"best_streak", "shots", "hits",
	"hits_head", "hits_neck", "hits_chest", "hits_stomach", "hits_left_arm", "hits_right_arm", "hits_left_leg", "hits_right_leg",
	"damage_taken", "team_damage", "he_damage", "molotov_damage",
	"flash_assists", "enemies_flashed", "team_flashed", "flash_duration_ms",
	"knife_kills", "zeus_kills", "he_kills", "molotov_kills",
	"no_scope_kills", "thru_smoke_kills", "thru_wall_kills", "blinded_kills",
	"team_kills", "suicides", "bomb_plants", "bomb_defuses", "hostage_rescues"
};

enum
{
	WeaponKills, WeaponHeadshots, WeaponShots, WeaponHits, WeaponDamage,
	WeaponCounters
};

static const char g_weaponNames[WeaponCounters][] = { "kills", "headshots", "shots", "hits", "damage" };

static const char g_firearms[][] = {
	"ak47", "aug", "awp", "bizon", "cz75a", "deagle", "elite", "famas", "fiveseven", "g3sg1", "galil",
	"galilar", "glock", "hkp2000", "m249", "m3", "m4a1", "m4a1_silencer", "mac10", "mag7", "mp5navy",
	"mp5sd", "mp7", "mp9", "negev", "nova", "p228", "p250", "p90", "revolver", "sawedoff", "scar20",
	"scout", "sg550", "sg552", "sg556", "ssg08", "tec9", "tmp", "ump45", "usp", "usp_silencer", "xm1014"
};

bool g_csgo;
int g_started;
int g_mapStarted;
bool g_betweenMaps;
int g_emptiedAt;
char g_emptied[PLATFORM_MAX_PATH];
StringMap g_isFirearm;
ArrayList g_chat;
ArrayList g_departed;
int g_file;
int g_lastSecond;
int g_inSecond;
// A name and a message in which every byte takes six.
#define MAX_LINE 2560

bool g_unwritable;

ConVar g_teammatesAreEnemies;
ConVar g_dmEnabled;
ConVar g_dmFreeForAll;

bool g_roundLive;
bool g_roundEnded;
bool g_roundMvp;

char g_conn[MAXPLAYERS + 1][48];
int g_count[MAXPLAYERS + 1][Counters];
int g_health[MAXPLAYERS + 1];
int g_spawnedOn[MAXPLAYERS + 1];
bool g_opposed[MAXPLAYERS + 1];
int g_hitTick[MAXPLAYERS + 1];
bool g_hitThisTick[MAXPLAYERS + 1][MAXPLAYERS + 1];
int g_dealt[MAXPLAYERS + 1][MAXPLAYERS + 1];
char g_weapon[MAXPLAYERS + 1][WEAPONS][24];
int g_weaponCount[MAXPLAYERS + 1][WEAPONS][WeaponCounters];

public void OnPluginStart()
{
	g_csgo = GetEngineVersion() == Engine_CSGO;
	g_started = GetTime();
	g_mapStarted = g_started;
	g_chat = new ArrayList(ByteCountToCells(MAX_LINE));
	g_departed = new ArrayList();
	g_isFirearm = new StringMap();
	for (int i = 0; i < sizeof(g_firearms); i++)
	{
		g_isFirearm.SetValue(g_firearms[i], true);
	}

	CreateDirectory(DIR, 511);

	HookEvent("player_spawn", Event_PlayerSpawn);
	HookEvent("player_team", Event_PlayerTeam);
	HookEvent("player_hurt", Event_PlayerHurt);
	HookEvent("player_death", Event_PlayerDeath);
	HookEvent("weapon_fire", Event_WeaponFire);
	HookEvent("round_start", Event_RoundStart);
	HookEvent("round_freeze_end", Event_FreezeEnd);
	HookEvent("round_end", Event_RoundEnd);
	HookEventEx("round_mvp", Event_Mvp);
	HookEvent("bomb_planted", Event_Planted);
	HookEvent("bomb_defused", Event_Defused);
	HookEvent("hostage_rescued", Event_Rescued);
	if (g_csgo)
	{
		HookEvent("player_blind", Event_Blind);
	}

	for (int i = 1; i <= MaxClients; i++)
	{
		if (IsClientConnected(i))
		{
			OnClientConnected(i);
		}
	}

	CreateTimer(1.0, Timer_Chat, _, TIMER_REPEAT);
	CreateTimer(ROSTER_EVERY, Timer_Roster, _, TIMER_REPEAT);
}

public void OnMapStart()
{
	g_mapStarted = GetTime();
}

// Everybody has just been disconnected, and most come back on the next map.
// They still count as playing, with the numbers they left with.
public void OnMapEnd()
{
	WriteChat();
	if (g_emptied[0] != '\0' && GetTime() - g_emptiedAt <= 1)
	{
		DeleteFile(g_emptied);
	}
	WriteRoster(true);
	g_betweenMaps = true;
}

public void OnConfigsExecuted()
{
	g_teammatesAreEnemies = FindConVar("mp_teammates_are_enemies");
	g_dmEnabled = FindConVar("cssdm_enabled");
	g_dmFreeForAll = FindConVar("cssdm_ffa_enabled");
	WriteRoster();
}

public void OnPluginEnd()
{
	WriteChat();
	WriteRoster();
}

// Players

public void OnClientConnected(int client)
{
	static int count;
	FormatEx(g_conn[client], sizeof(g_conn[]), "%d-%d-%d", g_started, GetTime(), ++count);
	g_health[client] = 0;
	g_spawnedOn[client] = 0;
	g_opposed[client] = false;
	g_hitTick[client] = 0;
	Unhurt(client);
	for (int i = 1; i <= MaxClients; i++)
	{
		g_dealt[i][client] = 0;
	}
	for (int i = 0; i < Counters; i++)
	{
		g_count[client][i] = 0;
	}
	for (int i = 0; i < WEAPONS; i++)
	{
		g_weapon[client][i][0] = '\0';
		for (int j = 0; j < WeaponCounters; j++)
		{
			g_weaponCount[client][i][j] = 0;
		}
	}
}

public void OnClientDisconnect(int client)
{
	char steam[24];
	if (!SteamId(client, steam, sizeof(steam)))
	{
		return;
	}

	DataPack left = new DataPack();
	char player[MAX_NAME_LENGTH];
	char ip[48];
	GetClientName(client, player, sizeof(player));
	GetClientIP(client, ip, sizeof(ip));
	left.WriteCell(GetTime());
	left.WriteString(steam);
	left.WriteString(g_conn[client]);
	left.WriteString(player);
	left.WriteString(ip);
	for (int i = 0; i < Counters; i++)
	{
		left.WriteCell(g_count[client][i]);
	}
	int weapons = 0;
	while (weapons < WEAPONS && g_weapon[client][weapons][0] != '\0')
	{
		weapons++;
	}
	left.WriteCell(weapons);
	for (int i = 0; i < weapons; i++)
	{
		left.WriteString(g_weapon[client][i]);
		for (int j = 0; j < WeaponCounters; j++)
		{
			left.WriteCell(g_weaponCount[client][i][j]);
		}
	}

	g_departed.Push(left);
	if (g_departed.Length > DEPARTED_KEPT)
	{
		ForgetDeparted();
	}
}

// An empty server goes to sleep and runs no timers, so the last player to
// leave is reported right here.
public void OnClientDisconnect_Post(int client)
{
	bool counted = g_conn[client][0] != '\0';
	g_conn[client][0] = '\0';
	if (counted && !AnyHuman())
	{
		WriteChat();
		g_emptied[0] = '\0';
		g_emptiedAt = GetTime();
		WriteRoster();
	}
}

bool AnyKnownHuman()
{
	char steam[24];
	for (int i = 1; i <= MaxClients; i++)
	{
		if (g_conn[i][0] != '\0' && IsClientConnected(i) && SteamId(i, steam, sizeof(steam)))
		{
			return true;
		}
	}
	return false;
}

bool AnyHuman()
{
	for (int i = 1; i <= MaxClients; i++)
	{
		if (g_conn[i][0] != '\0' && IsClientConnected(i) && !IsFakeClient(i))
		{
			return true;
		}
	}
	return false;
}

void ForgetDeparted()
{
	DataPack oldest = g_departed.Get(0);
	delete oldest;
	g_departed.Erase(0);
}

bool SteamId(int client, char[] steam, int length)
{
	return IsClientConnected(client) && !IsFakeClient(client) && GetClientAuthId(client, AuthId_SteamID64, steam, length, true);
}

bool Human(int client)
{
	return client > 0 && client <= MaxClients && IsClientInGame(client) && !IsFakeClient(client);
}

bool Warmup()
{
	return g_csgo && GameRules_GetProp("m_bWarmupPeriod") != 0;
}

bool FreeForAll()
{
	if (g_teammatesAreEnemies != null && g_teammatesAreEnemies.BoolValue)
	{
		return true;
	}
	return g_dmEnabled != null && g_dmEnabled.BoolValue && g_dmFreeForAll != null && g_dmFreeForAll.BoolValue;
}

bool Enemies(int one, int other)
{
	return one != other && (FreeForAll() || GetClientTeam(one) != GetClientTeam(other));
}

// Somebody human to play against.
bool Opposed(int client)
{
	int team = GetClientTeam(client);
	for (int i = 1; i <= MaxClients; i++)
	{
		if (i != client && Human(i) && GetClientTeam(i) > CS_TEAM_SPECTATOR && (GetClientTeam(i) != team || FreeForAll()))
		{
			return true;
		}
	}
	return false;
}

bool BotsPlay()
{
	for (int i = 1; i <= MaxClients; i++)
	{
		if (IsClientInGame(i) && IsFakeClient(i) && GetClientTeam(i) > CS_TEAM_SPECTATOR)
		{
			return true;
		}
	}
	return false;
}

// Weapons

void Weapon(char[] weapon, int length)
{
	if (StrContains(weapon, "weapon_") == 0)
	{
		strcopy(weapon, length, weapon[7]);
	}
	int off = StrContains(weapon, "_silencer_off");
	if (off != -1)
	{
		weapon[off + 9] = '\0';
	}
	if (StrContains(weapon, "knife") == 0 || StrEqual(weapon, "bayonet"))
	{
		strcopy(weapon, length, "knife");
	}
}

// CS:GO builds some guns on the class of another and may name that one.
void InHand(int client, char[] weapon, int length)
{
	if (!g_csgo)
	{
		return;
	}
	int item = GetEntPropEnt(client, Prop_Send, "m_hActiveWeapon");
	if (item == -1)
	{
		return;
	}
	int index = GetEntProp(item, Prop_Send, "m_iItemDefinitionIndex");
	if (index == 60 && StrEqual(weapon, "m4a1"))
	{
		strcopy(weapon, length, "m4a1_silencer");
	}
	else if (index == 61 && StrEqual(weapon, "hkp2000"))
	{
		strcopy(weapon, length, "usp_silencer");
	}
	else if (index == 63 && StrEqual(weapon, "p250"))
	{
		strcopy(weapon, length, "cz75a");
	}
	else if (index == 64 && StrEqual(weapon, "deagle"))
	{
		strcopy(weapon, length, "revolver");
	}
	else if (index == 23 && StrEqual(weapon, "mp7"))
	{
		strcopy(weapon, length, "mp5sd");
	}
}

void EventWeapon(Event event, int client, char[] weapon, int length)
{
	event.GetString("weapon", weapon, length);
	Weapon(weapon, length);
	InHand(client, weapon, length);
}

bool Firearm(const char[] weapon)
{
	bool known;
	return g_isFirearm.GetValue(weapon, known);
}

void AddWeapon(int client, const char[] weapon, int counter, int amount)
{
	if (weapon[0] == '\0')
	{
		return;
	}
	for (int i = 0; i < WEAPONS; i++)
	{
		if (g_weapon[client][i][0] == '\0')
		{
			strcopy(g_weapon[client][i], sizeof(g_weapon[][]), weapon);
		}
		if (StrEqual(g_weapon[client][i], weapon))
		{
			g_weaponCount[client][i][counter] += amount;
			return;
		}
	}
}

// Numbers

public void Event_PlayerSpawn(Event event, const char[] name, bool dontBroadcast)
{
	int client = GetClientOfUserId(event.GetInt("userid"));
	if (client != 0)
	{
		g_spawnedOn[client] = GetClientTeam(client);
		Unhurt(client);
	}
}

void Unhurt(int client)
{
	for (int i = 1; i <= MaxClients; i++)
	{
		g_dealt[client][i] = 0;
	}
}

public void Event_PlayerTeam(Event event, const char[] name, bool dontBroadcast)
{
	int client = GetClientOfUserId(event.GetInt("userid"));
	if (client != 0)
	{
		g_spawnedOn[client] = 0;
	}
}

// The damage in the events goes past what the victim had left, and mode
// plugins hand health out, so what everybody has is read every frame.
public void OnGameFrame()
{
	for (int i = 1; i <= MaxClients; i++)
	{
		if (IsClientInGame(i))
		{
			g_health[i] = IsPlayerAlive(i) ? GetClientHealth(i) : 0;
		}
	}
}

public void Event_PlayerHurt(Event event, const char[] name, bool dontBroadcast)
{
	int victim = GetClientOfUserId(event.GetInt("userid"));
	if (victim == 0 || !IsClientInGame(victim))
	{
		return;
	}

	int damage = event.GetInt("dmg_health");
	int had = g_health[victim];
	int left = event.GetInt("health");
	g_health[victim] = left > 0 ? left : 0;
	if (had > 0 && damage > had)
	{
		damage = had;
	}

	int attacker = GetClientOfUserId(event.GetInt("attacker"));
	if (Warmup() || !Human(attacker) || !Human(victim))
	{
		return;
	}
	if (!Enemies(attacker, victim))
	{
		if (!FreeForAll())
		{
			g_count[attacker][TeamDamage] += damage;
		}
		return;
	}

	char weapon[32];
	EventWeapon(event, attacker, weapon, sizeof(weapon));
	if (Firearm(weapon) && !BotsPlay() && FirstHit(attacker, victim))
	{
		g_count[attacker][Hits]++;
		AddWeapon(attacker, weapon, WeaponHits, 1);
		switch (event.GetInt("hitgroup"))
		{
			case 1: g_count[attacker][HitsHead]++;
			case 2: g_count[attacker][HitsChest]++;
			case 3: g_count[attacker][HitsStomach]++;
			case 4: g_count[attacker][HitsLeftArm]++;
			case 5: g_count[attacker][HitsRightArm]++;
			case 6: g_count[attacker][HitsLeftLeg]++;
			case 7: g_count[attacker][HitsRightLeg]++;
			case 8: g_count[attacker][HitsNeck]++;
		}
	}

	g_dealt[victim][attacker] += damage;
	g_count[attacker][Damage] += damage;
	g_count[victim][DamageTaken] += damage;
	AddWeapon(attacker, weapon, WeaponDamage, damage);
	if (StrEqual(weapon, "hegrenade"))
	{
		g_count[attacker][HeDamage] += damage;
	}
	else if (StrEqual(weapon, "inferno") || StrEqual(weapon, "molotov"))
	{
		g_count[attacker][MolotovDamage] += damage;
	}
}

// A shotgun's pellets are one shot and one hit.
bool FirstHit(int attacker, int victim)
{
	int tick = GetGameTickCount();
	if (g_hitTick[attacker] != tick)
	{
		g_hitTick[attacker] = tick;
		for (int i = 1; i <= MaxClients; i++)
		{
			g_hitThisTick[attacker][i] = false;
		}
	}
	bool first = !g_hitThisTick[attacker][victim];
	g_hitThisTick[attacker][victim] = true;
	return first;
}

public void Event_PlayerDeath(Event event, const char[] name, bool dontBroadcast)
{
	int victim = GetClientOfUserId(event.GetInt("userid"));
	if (victim == 0 || !IsClientInGame(victim) || Warmup())
	{
		return;
	}

	int attacker = GetClientOfUserId(event.GetInt("attacker"));
	bool suicide = attacker == 0 || attacker == victim || !IsClientInGame(attacker);

	g_count[victim][Streak] = 0;
	if (!suicide && IsFakeClient(attacker))
	{
		return;
	}
	g_count[victim][Deaths]++;
	if (suicide)
	{
		char how[32];
		event.GetString("weapon", how, sizeof(how));
		// The bomb has no attacker, and dying to it is no suicide.
		if (attacker == victim || StrContains(how, "planted_c4") == -1)
		{
			g_count[victim][Suicides]++;
		}
		return;
	}
	if (IsFakeClient(victim))
	{
		return;
	}
	if (!Enemies(attacker, victim))
	{
		g_count[attacker][TeamKills]++;
		return;
	}

	char weapon[32];
	EventWeapon(event, attacker, weapon, sizeof(weapon));
	g_count[attacker][Kills]++;
	if (++g_count[attacker][Streak] > g_count[attacker][BestStreak])
	{
		g_count[attacker][BestStreak] = g_count[attacker][Streak];
	}
	AddWeapon(attacker, weapon, WeaponKills, 1);
	if (event.GetBool("headshot"))
	{
		g_count[attacker][Headshots]++;
		AddWeapon(attacker, weapon, WeaponHeadshots, 1);
	}

	if (StrEqual(weapon, "knife"))
	{
		g_count[attacker][KnifeKills]++;
	}
	else if (StrEqual(weapon, "taser"))
	{
		g_count[attacker][ZeusKills]++;
	}
	else if (StrEqual(weapon, "hegrenade"))
	{
		g_count[attacker][HeKills]++;
	}
	else if (StrEqual(weapon, "inferno") || StrEqual(weapon, "molotov"))
	{
		g_count[attacker][MolotovKills]++;
	}

	if (!g_csgo)
	{
		int helper = MostDamage(victim, attacker);
		if (helper != 0)
		{
			g_count[helper][Assists]++;
		}
		return;
	}
	g_count[attacker][NoScopeKills] += event.GetBool("noscope") ? 1 : 0;
	g_count[attacker][ThruSmokeKills] += event.GetBool("thrusmoke") ? 1 : 0;
	g_count[attacker][ThruWallKills] += event.GetInt("penetrated") > 0 ? 1 : 0;
	g_count[attacker][BlindedKills] += event.GetBool("attackerblind") ? 1 : 0;

	int assister = GetClientOfUserId(event.GetInt("assister"));
	if (Human(assister) && assister != attacker && Enemies(assister, victim))
	{
		g_count[assister][event.GetBool("assistedflash") ? FlashAssists : Assists]++;
	}
}

// CS:S names no assister. CS:GO gives the assist to who did more than 40.
int MostDamage(int victim, int killer)
{
	int most = 0;
	for (int i = 1; i <= MaxClients; i++)
	{
		if (i != killer && g_dealt[victim][i] > 40 && Human(i) && Enemies(i, victim) && (most == 0 || g_dealt[victim][i] > g_dealt[victim][most]))
		{
			most = i;
		}
	}
	return most;
}

public void Event_WeaponFire(Event event, const char[] name, bool dontBroadcast)
{
	int client = GetClientOfUserId(event.GetInt("userid"));
	if (!Human(client) || Warmup() || BotsPlay())
	{
		return;
	}
	char weapon[32];
	EventWeapon(event, client, weapon, sizeof(weapon));
	if (Firearm(weapon))
	{
		g_count[client][Shots]++;
		AddWeapon(client, weapon, WeaponShots, 1);
	}
}

public void Event_Blind(Event event, const char[] name, bool dontBroadcast)
{
	int victim = GetClientOfUserId(event.GetInt("userid"));
	int flasher = GetClientOfUserId(event.GetInt("attacker"));
	float duration = event.GetFloat("blind_duration");
	if (Warmup() || duration <= 1.0 || !Human(victim) || !Human(flasher) || !IsPlayerAlive(victim))
	{
		return;
	}
	if (Enemies(flasher, victim))
	{
		g_count[flasher][EnemiesFlashed]++;
		g_count[flasher][FlashDuration] += RoundToNearest(duration * 1000.0);
	}
	else if (!FreeForAll())
	{
		g_count[flasher][TeamFlashed]++;
	}
}

public void Event_RoundStart(Event event, const char[] name, bool dontBroadcast)
{
	NewRound(false);
}

// Only a round whose freeze time ended outside warmup is one.
public void Event_FreezeEnd(Event event, const char[] name, bool dontBroadcast)
{
	NewRound(!Warmup());
}

void NewRound(bool live)
{
	g_roundLive = live;
	g_roundEnded = false;
	g_roundMvp = false;
	for (int i = 1; i <= MaxClients; i++)
	{
		g_opposed[i] = false;
	}
}

public void Event_RoundEnd(Event event, const char[] name, bool dontBroadcast)
{
	int winner = event.GetInt("winner");
	bool counts = g_roundLive && !g_roundEnded && !Warmup();
	g_roundEnded = g_roundEnded || counts;

	for (int i = 1; i <= MaxClients; i++)
	{
		if (counts && Human(i) && GetClientTeam(i) > CS_TEAM_SPECTATOR && Opposed(i))
		{
			g_opposed[i] = true;
			if (g_spawnedOn[i] == GetClientTeam(i))
			{
				g_count[i][RoundsPlayed]++;
				if (GetClientTeam(i) == winner)
				{
					g_count[i][RoundsWon]++;
				}
			}
		}
		g_spawnedOn[i] = 0;
	}
}

public void Event_Mvp(Event event, const char[] name, bool dontBroadcast)
{
	int client = GetClientOfUserId(event.GetInt("userid"));
	if (!Human(client) || Warmup() || !g_roundLive || g_roundMvp || !(g_opposed[client] || Opposed(client)))
	{
		return;
	}
	g_roundMvp = true;
	g_count[client][Mvps]++;
}

public void Event_Planted(Event event, const char[] name, bool dontBroadcast)
{
	Objective(event, BombPlants);
}

public void Event_Defused(Event event, const char[] name, bool dontBroadcast)
{
	Objective(event, BombDefuses);
}

public void Event_Rescued(Event event, const char[] name, bool dontBroadcast)
{
	Objective(event, HostageRescues);
}

void Objective(Event event, int counter)
{
	int client = GetClientOfUserId(event.GetInt("userid"));
	if (Human(client) && !Warmup() && Opposed(client))
	{
		g_count[client][counter]++;
	}
}

// Chat

// Not called for a line another plugin stopped, a muted player's included.
public void OnClientSayCommand_Post(int client, const char[] command, const char[] args)
{
	if (args[0] == '\0' || args[0] == '/' || !Human(client))
	{
		return;
	}
	if (GetFeatureStatus(FeatureType_Native, "BaseComm_IsClientGagged") == FeatureStatus_Available && BaseComm_IsClientGagged(client))
	{
		return;
	}
	char steam[24];
	if (!SteamId(client, steam, sizeof(steam)))
	{
		return;
	}
	if (g_chat.Length >= CHAT_WAITING)
	{
		return;
	}

	// The panel tells a line sent twice from the same words said twice by the
	// time, so no two lines have the same one.
	int now = GetTime();
	if (now <= g_lastSecond)
	{
		now = g_lastSecond;
		if (++g_inSecond > 999)
		{
			now++;
			g_inSecond = 0;
		}
	}
	else
	{
		g_inSecond = 0;
	}
	g_lastSecond = now;

	char player[MAX_NAME_LENGTH];
	char playerJson[MAX_NAME_LENGTH * 6];
	char message[256];
	char messageJson[1536];
	GetClientName(client, player, sizeof(player));
	strcopy(message, sizeof(message), args);
	Json(player, playerJson, sizeof(playerJson));
	Json(message, messageJson, sizeof(messageJson));

	char line[MAX_LINE];
	FormatEx(line, sizeof(line), "{\"steam_id\":\"%s\",\"name\":\"%s\",\"team\":%s,\"at\":%d%03d,\"message\":\"%s\"}",
		steam, playerJson, StrEqual(command, "say_team") ? "true" : "false", now, g_inSecond, messageJson);
	g_chat.PushString(line);
}

public Action Timer_Chat(Handle timer)
{
	WriteChat();
	return Plugin_Continue;
}

void WriteChat()
{
	if (g_chat.Length == 0)
	{
		return;
	}

	char path[PLATFORM_MAX_PATH];
	File file = Report("chat", path, sizeof(path));
	if (file == null)
	{
		return;
	}

	char line[MAX_LINE];
	int lines = g_chat.Length < 50 ? g_chat.Length : 50;
	file.WriteString("{\"lines\":[", false);
	for (int i = 0; i < lines; i++)
	{
		g_chat.GetString(i, line, sizeof(line));
		file.WriteString(i == 0 ? "" : ",", false);
		file.WriteString(line, false);
	}
	file.WriteString("]}", false);
	Finish(file, path);

	for (int i = 0; i < lines; i++)
	{
		g_chat.Erase(0);
	}
}

// A report has its name once it is whole.
File Report(const char[] kind, char[] path, int length)
{
	FormatEx(path, length, DIR ... "/%d-%09d-%s.ini", g_mapStarted, ++g_file, kind);
	File file = OpenFile(PART, "w");
	if (file == null && !g_unwritable)
	{
		LogError("cannot write %s", PART);
	}
	g_unwritable = file == null;
	return file;
}

void Finish(File file, const char[] path)
{
	delete file;
	RenameFile(path, PART);
}

void Json(const char[] text, char[] json, int length)
{
	int at = 0;
	for (int i = 0; text[i] != '\0' && at < length - 7; i++)
	{
		int letter = text[i] & 0xFF;
		if (letter == '"' || letter == '\\')
		{
			json[at++] = '\\';
			json[at++] = text[i];
		}
		else if (letter < 32 || letter == 127)
		{
			at += FormatEx(json[at], length - at, "\\u%04x", letter);
		}
		else
		{
			json[at++] = text[i];
		}
	}
	json[at] = '\0';
}

// Roster

public Action Timer_Roster(Handle timer)
{
	WriteRoster();
	return Plugin_Continue;
}

void WriteRoster(bool mapEnds = false)
{
	if (g_betweenMaps)
	{
		if (!AnyKnownHuman() && GetTime() - g_mapStarted < LOADING_SECONDS)
		{
			return;
		}
		g_betweenMaps = false;
	}

	while (g_departed.Length > 0)
	{
		DataPack oldest = g_departed.Get(0);
		oldest.Reset();
		if (oldest.ReadCell() > GetTime() - DEPARTED_SECONDS)
		{
			break;
		}
		ForgetDeparted();
	}

	static bool nobody = true;
	bool empty = g_departed.Length == 0 && !AnyHuman();
	if (empty && nobody)
	{
		return;
	}
	char path[PLATFORM_MAX_PATH];
	File file = Report("roster", path, sizeof(path));
	if (file == null)
	{
		return;
	}
	nobody = empty;
	if (!mapEnds && !AnyHuman())
	{
		strcopy(g_emptied, sizeof(g_emptied), path);
	}

	char map[PLATFORM_MAX_PATH];
	char mapJson[PLATFORM_MAX_PATH];
	GetCurrentMap(map, sizeof(map));
	Json(map, mapJson, sizeof(mapJson));
	WriteText(file, "{\"map\":\"%s\",\"players\":[", mapJson);

	bool first = true;
	char steam[24];
	for (int i = 1; i <= MaxClients; i++)
	{
		if (g_conn[i][0] == '\0' || !SteamId(i, steam, sizeof(steam)))
		{
			continue;
		}
		char player[MAX_NAME_LENGTH];
		char playerJson[MAX_NAME_LENGTH * 6];
		char ip[48];
		GetClientName(i, player, sizeof(player));
		Json(player, playerJson, sizeof(playerJson));
		GetClientIP(i, ip, sizeof(ip));
		WriteText(file, "%s{\"steam_id\":\"%s\",\"conn\":\"%s\",\"name\":\"%s\",\"ip\":\"%s\"", first ? "" : ",", steam, g_conn[i], playerJson, ip);
		first = false;
		WriteCounters(file, g_count[i]);
		file.WriteString(",\"weapons\":{", false);
		for (int j = 0; j < WEAPONS && g_weapon[i][j][0] != '\0'; j++)
		{
			WriteWeapon(file, j == 0, g_weapon[i][j], g_weaponCount[i][j]);
		}
		file.WriteString("}}", false);
	}
	int stay = mapEnds ? LeftWithTheMap() : g_departed.Length;
	for (int i = stay; i < g_departed.Length; i++)
	{
		WriteDeparted(file, first, g_departed.Get(i), true);
		first = false;
	}
	file.WriteString("],\"departed\":[", false);

	for (int i = 0; i < stay; i++)
	{
		WriteDeparted(file, i == 0, g_departed.Get(i), false);
	}
	file.WriteString("]}", false);
	Finish(file, path);
}

// The first of those who left just now, in the order they left.
int LeftWithTheMap()
{
	int first = g_departed.Length;
	while (first > 0)
	{
		DataPack left = g_departed.Get(first - 1);
		left.Reset();
		if (GetTime() - left.ReadCell() > 1)
		{
			break;
		}
		first--;
	}
	return first;
}

void WriteDeparted(File file, bool first, DataPack left, bool playing)
{
	char steam[24];
	char conn[48];
	char player[MAX_NAME_LENGTH];
	char ip[48];
	int counts[Counters];
	left.Reset();
	left.ReadCell();
	left.ReadString(steam, sizeof(steam));
	left.ReadString(conn, sizeof(conn));
	left.ReadString(player, sizeof(player));
	left.ReadString(ip, sizeof(ip));
	for (int i = 0; i < Counters; i++)
	{
		counts[i] = left.ReadCell();
	}
	WriteText(file, "%s{\"steam_id\":\"%s\",\"conn\":\"%s\"", first ? "" : ",", steam, conn);
	if (playing)
	{
		char playerJson[MAX_NAME_LENGTH * 6];
		Json(player, playerJson, sizeof(playerJson));
		WriteText(file, ",\"name\":\"%s\",\"ip\":\"%s\"", playerJson, ip);
	}
	WriteCounters(file, counts);
	file.WriteString(",\"weapons\":{", false);
	int weapons = left.ReadCell();
	for (int i = 0; i < weapons; i++)
	{
		char weapon[24];
		int totals[WeaponCounters];
		left.ReadString(weapon, sizeof(weapon));
		for (int j = 0; j < WeaponCounters; j++)
		{
			totals[j] = left.ReadCell();
		}
		WriteWeapon(file, i == 0, weapon, totals);
	}
	file.WriteString("}}", false);
}

void WriteCounters(File file, const int counts[Counters])
{
	for (int i = 0; i < Streak; i++)
	{
		WriteText(file, ",\"%s\":%d", g_names[i], counts[i]);
	}
	file.WriteString(",\"stats\":{", false);
	for (int i = BestStreak; i < Counters; i++)
	{
		WriteText(file, "%s\"%s\":%d", i == BestStreak ? "" : ",", g_names[i], counts[i]);
	}
	file.WriteString("}", false);
}

void WriteWeapon(File file, bool first, const char[] weapon, const int totals[WeaponCounters])
{
	char weaponJson[96];
	Json(weapon, weaponJson, sizeof(weaponJson));
	WriteText(file, "%s\"%s\":{", first ? "" : ",", weaponJson);
	for (int i = 0; i < WeaponCounters; i++)
	{
		WriteText(file, "%s\"%s\":%d", i == 0 ? "" : ",", g_weaponNames[i], totals[i]);
	}
	file.WriteString("}", false);
}

void WriteText(File file, const char[] format, any ...)
{
	char text[1024];
	VFormat(text, sizeof(text), format, 3);
	file.WriteString(text, false);
}
