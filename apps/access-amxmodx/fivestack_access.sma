// Who may join a Counter-Strike 1.6 community server, and who may do what on
// it, as the 5Stack panel has it. The panel sends the list over RCON and
// compares its version with every ping, so nothing here is set by hand. Admins
// written in the server's own users.ini keep what they have. Bans are made on
// the panel. apps/access-sourcemod is the same for CS:GO and CS:S.

#include <amxmodx>
#include <amxmisc>
#include <engine>

#pragma semicolon 1
#pragma dynamic 32768

#define PLUGIN_VERSION "1.1.0"
#define PLAYERS 33

// A player is the two halves of STEAM_x:y:z, y and then z in base 36.
#define MAX_ID 16
#define MAX_ENTRY 32
#define MAX_VERSION 32
#define MAX_MESSAGE 192

// The last line of a saved list. A player's ID starts with a digit.
#define LIST_END "end"

// How long Steam may take to vouch for a player.
#define VALIDATE_SECONDS 30.0

// The admin plugin sets a player's rights anew when they join or change their
// name, so these are looked over again this often.
#define APPLY_SECONDS 5.0

// From this immunity on, other admins cannot act on a player.
#define STAFF_IMMUNITY 40

// A listed player: the level, the immunity, and whether they have priority.
#define LEVEL(%1) ((%1) & 0xFF)
#define IMMUNITY(%1) (((%1) >> 8) & 0xFF)
#define PRIORITY (1 << 16)

#define FULL_MESSAGE "Server full. Reserved seats are for Supporters."
#define FREED_MESSAGE "Seat freed for a Supporter. Rejoin when a seat opens."

#define TASK_VALIDATE 5100
#define TASK_APPLY 5200

// What a level may do, each on top of the one before. Never bans, cvars, RCON
// or the server password. The menu rights include a menu that restarts the round.
new const LEVEL_FLAGS[] = {
	0,
	ADMIN_RESERVATION | ADMIN_KICK | ADMIN_SLAY | ADMIN_CHAT,
	ADMIN_MAP | ADMIN_VOTE | ADMIN_MENU,
	ADMIN_CFG | ADMIN_LEVEL_A | ADMIN_LEVEL_B | ADMIN_LEVEL_C | ADMIN_LEVEL_D
		| ADMIN_LEVEL_E | ADMIN_LEVEL_F | ADMIN_LEVEL_G | ADMIN_LEVEL_H
};

new const BAN_COMMANDS[][] = {
	"amx_ban", "amx_banip", "amx_addban", "amx_unban", "amx_banmenu", "amx_voteban"
};

// These could pause this plugin.
new const PAUSE_COMMANDS[][] = {
	"amx_pausecfg", "amx_pausecfgmenu", "amx_off", "amx_on"
};

// The list in force, and the one being received.
new Trie:g_list;
// Who is muted on this map, so that leaving and coming back does not end it.
new Trie:g_mutes;
new Trie:g_staged;
new g_version[MAX_VERSION] = "none";
new g_stagedVersion[MAX_VERSION];
new g_message[MAX_MESSAGE];
new g_stagedMessage[MAX_MESSAGE];
new bool:g_restricted;
// The seats everyone shares when some are reserved on top of them, else 0.
new g_openSeats;
// Kicked, but still here until the server runs the command.
new bool:g_leaving[PLAYERS];
// Checked at least once since they connected.
new bool:g_settled[PLAYERS];

// The rights each player has from the list.
new g_given[PLAYERS];
new bool:g_muted[PLAYERS];

new g_file[128];

public plugin_init()
{
	register_plugin("5Stack Access", PLUGIN_VERSION, "5Stack.gg");

	register_srvcmd("fivestack_access_status", "cmdStatus");
	register_srvcmd("fivestack_access_begin", "cmdBegin");
	register_srvcmd("fivestack_access_add", "cmdAdd");
	register_srvcmd("fivestack_access_remove", "cmdRemove");
	register_srvcmd("fivestack_access_message", "cmdMessage");
	register_srvcmd("fivestack_access_commit", "cmdCommit");

	register_concmd("amx_mute", "cmdMute", ADMIN_CHAT, "<name or #userid> - stops a player's chat and voice");
	register_concmd("amx_unmute", "cmdMute", ADMIN_CHAT, "<name or #userid> - gives a player's chat and voice back");

	g_list = TrieCreate();
	g_mutes = TrieCreate();
	g_staged = TrieCreate();

	// A map change starts this plugin over, so the list waits in a file. Without
	// one, a server setup-cs16.sh marked as restricted is closed.
	get_datadir(g_file, charsmax(g_file));
	add(g_file, charsmax(g_file), "/5stack-access.txt");
	loadList();

	set_task(APPLY_SECONDS, "applyAll", TASK_APPLY, _, _, "b");
}

