// What a Counter-Strike 1.6 community server tells the panel: what players
// write in chat, and who plays with which numbers. The plugin leaves both as
// JSON files in cstrike/5stack-community, and community-report.sh sends them on
// in order. apps/community-sourcemod is the same for CS:GO and CS:S.
//
// The numbers are totals for one connection, so a report that is lost or sent
// twice changes nothing. A map change is a new connection. They follow the rules
// of the CS2 plugin: nothing by or against bots.

#include <amxmodx>
#include <cstrike>
#include <reapi>

#pragma semicolon 1
#pragma dynamic 32768

#define PLUGIN_VERSION "1.0.0"
#define DIR "5stack-community"
// The engine hands players any file they ask for, except a few
// kinds; .ini is one of those, and the reports have addresses in them.
#define PART "5stack-community/part.ini"
#define PLAYERS 33
#define ROSTER_EVERY 20.0
#define CHAT_WAITING 200
#define CHAT_PER_FILE 50
#define DEPARTED_KEPT 64
#define DEPARTED_SECONDS 600
#define MAX_LINE 1900

#define TASK_CHAT 5300
#define TASK_ROSTER 5301

enum _:Counters
{
	Kills, Deaths, Assists, Headshots, Damage, RoundsPlayed, RoundsWon, Mvps, Streak,
	BestStreak, Shots, Hits,
	HitsHead, HitsChest, HitsStomach, HitsLeftArm, HitsRightArm, HitsLeftLeg, HitsRightLeg,
	DamageTaken, TeamDamage, HeDamage,
	FlashAssists, EnemiesFlashed, TeamFlashed, FlashDuration,
	KnifeKills, HeKills,
	NoScopeKills, ThruSmokeKills, ThruWallKills, BlindedKills, InAirKills,
	TeamKills, Suicides, BombPlants, BombDefuses, HostageRescues
};

// The panel's names, in the order above; the ones before BestStreak stand
// beside the stats and Streak is the plugin's own.
new const NAMES[Counters][] = {
	"kills", "deaths", "assists", "headshots", "damage", "rounds_played", "rounds_won", "mvps", "",
	"best_streak", "shots", "hits",
	"hits_head", "hits_chest", "hits_stomach", "hits_left_arm", "hits_right_arm", "hits_left_leg", "hits_right_leg",
	"damage_taken", "team_damage", "he_damage",
	"flash_assists", "enemies_flashed", "team_flashed", "flash_duration_ms",
	"knife_kills", "he_kills",
	"no_scope_kills", "thru_smoke_kills", "thru_wall_kills", "blinded_kills", "in_air_kills",
	"team_kills", "suicides", "bomb_plants", "bomb_defuses", "hostage_rescues"
};

enum _:WeaponCounters
{
	WeaponKills, WeaponHeadshots, WeaponShots, WeaponHits, WeaponDamage
};

new const WEAPON_NAMES[WeaponCounters][] = { "kills", "headshots", "shots", "hits", "damage" };

// The two that are no firearm come first.
#define KNIFE 0
#define HEGRENADE 1
#define FIRST_FIREARM 2
#define WEAPONS 26

new const WEAPON_KEYS[WEAPONS][] = {
	"knife", "hegrenade",
	"ak47", "aug", "awp", "deagle", "elite", "famas", "fiveseven", "g3sg1", "galil", "glock", "m249",
	"m3", "m4a1", "mac10", "mp5navy", "p228", "p90", "scout", "sg550", "sg552", "tmp", "ump45", "usp",
	"xm1014"
};

enum _:Departed
{
	DepartedAt,
	DepartedSteam[20],
	DepartedConn[40],
	DepartedName[MAX_NAME_LENGTH],
	DepartedIp[32],
	DepartedCounts[Counters],
	DepartedWeapons[WEAPONS * WeaponCounters]
};

new g_started;
new g_file;
new bool:g_unwritable;
new Array:g_chat;
new Array:g_departed;
new g_lastSecond;
new g_inSecond;
new bool:g_nobody;
new bool:g_mapEnds;

new bool:g_roundLive;
new bool:g_roundEnded;

new g_conn[PLAYERS][40];
new g_count[PLAYERS][Counters];
new g_weapons[PLAYERS][WEAPONS * WeaponCounters];
new g_spawnedOn[PLAYERS];
new g_hitBy[PLAYERS];
new g_hitWeapon[PLAYERS];
new Float:g_healthBefore[PLAYERS];

