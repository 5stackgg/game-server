ARG CS16_STAGE=cs16-downloads

FROM registry.gitlab.steamos.cloud/steamrt/sniper/platform:latest-container-runtime-depot AS sniper

# bullseye went end-of-life in August 2026 and Debian pulled its security pool,
# so the base image's bullseye-security sources now 404 on every package fetch.
# Everything we install comes from bullseye main (archive.debian.org) or Valve.
RUN sed -i '/deb\.debian\.org/d' /etc/apt/sources.list

FROM sniper AS dotnet-sdk

# Install .NET SDK 10.0
RUN apt-get update && \
    apt-get install -y --no-install-recommends \
    wget \
    ca-certificates \
    && wget https://dot.net/v1/dotnet-install.sh -O dotnet-install.sh \
    && chmod +x dotnet-install.sh \
    && ./dotnet-install.sh --channel 10.0 --install-dir /usr/share/dotnet \
    && rm -f dotnet-install.sh \
    && rm -rf /var/lib/apt/lists/*

ENV PATH="/usr/share/dotnet:${PATH}"
ENV DOTNET_ROOT="/usr/share/dotnet"

FROM dotnet-sdk AS build

WORKDIR /mod

COPY Directory.Build.props ./
COPY apps/counterstrikesharp/src/FiveStack.csproj apps/counterstrikesharp/src/

RUN dotnet restore apps/counterstrikesharp/src/FiveStack.csproj

COPY shared shared
COPY apps/counterstrikesharp apps/counterstrikesharp

ARG RELEASE_VERSION
ENV RELEASE_VERSION=${RELEASE_VERSION}

RUN sed -i "s/__RELEASE_VERSION__/${RELEASE_VERSION}/" apps/counterstrikesharp/src/FiveStackPlugin.cs

RUN dotnet publish -c Release apps/counterstrikesharp/src/FiveStack.csproj -o /mod/release

# Community servers load this in place of the match plugin; its zip is also
# published beside the match plugin's for servers run outside a 5stack node.
FROM dotnet-sdk AS player-management-build

WORKDIR /mod

COPY Directory.Build.props ./
COPY apps/player-management-css/src/PlayerManagement.csproj apps/player-management-css/src/

RUN dotnet restore apps/player-management-css/src/PlayerManagement.csproj

COPY shared shared
COPY apps/player-management-css apps/player-management-css
# The relay rule's Steam calls and the idle reload's workshop lookup are the
# match plugin's, compiled in by path.
COPY apps/counterstrikesharp/src/FiveStack.Services/SteamAPI.cs apps/counterstrikesharp/src/FiveStack.Services/NetworkServices.cs apps/counterstrikesharp/src/FiveStack.Services/

ARG RELEASE_VERSION
ENV RELEASE_VERSION=${RELEASE_VERSION}

RUN sed -i "s/__RELEASE_VERSION__/${RELEASE_VERSION}/" apps/player-management-css/src/PlayerManagementPlugin.cs

RUN dotnet publish -c Release apps/player-management-css/src/PlayerManagement.csproj -o /mod/release

# The match commands CS:S lacks, and who may join and moderate a CS:GO or CS:S
# community server: our own plugins, compiled here.
FROM sniper AS sourcemod-plugins

RUN apt-get update && \
	apt-get install -y --no-install-recommends wget ca-certificates && \
	rm -rf /var/lib/apt/lists/*

ENV SOURCEMOD_URL=https://sm.alliedmods.net/smdrop/1.12/sourcemod-1.12.0-git7260-linux.tar.gz

RUN mkdir -p /tmp/sourcemod && \
	wget -q $SOURCEMOD_URL -O /tmp/sourcemod.tar.gz && \
	echo "b01719e6143bc7d5bb63aae8086d031574da6ef838f041ba4b8ab72c8c75b888  /tmp/sourcemod.tar.gz" | sha256sum -c - && \
	tar -xz -C /tmp/sourcemod -f /tmp/sourcemod.tar.gz

COPY apps/match-css /opt/match-css
COPY apps/access-sourcemod /opt/access-sourcemod
COPY apps/teams-sourcemod /opt/teams-sourcemod
COPY apps/community-sourcemod /opt/community-sourcemod
RUN cd /tmp/sourcemod/addons/sourcemod/scripting && \
	./spcomp64 /opt/match-css/fivestack_match.sp -o/opt/match-css/fivestack_match.smx && \
	./spcomp64 /opt/access-sourcemod/fivestack_access.sp -o/opt/access-sourcemod/fivestack_access.smx && \
	./spcomp64 /opt/teams-sourcemod/fivestack_teams.sp -o/opt/teams-sourcemod/fivestack_teams.smx && \
	./spcomp64 /opt/community-sourcemod/fivestack_community.sp -o/opt/community-sourcemod/fivestack_community.smx && \
	test -s /opt/match-css/fivestack_match.smx && \
	test -s /opt/community-sourcemod/fivestack_community.smx && \
	test -s /opt/teams-sourcemod/fivestack_teams.smx && \
	test -s /opt/access-sourcemod/fivestack_access.smx

# CS 1.6: AMX Mod X's Ham Sandwich with a crash fix that is not released yet.
FROM sniper AS hamsandwich-build

RUN apt-get update && \
	apt-get install -y --no-install-recommends ca-certificates git g++-multilib && \
	rm -rf /var/lib/apt/lists/*

COPY shared/amxmodx /src
RUN /src/build-hamsandwich.sh /out/hamsandwich_amxx_i386.so

# What only CS 1.6 servers need. Its sites are nothing CS2 depends on, so the
# release workflow builds this stage first, and takes cs16-previous when it
# can't. It only downloads, and takes the module above: a wrong checksum below
# still fails the release.
FROM sniper AS cs16-archives

RUN apt-get update && \
	apt-get install -y --no-install-recommends wget ca-certificates unzip && \
	rm -rf /var/lib/apt/lists/*

# CS 1.6. AMX Mod X loads the game's old plugins; ReAPI lets them reach ReHLDS.
ENV REHLDS_URL=https://github.com/rehlds/ReHLDS/releases/download/3.15.0.896/rehlds-bin-3.15.0.896.zip
ENV REGAMEDLL_URL=https://github.com/rehlds/ReGameDLL_CS/releases/download/5.30.0.814/regamedll-bin-5.30.0.814.zip
ENV METAMOD_R_URL=https://github.com/rehlds/Metamod-R/releases/download/1.3.0.149/metamod-bin-1.3.0.149.zip
ENV REAPI_URL=https://github.com/rehlds/ReAPI/releases/download/5.29.0.358/reapi-bin-5.29.0.358.zip
# Changing this also changes the commit in shared/amxmodx/build-hamsandwich.sh.
ENV AMXMODX_URL=https://www.amxmodx.org/amxxdrop/1.9/amxmodx-1.9.0-git5303

WORKDIR /tmp/cs16

RUN wget -nv --timeout=30 --tries=3 $REHLDS_URL -O rehlds.zip && \
	wget -nv --timeout=30 --tries=3 $REGAMEDLL_URL -O regamedll.zip && \
	wget -nv --timeout=30 --tries=3 $METAMOD_R_URL -O metamod.zip && \
	wget -nv --timeout=30 --tries=3 $REAPI_URL -O reapi.zip && \
	wget -nv --timeout=30 --tries=3 ${AMXMODX_URL}-base-linux.tar.gz -O amxmodx.tar.gz && \
	wget -nv --timeout=30 --tries=3 ${AMXMODX_URL}-cstrike-linux.tar.gz -O amxmodx-cstrike.tar.gz

COPY --from=hamsandwich-build /out/hamsandwich_amxx_i386.so ./

FROM cs16-archives AS cs16-downloads

RUN mkdir -p /opt/cs16-rehlds /opt/cs16-regamedll /opt/cs16-addons && \
	printf '%s  %s\n' \
		997baeb7ef3842dab3e034d82dc651ebfe560c23b158adce660a6b97976b4e2b rehlds.zip \
		457f5c96a4d10280fcad47f106cbd5be86363a47df1ccab91c514e9d1bc6fd18 regamedll.zip \
		ede7f59c4e0220afe8c02aa348a130cce527f87d36ffdb674e37a501ce57be94 metamod.zip \
		f33a7435540bea8706db3fa948e51a85b511f5b18c383b97402a204dc5419195 reapi.zip \
		1ed6898ced2c1fcf225c288b94effc19917e987b284e42911587738ee3c93699 amxmodx.tar.gz \
		a2a5ef44bb366a90adf432c708ac49eb63b4b44d7b0de123e8cd52395d27b8e9 amxmodx-cstrike.tar.gz \
		| sha256sum -c - && \
	unzip -q rehlds.zip 'bin/linux32/*' -d rehlds && \
	cp -R rehlds/bin/linux32/. /opt/cs16-rehlds && \
	unzip -q regamedll.zip 'bin/linux32/cstrike/*' -d regamedll && \
	cp -R regamedll/bin/linux32/cstrike/. /opt/cs16-regamedll && \
	tar -xz -C /opt/cs16-addons -f amxmodx.tar.gz && \
	tar -xz -C /opt/cs16-addons -f amxmodx-cstrike.tar.gz && \
	unzip -qo metamod.zip 'addons/*' -d /opt/cs16-addons && \
	unzip -qo reapi.zip 'addons/*' -d /opt/cs16-addons && \
	cp hamsandwich_amxx_i386.so /opt/cs16-addons/addons/amxmodx/modules/ && \
	echo "linux addons/amxmodx/dlls/amxmodx_mm_i386.so" > /opt/cs16-addons/addons/metamod/plugins.ini && \
	sed -i -E '/^amx_(scrollmsg|imessage) /d' /opt/cs16-addons/addons/amxmodx/configs/amxx.cfg

# The last release's CS 1.6 files; releases before them have empty folders.
FROM ghcr.io/5stackgg/game-server-css:latest AS cs16-previous

RUN rm -rf /opt/match-cs16 /opt/access-amxmodx /opt/community-amxmodx && \
	mkdir -p /opt/cs16-rehlds /opt/cs16-regamedll /opt/cs16-addons

FROM ${CS16_STAGE} AS cs16

# Our own plugins are always compiled from this release's source. Only a last
# release from before CS 1.6 has no compiler, and then no CS 1.6 server starts.
# The compiler reports a missing include but exits 0 and writes a file.
COPY apps/match-cs16 /opt/match-cs16
COPY apps/access-amxmodx /opt/access-amxmodx
COPY apps/community-amxmodx /opt/community-amxmodx
RUN if [ ! -d /opt/cs16-addons/addons ]; then exit 0; fi && \
	cd /opt/cs16-addons/addons/amxmodx/scripting && \
	{ ./amxxpc /opt/match-cs16/fivestack_match.sma -o/opt/match-cs16/fivestack_match.amxx && \
	./amxxpc /opt/community-amxmodx/fivestack_community.sma -o/opt/community-amxmodx/fivestack_community.amxx && \
	./amxxpc /opt/access-amxmodx/fivestack_access.sma -o/opt/access-amxmodx/fivestack_access.amxx; } > /tmp/amxxpc.log; \
	cat /tmp/amxxpc.log && \
	! grep -E ' error [0-9]+:' /tmp/amxxpc.log && \
	test -s /opt/match-cs16/fivestack_match.amxx && \
	test -s /opt/community-amxmodx/fivestack_community.amxx && \
	test -s /opt/access-amxmodx/fivestack_access.amxx

# New stage for creating the zip file
FROM debian:bookworm-slim AS zip-creator

RUN apt-get update && \
    apt-get install -y --no-install-recommends zip && \
    rm -rf /var/lib/apt/lists/*

WORKDIR /zip-content

COPY --from=build /mod/release ./addons/counterstrikesharp/plugins/FiveStack/./

RUN zip -r /mod-release.zip .

WORKDIR /player-management-zip-content

COPY --from=player-management-build /mod/release ./addons/counterstrikesharp/plugins/PlayerManagement/./

RUN zip -r /player-management-release.zip .

FROM sniper

ENV DATA_DIR="/serverdata"
ENV STEAMCMD_DIR="${DATA_DIR}/steamcmd"
ENV BASE_SERVER_DIR="${DATA_DIR}/serverfiles"
ENV INSTANCE_SERVER_DIR="/opt/instance"

ENV LD_LIBRARY_PATH="/opt/instance/game/bin/linuxsteamrt64:/opt/instance/bin:"

ENV AUTOLOAD_PLUGINS=true
ENV PLUGINS_DIR="/opt/custom-plugins"

ENV INSTALL_5STACK_PLUGIN=true
ENV RCON_ONLY=false
ENV INSTALL_PLAYER_MANAGEMENT_PLUGIN=false

ENV GAME_ID="730"
ENV GAME_PARAMS=""
ENV GAME_PORT=27015
ENV VALIDATE=false
ENV USER=steam

ENV STEAM_USER="anonymous"
ENV STEAM_PASSWORD=""

ENV SERVER_ID=""
ENV DEFAULT_MAP="de_inferno"

ENV STEAM_RELAY="false"

ENV SERVER_TYPE="Ranked"
ENV HIBERNATE_WHEN_EMPTY="false"

ENV METAMOD_URL=https://github.com/alliedmodders/metamod-source/releases/download/2.0.0.1496/mmsource-2.0.0-git1496-linux.tar.gz
ENV COUNTER_STRIKE_SHARP_URL=https://github.com/roflmuffin/CounterStrikeSharp/releases/download/v1.0.381/counterstrikesharp-with-runtime-linux-1.0.381.zip

ENV METAMOD_CSGO_URL=https://mms.alliedmods.net/mmsdrop/1.12/mmsource-1.12.0-git1219-linux.tar.gz
# CS:GO stays on SourceMod 1.12 stable: 1.13 (git7484) segfaults CS:GO at map
# load. AlliedMods prunes old 1.12 builds too, just far slower than 1.13's.
ENV SOURCEMOD_CSGO_URL=https://sm.alliedmods.net/smdrop/1.12/sourcemod-1.12.0-git7260-linux.tar.gz
ENV NO_LOBBY_RESERVATION_URL=https://github.com/nuxencs/NoLobbyReservation/releases/download/v0.0.1/NoLobbyReservation.zip

# steamcmd's 32-bit deps and .NET's libicu67 already ship in the sniper image
# as i386 multiarch packages, so no lib32* / libicu-dev here.
RUN apt-get update && \
	apt-get install -y --no-install-recommends \
	wget locales procps jq ca-certificates curl unzip bzip2 rsync lsof && \
	echo "en_US.UTF-8 UTF-8" > /etc/locale.gen && \
	locale-gen && \
	rm -rf /var/lib/apt/lists/*

# bullseye's ca-certificates never got Debian's fix for the compromised eMudhra
# intermediates (12 and 13 dropped both roots), and the plugins reach the api
# over HTTPS through .NET, which trusts this store. Make the same edit Debian
# did; the ls fails the build if Valve's package names the roots differently.
RUN sed -i -e 's|^mozilla/Comodo_AAA_Services_root\.crt$|!&|' \
	-e 's|^mozilla/emSign_ECC_Root_CA_-_G3\.crt$|!&|' /etc/ca-certificates.conf && \
	update-ca-certificates --fresh && \
	! ls /etc/ssl/certs | grep -qE 'AAA|emSign_ECC_Root_CA_-_G3'

ENV LANG=en_US.UTF-8
ENV LANGUAGE=en_US:en
ENV LC_ALL=en_US.UTF-8

RUN mkdir -p $DATA_DIR $STEAMCMD_DIR $BASE_SERVER_DIR $INSTANCE_SERVER_DIR && \
	useradd -d $DATA_DIR -s /bin/bash $USER && \
	ulimit -n 2048

RUN mkdir -p /opt/metamod /opt/counterstrikesharp && \
	wget -q $METAMOD_URL -O /tmp/metamod.tar.gz && \
	tar -xz -C /opt/metamod -f /tmp/metamod.tar.gz && \
	rm /tmp/metamod.tar.gz && \
	wget -q $COUNTER_STRIKE_SHARP_URL -O /tmp/counterstrikesharp.zip && \
	unzip -q /tmp/counterstrikesharp.zip -d /opt/counterstrikesharp && \
	rm /tmp/counterstrikesharp.zip


RUN mkdir -p /opt/csgo-metamod /opt/csgo-sourcemod /opt/csgo-no-lobby-reservation && \
	wget -q $METAMOD_CSGO_URL -O /tmp/metamod-csgo.tar.gz && \
	tar -xz -C /opt/csgo-metamod -f /tmp/metamod-csgo.tar.gz && \
	rm /tmp/metamod-csgo.tar.gz && \
	wget -q $SOURCEMOD_CSGO_URL -O /tmp/sourcemod-csgo.tar.gz && \
	tar -xz -C /opt/csgo-sourcemod -f /tmp/sourcemod-csgo.tar.gz && \
	rm /tmp/sourcemod-csgo.tar.gz && \
	wget -q $NO_LOBBY_RESERVATION_URL -O /tmp/no-lobby-reservation.zip && \
	unzip -q /tmp/no-lobby-reservation.zip -d /opt/csgo-no-lobby-reservation && \
	rm /tmp/no-lobby-reservation.zip

COPY shared/gamedata/csgo /opt/csgo-sourcemod/addons/sourcemod/gamedata/core.games/custom

COPY --from=sourcemod-plugins /opt/match-css /opt/match-css
COPY --from=sourcemod-plugins /opt/access-sourcemod /opt/access-sourcemod
COPY --from=sourcemod-plugins /opt/teams-sourcemod /opt/teams-sourcemod
COPY --from=sourcemod-plugins /opt/community-sourcemod /opt/community-sourcemod
COPY --from=cs16 /opt/cs16-rehlds /opt/cs16-rehlds
COPY --from=cs16 /opt/cs16-regamedll /opt/cs16-regamedll
COPY --from=cs16 /opt/cs16-addons /opt/cs16-addons
COPY --from=cs16 /opt/match-cs16 /opt/match-cs16
COPY --from=cs16 /opt/access-amxmodx /opt/access-amxmodx
COPY --from=cs16 /opt/community-amxmodx /opt/community-amxmodx

COPY shared/cfg /opt/server-cfg
COPY apps/counterstrikesharp/cfg /opt/server-cfg
COPY shared/scripts /opt/scripts
COPY apps/counterstrikesharp/scripts /opt/scripts
COPY --from=build /mod/release /opt/mod
COPY --from=player-management-build /mod/release /opt/player-management

RUN mv /opt/metamod/addons /opt/addons && \
	cp -R /opt/counterstrikesharp/addons/metamod /opt/addons && \
	cp -R /opt/counterstrikesharp/addons/counterstrikesharp /opt/addons && \
	mkdir -p /opt/addons/counterstrikesharp/plugins && \
	rm -rf /opt/metamod /opt/counterstrikesharp

# Recorded in crash reports, since servers run the moving :latest tag.
ARG RELEASE_VERSION
ENV RELEASE_VERSION=${RELEASE_VERSION}
ENV GAME_SERVER_IMAGE="game-server-css"

ENTRYPOINT ["/bin/bash", "-c", "/opt/scripts/setup.sh && /opt/scripts/server.sh"]