public cmdStatus()
{
	server_print("fivestack_access %s %s", PLUGIN_VERSION, g_version);
	return PLUGIN_HANDLED;
}

// The new list starts as a copy of the one in force when the panel sends only
// what changed since.
public cmdBegin()
{
	new base[MAX_VERSION];
	read_argv(1, g_stagedVersion, charsmax(g_stagedVersion));
	read_argv(2, base, charsmax(base));

	TrieClear(g_staged);
	g_stagedMessage[0] = 0;
	if (!equal(base, "none") && equal(base, g_version))
	{
		new id[MAX_ID], value;
		new TrieIter:iter = TrieIterCreate(g_list);
		while (!TrieIterEnded(iter))
		{
			TrieIterGetKey(iter, id, charsmax(id));
			TrieIterGetCell(iter, value);
			TrieSetCell(g_staged, id, value);
			TrieIterNext(iter);
		}
		TrieIterDestroy(iter);
	}
	return PLUGIN_HANDLED;
}

public cmdAdd()
{
	if (isForStaged())
	{
		new entry[MAX_ENTRY];
		for (new i = 2; i < read_argc(); i++)
		{
			read_argv(i, entry, charsmax(entry));
			addEntry(g_staged, entry);
		}
	}
	return PLUGIN_HANDLED;
}

public cmdRemove()
{
	if (isForStaged())
	{
		new id[MAX_ID];
		for (new i = 2; i < read_argc(); i++)
		{
			read_argv(i, id, charsmax(id));
			TrieDeleteKey(g_staged, id);
		}
	}
	return PLUGIN_HANDLED;
}

public cmdMessage()
{
	if (isForStaged())
	{
		read_argv(2, g_stagedMessage, charsmax(g_stagedMessage));
	}
	return PLUGIN_HANDLED;
}

public cmdCommit()
{
	new restricted[4], count[12], reserved[4], open[4];
	read_argv(2, restricted, charsmax(restricted));
	read_argv(3, count, charsmax(count));
	read_argv(4, reserved, charsmax(reserved));
	read_argv(5, open, charsmax(open));

	if (!isForStaged() || read_argc() < 4 || TrieGetSize(g_staged) != str_to_num(count))
	{
		server_print("fivestack_access bad %d", TrieGetSize(g_staged));
		return PLUGIN_HANDLED;
	}

	new Trie:old = g_list;
	g_list = g_staged;
	g_staged = old;
	TrieClear(g_staged);
	copy(g_version, charsmax(g_version), g_stagedVersion);
	g_stagedVersion[0] = 0;
	copy(g_message, charsmax(g_message), g_stagedMessage);
	g_restricted = str_to_num(restricted) != 0;
	g_openSeats = str_to_num(reserved) > 0 ? str_to_num(open) : 0;
	saveList();

	takeBack();
	for (new id = 1; id <= MaxClients; id++)
	{
		if (!is_user_connected(id))
		{
			continue;
		}
		if (is_user_authorized(id))
		{
			g_settled[id] = true;
			checkClient(id);
		}
		else
		{
			validateLater(id);
		}
	}

	server_print("fivestack_access ok %s", g_version);
	return PLUGIN_HANDLED;
}

bool:isForStaged()
{
	new version[MAX_VERSION];
	read_argv(1, version, charsmax(version));
	return version[0] && equal(version, g_stagedVersion);
}

// <id>, <id>-<level>-<immunity>, or with -1 after it for priority.
addEntry(Trie:list, const entry[])
{
	new id[MAX_ID], rest[MAX_ENTRY], level[4], last[MAX_ENTRY], immunity[4], priority[4];
	strtok2(entry, id, charsmax(id), rest, charsmax(rest), '-');
	strtok2(rest, level, charsmax(level), last, charsmax(last), '-');
	strtok2(last, immunity, charsmax(immunity), priority, charsmax(priority), '-');

	new number = str_to_num(level);
	if (id[0] && number >= 0 && number < sizeof(LEVEL_FLAGS))
	{
		TrieSetCell(list, id, number | ((str_to_num(immunity) & 0xFF) << 8) | (str_to_num(priority) ? PRIORITY : 0));
	}
}