public plugin_init()
{
	register_plugin("5Stack Community", PLUGIN_VERSION, "5Stack.gg");

	g_started = get_systime();
	g_chat = ArrayCreate(MAX_LINE);
	g_departed = ArrayCreate(Departed);
	mkdir(DIR);

	register_clcmd("say", "Command_Say");
	register_clcmd("say_team", "Command_SayTeam");
	// Without "triggered" a player could write the name of the event in chat.
	register_logevent("Hostage_Rescued", 3, "1=triggered", "2=Rescued_A_Hostage");

	RegisterHookChain(RG_CSGameRules_RestartRound, "RestartRound_Pre", false);
	RegisterHookChain(RG_CSGameRules_OnRoundFreezeEnd, "FreezeEnd_Post", true);
	RegisterHookChain(RG_RoundEnd, "RoundEnd_Post", true);
	RegisterHookChain(RG_CBasePlayer_Spawn, "Spawn_Post", true);
	RegisterHookChain(RG_CBasePlayer_TakeDamage, "TakeDamage_Pre", false);
	RegisterHookChain(RG_CBasePlayer_TakeDamage, "TakeDamage_Post", true);
	RegisterHookChain(RG_CSGameRules_SendDeathMessage, "DeathMessage_Pre", false);
	RegisterHookChain(RG_CBaseEntity_FireBullets3, "Fired_Post", true);
	RegisterHookChain(RG_CBaseEntity_FireBuckshots, "Fired_Post", true);
	RegisterHookChain(RG_PlayerBlind, "PlayerBlind_Post", true);
	RegisterHookChain(RG_PlantBomb, "PlantBomb_Post", true);
	RegisterHookChain(RG_CGrenade_DefuseBombEnd, "DefuseBombEnd_Post", true);

	set_task(1.0, "WriteChat", TASK_CHAT, .flags = "b");
	set_task(ROSTER_EVERY, "WriteRoster", TASK_ROSTER, .flags = "b");
}

// The map ends. Everybody has just been disconnected, and most come back on
// the next map, so they still count as playing, with their last numbers.
public plugin_end()
{
	while (ArraySize(g_chat) > 0 && WriteChat()) {}
	g_mapEnds = true;
	WriteRoster();
	ArrayDestroy(g_chat);
	ArrayDestroy(g_departed);
}

// Players

public client_connect(client)
{
	static count;
	formatex(g_conn[client], charsmax(g_conn[]), "%d-%d-%d", g_started, get_systime(), ++count);
	arrayset(g_count[client], 0, sizeof(g_count[]));
	arrayset(g_weapons[client], 0, sizeof(g_weapons[]));
	g_spawnedOn[client] = 0;
	g_hitBy[client] = 0;
}

public client_disconnected(client, bool:drop, message[], maxlen)
{
	new left[Departed];
	if (g_conn[client][0] != EOS && SteamId(client, left[DepartedSteam], charsmax(left[DepartedSteam])))
	{
		left[DepartedAt] = get_systime();
		copy(left[DepartedConn], charsmax(left[DepartedConn]), g_conn[client]);
		get_user_name(client, left[DepartedName], charsmax(left[DepartedName]));
		get_user_ip(client, left[DepartedIp], charsmax(left[DepartedIp]), 1);
		for (new i = 0; i < Counters; i++)
		{
			left[DepartedCounts + i] = g_count[client][i];
		}
		for (new i = 0; i < WEAPONS * WeaponCounters; i++)
		{
			left[DepartedWeapons + i] = g_weapons[client][i];
		}
		ArrayPushArray(g_departed, left);
		if (ArraySize(g_departed) > DEPARTED_KEPT)
		{
			ArrayDeleteItem(g_departed, 0);
		}
	}
	g_conn[client][0] = EOS;
}

// STEAM_x:y:z as the 17 digits the panel uses: 76561197960265728 + z * 2 + y,
// which is more than a cell holds.
bool:SteamId(client, steam[], length)
{
	if (is_user_bot(client) || is_user_hltv(client))
	{
		return false;
	}
	new auth[MAX_AUTHID_LENGTH];
	get_user_authid(client, auth, charsmax(auth));
	if (!equal(auth, "STEAM_", 6) || auth[7] != ':' || (auth[8] != '0' && auth[8] != '1') || auth[9] != ':' || !isdigit(auth[10]))
	{
		return false;
	}
	new half = str_to_num(auth[10]);
	if (half <= 0)
	{
		return false;
	}
	new low = 960265728 + (half % 500000000) * 2 + (auth[8] - '0');
	new high = 76561197 + half / 500000000 + low / 1000000000;
	formatex(steam, length, "%d%09d", high, low % 1000000000);
	return true;
}

bool:IsPlayer(client)
{
	return client >= 1 && client <= MaxClients && is_user_connected(client);
}

bool:Human(client)
{
	return IsPlayer(client) && !is_user_bot(client) && !is_user_hltv(client);
}

TeamOf(client)
{
	return _:cs_get_user_team(client);
}

bool:Playing(client)
{
	new team = TeamOf(client);
	return team == _:CS_TEAM_T || team == _:CS_TEAM_CT;
}

bool:FreeForAll()
{
	static cvar;
	if (!cvar)
	{
		cvar = get_cvar_pointer("mp_freeforall");
	}
	return cvar && get_pcvar_num(cvar) != 0;
}

bool:Enemies(one, other)
{
	return one != other && (FreeForAll() || TeamOf(one) != TeamOf(other));
}

// Somebody human to play against.
bool:Opposed(client)
{
	for (new i = 1; i <= MaxClients; i++)
	{
		if (i != client && Human(i) && Playing(i) && Enemies(i, client))
		{
			return true;
		}
	}
	return false;
}

bool:BotsPlay()
{
	for (new i = 1; i <= MaxClients; i++)
	{
		if (is_user_connected(i) && is_user_bot(i) && Playing(i))
		{
			return true;
		}
	}
	return false;
}

// Weapons

WeaponOf(const name[])
{
	new weapon[32];
	copy(weapon, charsmax(weapon), name);
	replace_string(weapon, charsmax(weapon), "weapon_", "");
	if (equal(weapon, "glock18"))
	{
		return WeaponOf("glock");
	}
	if (equal(weapon, "grenade"))
	{
		return HEGRENADE;
	}
	for (new i = 0; i < WEAPONS; i++)
	{
		if (equal(weapon, WEAPON_KEYS[i]))
		{
			return i;
		}
	}
	return -1;
}

InHand(client)
{
	new weapon[32];
	new id = get_user_weapon(client);
	if (!id)
	{
		return -1;
	}
	get_weaponname(id, weapon, charsmax(weapon));
	return WeaponOf(weapon);
}

AddWeapon(client, weapon, counter, amount)
{
	if (weapon >= 0)
	{
		g_weapons[client][weapon * WeaponCounters + counter] += amount;
	}
}

// Numbers

public Spawn_Post(client)
{
	if (IsPlayer(client) && is_user_alive(client))
	{
		g_spawnedOn[client] = TeamOf(client);
	}
}

// One call for a shell, whatever its pellets.
public Fired_Post(client)
{
	if (!Human(client) || BotsPlay())
	{
		return;
	}
	new weapon = InHand(client);
	if (weapon >= FIRST_FIREARM)
	{
		g_count[client][Shots]++;
		AddWeapon(client, weapon, WeaponShots, 1);
	}
}

public TakeDamage_Pre(victim, inflictor, attacker, Float:damage, type)
{
	if (!IsPlayer(victim))
	{
		return;
	}
	g_hitBy[victim] = 0;
	if (!Human(attacker) || !Human(victim))
	{
		return;
	}

	new weapon = -1;
	if (inflictor == attacker)
	{
		weapon = InHand(attacker);
	}
	else if (!is_nullent(inflictor) && FClassnameIs(inflictor, "grenade"))
	{
		if (get_member(inflictor, m_Grenade_bIsC4))
		{
			return;
		}
		weapon = HEGRENADE;
	}
	g_hitWeapon[victim] = weapon;
	g_healthBefore[victim] = Float:get_entvar(victim, var_health);
	g_hitBy[victim] = attacker;
}

public TakeDamage_Post(victim)
{
	if (!IsPlayer(victim))
	{
		return;
	}
	new attacker = g_hitBy[victim];
	g_hitBy[victim] = 0;
	if (!attacker || !Human(attacker))
	{
		return;
	}
	new damage = floatround(g_healthBefore[victim] - floatmax(Float:get_entvar(victim, var_health), 0.0));
	if (damage <= 0)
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

	new weapon = g_hitWeapon[victim];
	if (weapon >= FIRST_FIREARM && !BotsPlay())
	{
		g_count[attacker][Hits]++;
		AddWeapon(attacker, weapon, WeaponHits, 1);
		new group = get_member(victim, m_LastHitGroup);
		if (group >= 1 && group <= 7)
		{
			g_count[attacker][HitsHead + group - 1]++;
		}
	}
	g_count[attacker][Damage] += damage;
	g_count[victim][DamageTaken] += damage;
	AddWeapon(attacker, weapon, WeaponDamage, damage);
	if (weapon == HEGRENADE)
	{
		g_count[attacker][HeDamage] += damage;
	}
}