// Into a new file first, which takes the old one's place only once all of it
// can be read back: a full disk leaves the last good list.
saveList()
{
	new temp[140];
	formatex(temp, charsmax(temp), "%s.new", g_file);
	new file = fopen(temp, "wt");
	if (!file)
	{
		log_amx("Could not write %s", temp);
		return;
	}

	fprintf(file, "%s %d %d %d^n%s^n", g_version, g_restricted, TrieGetSize(g_list), g_openSeats, g_message);
	new id[MAX_ID], value;
	new TrieIter:iter = TrieIterCreate(g_list);
	while (!TrieIterEnded(iter))
	{
		TrieIterGetKey(iter, id, charsmax(id));
		TrieIterGetCell(iter, value);
		fprintf(file, "%s-%d-%d-%d^n", id, LEVEL(value), IMMUNITY(value), value & PRIORITY ? 1 : 0);
		TrieIterNext(iter);
	}
	TrieIterDestroy(iter);
	fprintf(file, "%s^n", LIST_END);
	fclose(file);

	new Trie:written = TrieCreate();
	new version[MAX_VERSION], message[MAX_MESSAGE], bool:restricted, openSeats;
	if (readList(temp, written, version, message, restricted, openSeats) && equal(version, g_version))
	{
		rename_file(temp, g_file, 1);
	}
	else
	{
		log_amx("Could not write all of %s", temp);
		delete_file(temp);
	}
	TrieDestroy(written);
}

loadList()
{
	new marker[128];
	get_datadir(marker, charsmax(marker));
	add(marker, charsmax(marker), "/5stack-restricted");
	if (file_exists(marker))
	{
		g_restricted = true;
		copy(g_message, charsmax(g_message), "This server is still loading who may join. Try again in a minute.");
	}

	new version[MAX_VERSION], message[MAX_MESSAGE], bool:restricted, openSeats;
	if (!readList(g_file, g_list, version, message, restricted, openSeats))
	{
		TrieClear(g_list);
		return;
	}
	copy(g_version, charsmax(g_version), version);
	copy(g_message, charsmax(g_message), message);
	g_restricted = restricted;
	g_openSeats = openSeats;
}

// Whether the file has a whole list.
bool:readList(const path[], Trie:list, version[MAX_VERSION], message[MAX_MESSAGE], &bool:restricted, &openSeats)
{
	new file = fopen(path, "rt");
	if (!file)
	{
		return false;
	}

	new line[MAX_MESSAGE], flag[4], count[12], seats[4], bool:ended;
	fgets(file, line, charsmax(line));
	parse(line, version, charsmax(version), flag, charsmax(flag), count, charsmax(count), seats, charsmax(seats));
	fgets(file, message, charsmax(message));
	trim(message);
	while (!ended && fgets(file, line, charsmax(line)))
	{
		trim(line);
		ended = bool:equal(line, LIST_END);
		if (!ended)
		{
			addEntry(list, line);
		}
	}
	fclose(file);

	restricted = str_to_num(flag) != 0;
	openSeats = str_to_num(seats);
	return ended && version[0] && TrieGetSize(list) == str_to_num(count);
}

public client_connect(id)
{
	g_given[id] = 0;
	g_muted[id] = false;
	g_leaving[id] = false;
	g_settled[id] = false;
}

public client_authorized(id)
{
	checkClient(id);
	muteAgain(id);
}

// Someone Steam never vouches for is not authorized, so nothing above sees them.
public client_putinserver(id)
{
	apply(id);
	// A mute ends with the map, and the voice half would not on its own.
	set_speak(id, SPEAK_NORMAL);
	muteAgain(id);
	// The list can have changed while they were loading.
	if (is_user_authorized(id))
	{
		checkClient(id);
	}
	else
	{
		validateLater(id);
	}
}

muteAgain(id)
{
	new auth[MAX_AUTHID_LENGTH], key[MAX_ID];
	get_user_authid(id, auth, charsmax(auth));
	if (is_user_connected(id) && authToId(auth, key, charsmax(key)) && TrieKeyExists(g_mutes, key))
	{
		g_muted[id] = true;
		set_speak(id, SPEAK_MUTED);
	}
}

validateLater(id)
{
	if (!is_user_bot(id) && !is_user_hltv(id) && !task_exists(TASK_VALIDATE + id))
	{
		set_task(VALIDATE_SECONDS, "checkValidated", TASK_VALIDATE + id);
	}
}

public client_disconnected(id)
{
	remove_task(TASK_VALIDATE + id);
	g_leaving[id] = false;
	g_settled[id] = false;
}