public DeathMessage_Pre(killer, victim, assister, inflictor, const weapon[], DeathMessageFlags:flags, KillRarity:rarity)
{
	if (!IsPlayer(victim))
	{
		return;
	}

	new bool:bomb = inflictor > MaxClients && !is_nullent(inflictor) && FClassnameIs(inflictor, "grenade") && get_member(inflictor, m_Grenade_bIsC4);
	new bool:alone = bomb || killer == victim || !IsPlayer(killer);

	g_count[victim][Streak] = 0;
	if (!alone && is_user_bot(killer))
	{
		return;
	}
	g_count[victim][Deaths]++;
	if (alone)
	{
		// Dying to the bomb is no suicide.
		g_count[victim][Suicides] += bomb ? 0 : 1;
		return;
	}
	if (!Human(victim))
	{
		return;
	}
	if (!Enemies(killer, victim))
	{
		g_count[killer][TeamKills]++;
		return;
	}

	new with = WeaponOf(weapon);
	g_count[killer][Kills]++;
	if (++g_count[killer][Streak] > g_count[killer][BestStreak])
	{
		g_count[killer][BestStreak] = g_count[killer][Streak];
	}
	AddWeapon(killer, with, WeaponKills, 1);
	if (rarity & KILLRARITY_HEADSHOT)
	{
		g_count[killer][Headshots]++;
		AddWeapon(killer, with, WeaponHeadshots, 1);
	}
	g_count[killer][KnifeKills] += with == KNIFE ? 1 : 0;
	g_count[killer][HeKills] += with == HEGRENADE ? 1 : 0;
	g_count[killer][NoScopeKills] += (rarity & KILLRARITY_NOSCOPE) ? 1 : 0;
	g_count[killer][ThruSmokeKills] += (rarity & KILLRARITY_THRUSMOKE) ? 1 : 0;
	g_count[killer][ThruWallKills] += (rarity & KILLRARITY_PENETRATED) ? 1 : 0;
	g_count[killer][BlindedKills] += (rarity & KILLRARITY_KILLER_BLIND) ? 1 : 0;
	g_count[killer][InAirKills] += (rarity & KILLRARITY_INAIR) ? 1 : 0;

	if (Human(assister) && assister != killer && Enemies(assister, victim))
	{
		g_count[assister][(rarity & KILLRARITY_ASSISTEDFLASH) ? FlashAssists : Assists]++;
	}
}

public PlayerBlind_Post(victim, inflictor, attacker, Float:fadeTime, Float:fadeHold, alpha)
{
	if (!Human(victim) || !Human(attacker) || !is_user_alive(victim))
	{
		return;
	}
	new Float:duration = Float:get_member(victim, m_blindUntilTime) - get_gametime();
	if (duration <= 1.0)
	{
		return;
	}
	if (Enemies(attacker, victim))
	{
		g_count[attacker][EnemiesFlashed]++;
		g_count[attacker][FlashDuration] += floatround(duration * 1000.0);
	}
	else if (!FreeForAll())
	{
		g_count[attacker][TeamFlashed]++;
	}
}

public RestartRound_Pre()
{
	g_roundLive = false;
	g_roundEnded = false;
}

// Only a round whose freeze time ended is one.
public FreezeEnd_Post()
{
	g_roundLive = true;
	g_roundEnded = false;
}

public RoundEnd_Post(WinStatus:status, ScenarioEventEndRound:event, Float:delay)
{
	new bool:counts = g_roundLive && !g_roundEnded && event != ROUND_GAME_COMMENCE;
	new winner;
	if (status == WINSTATUS_CTS)
	{
		winner = _:CS_TEAM_CT;
	}
	else if (status == WINSTATUS_TERRORISTS)
	{
		winner = _:CS_TEAM_T;
	}
	g_roundEnded = true;

	for (new i = 1; i <= MaxClients; i++)
	{
		if (counts && Human(i) && Playing(i) && g_spawnedOn[i] == TeamOf(i) && Opposed(i))
		{
			g_count[i][RoundsPlayed]++;
			g_count[i][RoundsWon] += TeamOf(i) == winner ? 1 : 0;
		}
		g_spawnedOn[i] = 0;
	}
}

public PlantBomb_Post(client)
{
	Objective(client, BombPlants);
}

public DefuseBombEnd_Post(bomb, client, bool:defused)
{
	if (defused)
	{
		Objective(client, BombDefuses);
	}
}

public Hostage_Rescued()
{
	new who[80], name[MAX_NAME_LENGTH], userid;
	read_logargv(0, who, charsmax(who));
	parse_loguser(who, name, charsmax(name), userid);
	Objective(find_player("k", userid), HostageRescues);
}

Objective(client, counter)
{
	if (Human(client) && Opposed(client))
	{
		g_count[client][counter]++;
	}
}

// Chat

// Not called for a muted player, whose lines the access plugin stops.
public Command_Say(client)
{
	Said(client, false);
	return PLUGIN_CONTINUE;
}

public Command_SayTeam(client)
{
	Said(client, true);
	return PLUGIN_CONTINUE;
}

Said(client, bool:team)
{
	new message[192], steam[20];
	read_args(message, charsmax(message));
	remove_quotes(message);
	trim(message);
	if (message[0] == EOS || message[0] == '/' || !Human(client) || !SteamId(client, steam, charsmax(steam)) || ArraySize(g_chat) >= CHAT_WAITING)
	{
		return;
	}

	// The panel tells a line sent twice from the same words said twice by the
	// time, so no two lines have the same one.
	new now = get_systime();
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

	new name[MAX_NAME_LENGTH], nameJson[MAX_NAME_LENGTH * 6], messageJson[192 * 6], line[MAX_LINE];
	get_user_name(client, name, charsmax(name));
	Json(name, nameJson, charsmax(nameJson));
	Json(message, messageJson, charsmax(messageJson));
	formatex(line, charsmax(line), "{^"steam_id^":^"%s^",^"name^":^"%s^",^"team^":%s,^"at^":%d%03d,^"message^":^"%s^"}",
		steam, nameJson, team ? "true" : "false", now, g_inSecond, messageJson);
	ArrayPushString(g_chat, line);
}

public bool:WriteChat()
{
	new lines = min(ArraySize(g_chat), CHAT_PER_FILE);
	if (lines == 0)
	{
		return true;
	}
	new path[96];
	new file = Report("chat", path, charsmax(path));
	if (!file)
	{
		return false;
	}
	new line[MAX_LINE];
	fputs(file, "{^"lines^":[");
	for (new i = 0; i < lines; i++)
	{
		ArrayGetString(g_chat, 0, line, charsmax(line));
		ArrayDeleteItem(g_chat, 0);
		if (i > 0)
		{
			fputs(file, ",");
		}
		fputs(file, line);
	}
	fputs(file, "]}");
	Finish(file, path);
	return true;
}

// A report has its name once it is whole.
Report(const kind[], path[], length)
{
	formatex(path, length, "%s/%d-%09d-%s.ini", DIR, g_started, ++g_file, kind);
	new file = fopen(PART, "wt");
	if (!file && !g_unwritable)
	{
		log_amx("cannot write %s", PART);
	}
	g_unwritable = !file;
	return file;
}

Finish(file, const path[])
{
	fclose(file);
	rename_file(PART, path, 1);
}

Json(const text[], json[], length)
{
	new at;
	for (new i = 0; text[i] != EOS && at < length - 6; i++)
	{
		new letter = text[i] & 0xFF;
		if (letter == '"' || letter == 92)
		{
			json[at++] = 92;
			json[at++] = letter;
		}
		else if (letter < 32 || letter == 127)
		{
			at += formatex(json[at], length - at, "%cu%04x", 92, letter);
		}
		else
		{
			json[at++] = letter;
		}
	}
	json[at] = EOS;
}

// Roster