public checkValidated(task)
{
	new id = task - TASK_VALIDATE;
	if (is_user_connected(id) && !is_user_authorized(id))
	{
		checkClient(id);
	}
}

// Whether they may be here at all, and then whether there is a seat for them.
checkClient(id)
{
	if (!holdsSeat(id))
	{
		return;
	}

	new bool:arriving = !g_settled[id];
	g_settled[id] = true;

	new value;
	if (!findPlayer(id, value) && g_restricted)
	{
		dismiss(id, g_message, "is not on the panel's list for this server");
		return;
	}
	checkSeat(id, is_user_authorized(id) && value & PRIORITY, arriving);
}

bool:holdsSeat(id)
{
	return (is_user_connected(id) || is_user_connecting(id)) && !is_user_bot(id) && !is_user_hltv(id)
		&& !g_leaving[id];
}

dismiss(id, const message[], const reason[])
{
	new name[MAX_NAME_LENGTH], auth[MAX_AUTHID_LENGTH];
	get_user_name(id, name, charsmax(name));
	get_user_authid(id, auth, charsmax(auth));
	log_amx("^"%s<%s>^" %s", name, auth, reason);
	g_leaving[id] = true;
	server_cmd("kick #%d ^"%s^"", get_user_userid(id), message);
}

// Until Steam answers, nobody knows whether someone has priority, so they are
// not asked to make room and only keep their place from whoever came later.
bool:isSettled(id)
{
	return g_settled[id] || is_user_authorized(id);
}

// The engine has room for the reserved seats too, so over the open ones either
// someone without priority makes room or the newcomer is refused. Who came first
// is told by the user IDs, so nothing has to be kept over a map change.
checkSeat(id, bool:priority, bool:arriving)
{
	if (!g_openSeats)
	{
		return;
	}

	new settled, before, waiting, victim, latest, value, userid = get_user_userid(id);
	for (new other = 1; other <= MaxClients; other++)
	{
		if (other == id || !holdsSeat(other))
		{
			continue;
		}

		new bool:earlier = get_user_userid(other) < userid;
		if (!isSettled(other))
		{
			waiting += earlier ? 1 : 0;
			continue;
		}
		settled++;
		before += earlier ? 1 : 0;

		value = 0;
		if (is_user_authorized(other) && findPlayer(other, value) && value & PRIORITY)
		{
			continue;
		}
		if (!victim || goesBefore(other, victim))
		{
			victim = other;
		}
		if (!earlier && (!latest || get_user_userid(other) > get_user_userid(latest)))
		{
			latest = other;
		}
	}

	// Back from a map change after someone new took the seat: the new one leaves.
	if (arriving && latest && (priority ? settled : settled + waiting) >= g_openSeats
		&& (priority || before + waiting < g_openSeats))
	{
		dismiss(latest, FULL_MESSAGE, "came last and has no seat");
	}
	else if (!priority)
	{
		// A seat given away while they were waiting is gone, whoever has it.
		if ((arriving ? settled + waiting : before) >= g_openSeats)
		{
			dismiss(id, FULL_MESSAGE, "has no seat on the full server");
		}
	}
	else if (victim && settled >= g_openSeats)
	{
		client_print(0, print_chat, "%n made room for a Supporter", victim);
		dismiss(victim, FREED_MESSAGE, "makes room for a Supporter");
	}
}

// Someone loading or only watching makes room first, then whoever joined last.
bool:goesBefore(id, other)
{
	new bool:watching = isWatching(id);
	return watching == isWatching(other) ? get_user_userid(id) > get_user_userid(other) : watching;
}

bool:isWatching(id)
{
	new team = is_user_connected(id) ? get_user_team(id) : 0;
	return team != 1 && team != 2;
}

bool:findPlayer(id, &value)
{
	new auth[MAX_AUTHID_LENGTH], key[MAX_ID];
	get_user_authid(id, auth, charsmax(auth));
	return authToId(auth, key, charsmax(key)) && TrieGetCell(g_list, key, value);
}

// STEAM_x:y:z. Anything else (a LAN or a pending player) has no place on the list.
bool:authToId(const auth[], key[], size)
{
	if (!equal(auth, "STEAM_", 6) || auth[7] != ':' || auth[9] != ':' || !isdigit(auth[10]))
	{
		return false;
	}

	static const DIGITS[] = "0123456789abcdefghijklmnopqrstuvwxyz";
	new reversed[MAX_ID], length;
	new rest = str_to_num(auth[10]);
	do
	{
		reversed[length++] = DIGITS[rest % 36];
		rest /= 36;
	}
	while (rest > 0);

	new at;
	key[at++] = auth[8];
	while (length > 0 && at < size)
	{
		key[at++] = reversed[--length];
	}
	key[at] = 0;
	return true;
}