public WriteRoster()
{
	while (ArraySize(g_departed) > 0)
	{
		if (ArrayGetCell(g_departed, 0, DepartedAt) > get_systime() - DEPARTED_SECONDS)
		{
			break;
		}
		ArrayDeleteItem(g_departed, 0);
	}

	new bool:empty = ArraySize(g_departed) == 0 && !AnyHuman();
	// Those still loading the map were here before it.
	if (empty && (g_nobody || AnyConnecting()))
	{
		return;
	}
	new path[96];
	new file = Report("roster", path, charsmax(path));
	if (!file)
	{
		return;
	}
	g_nobody = empty;

	new map[64], mapJson[200];
	get_mapname(map, charsmax(map));
	Json(map, mapJson, charsmax(mapJson));
	fprintf(file, "{^"map^":^"%s^",^"players^":[", mapJson);

	new bool:first = true;
	new steam[20], name[MAX_NAME_LENGTH], nameJson[MAX_NAME_LENGTH * 6], ip[32];
	for (new i = 1; i <= MaxClients; i++)
	{
		if (g_conn[i][0] == EOS || !is_user_connected(i) || !SteamId(i, steam, charsmax(steam)))
		{
			continue;
		}
		get_user_name(i, name, charsmax(name));
		Json(name, nameJson, charsmax(nameJson));
		get_user_ip(i, ip, charsmax(ip), 1);
		fprintf(file, "%s{^"steam_id^":^"%s^",^"conn^":^"%s^",^"name^":^"%s^",^"ip^":^"%s^"", first ? "" : ",", steam, g_conn[i], nameJson, ip);
		first = false;
		WriteNumbers(file, g_count[i], g_weapons[i]);
	}

	new stay = g_mapEnds ? LeftWithTheMap() : ArraySize(g_departed);
	for (new i = stay; i < ArraySize(g_departed); i++)
	{
		WriteDeparted(file, first, i, true);
		first = false;
	}
	fputs(file, "],^"departed^":[");
	for (new i = 0; i < stay; i++)
	{
		WriteDeparted(file, i == 0, i, false);
	}
	fputs(file, "]}");
	Finish(file, path);
}

// The first of those who left just now, in the order they left.
LeftWithTheMap()
{
	new first = ArraySize(g_departed);
	while (first > 0 && get_systime() - ArrayGetCell(g_departed, first - 1, DepartedAt) <= 1)
	{
		first--;
	}
	return first;
}

WriteDeparted(file, bool:first, which, bool:playing)
{
	new left[Departed], counts[Counters], weapons[WEAPONS * WeaponCounters];
	ArrayGetArray(g_departed, which, left);
	for (new j = 0; j < Counters; j++)
	{
		counts[j] = left[DepartedCounts + j];
	}
	for (new j = 0; j < sizeof(weapons); j++)
	{
		weapons[j] = left[DepartedWeapons + j];
	}
	fprintf(file, "%s{^"steam_id^":^"%s^",^"conn^":^"%s^"", first ? "" : ",", left[DepartedSteam], left[DepartedConn]);
	if (playing)
	{
		new nameJson[MAX_NAME_LENGTH * 6];
		Json(left[DepartedName], nameJson, charsmax(nameJson));
		fprintf(file, ",^"name^":^"%s^",^"ip^":^"%s^"", nameJson, left[DepartedIp]);
	}
	WriteNumbers(file, counts, weapons);
}

bool:AnyHuman()
{
	new steam[24];
	for (new i = 1; i <= MaxClients; i++)
	{
		if (Human(i) && SteamId(i, steam, charsmax(steam)))
		{
			return true;
		}
	}
	return false;
}

bool:AnyConnecting()
{
	for (new i = 1; i <= MaxClients; i++)
	{
		if (is_user_connecting(i) && !is_user_bot(i))
		{
			return true;
		}
	}
	return false;
}

WriteNumbers(file, const counts[], const weapons[])
{
	for (new i = 0; i < Streak; i++)
	{
		fprintf(file, ",^"%s^":%d", NAMES[i], counts[i]);
	}
	fputs(file, ",^"stats^":{");
	for (new i = BestStreak; i < Counters; i++)
	{
		fprintf(file, "%s^"%s^":%d", i == BestStreak ? "" : ",", NAMES[i], counts[i]);
	}
	fputs(file, "},^"weapons^":{");
	new bool:first = true;
	for (new i = 0; i < WEAPONS; i++)
	{
		new any;
		for (new j = 0; j < WeaponCounters; j++)
		{
			any += weapons[i * WeaponCounters + j];
		}
		if (!any)
		{
			continue;
		}
		fprintf(file, "%s^"%s^":{", first ? "" : ",", WEAPON_KEYS[i]);
		first = false;
		for (new j = 0; j < WeaponCounters; j++)
		{
			fprintf(file, "%s^"%s^":%d", j == 0 ? "" : ",", WEAPON_NAMES[j], weapons[i * WeaponCounters + j]);
		}
		fputs(file, "}");
	}
	fputs(file, "}}");
}