public applyAll()
{
	for (new id = 1; id <= MaxClients; id++)
	{
		if (is_user_connected(id))
		{
			apply(id);
		}
	}
}

apply(id)
{
	g_given[id] = is_user_bot(id) || is_user_hltv(id) ? 0 : listedFlags(id);
	if (!g_given[id])
	{
		return;
	}

	new has = get_user_flags(id);
	if ((has & g_given[id]) != g_given[id])
	{
		set_user_flags(id, g_given[id]);
	}
	if ((has & ADMIN_USER) && (g_given[id] & ~ADMIN_IMMUNITY))
	{
		remove_user_flags(id, ADMIN_USER);
	}
}

listedFlags(id)
{
	new value, flags;
	if (!is_user_authorized(id) || !findPlayer(id, value))
	{
		return 0;
	}

	for (new level = LEVEL(value); level > 0; level--)
	{
		flags |= LEVEL_FLAGS[level];
	}
	return IMMUNITY(value) >= STAFF_IMMUNITY ? flags | ADMIN_IMMUNITY : flags;
}

// The admin plugin knows which rights a player has without the list, so it sets
// them all anew when someone has fewer than before.
takeBack()
{
	new bool:fewer;
	for (new id = 1; id <= MaxClients; id++)
	{
		if (g_given[id] && is_user_connected(id) && (g_given[id] & ~listedFlags(id)))
		{
			remove_user_flags(id, g_given[id]);
			fewer = true;
		}
	}

	if (fewer)
	{
		server_cmd("amx_reloadadmins");
		set_task(0.5, "applyAll");
	}
	else
	{
		applyAll();
	}
}

public client_command(id)
{
	new command[32];
	read_argv(0, command, charsmax(command));

	if (g_muted[id] && (equali(command, "say") || equali(command, "say_team")))
	{
		client_print(id, print_chat, "You are muted.");
		return PLUGIN_HANDLED;
	}

	if (equali(command, "amx_", 4))
	{
		for (new i = 0; i < sizeof(BAN_COMMANDS); i++)
		{
			if (equali(command, BAN_COMMANDS[i]))
			{
				return panelOnly(id, "Bans are made on the panel.");
			}
		}
		for (new i = 0; i < sizeof(PAUSE_COMMANDS); i++)
		{
			if (equali(command, PAUSE_COMMANDS[i]))
			{
				return panelOnly(id, "Plugins are set on the panel.");
			}
		}
	}
	return PLUGIN_CONTINUE;
}

panelOnly(id, const text[])
{
	console_print(id, "%s", text);
	client_print(id, print_chat, "%s", text);
	return PLUGIN_HANDLED;
}

public cmdMute(id, level, cid)
{
	if (!cmd_access(id, level, cid, 2))
	{
		return PLUGIN_HANDLED;
	}

	new command[16], who[MAX_NAME_LENGTH];
	read_argv(0, command, charsmax(command));
	read_argv(1, who, charsmax(who));
	new player = cmd_target(id, who, CMDTARGET_OBEY_IMMUNITY);
	if (!player)
	{
		return PLUGIN_HANDLED;
	}

	new bool:mute = bool:equali(command, "amx_mute");
	g_muted[player] = mute;
	set_speak(player, mute ? SPEAK_MUTED : SPEAK_NORMAL);

	new auth[MAX_AUTHID_LENGTH], key[MAX_ID];
	get_user_authid(player, auth, charsmax(auth));
	if (authToId(auth, key, charsmax(key)))
	{
		if (mute)
		{
			TrieSetCell(g_mutes, key, 1);
		}
		else
		{
			TrieDeleteKey(g_mutes, key);
		}
	}

	new name[MAX_NAME_LENGTH], admin[MAX_NAME_LENGTH];
	get_user_name(player, name, charsmax(name));
	get_user_name(id, admin, charsmax(admin));
	log_amx("^"%s^" %s ^"%s^"", admin, mute ? "muted" : "unmuted", name);
	show_activity(id, admin, "%s %s", mute ? "mute" : "unmute", name);
	console_print(id, "%s is %s.", name, mute ? "muted" : "no longer muted");
	return PLUGIN_HANDLED;
}
