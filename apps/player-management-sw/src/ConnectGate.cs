using System.Runtime.InteropServices;
using FiveStack.Enums;
using FiveStack.Utilities;
using Microsoft.Extensions.Logging;
using SwiftlyS2.Shared.Memory;

namespace PlayerManagement;

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
public delegate nint ConnectClientDelegate(
    nint server,
    nint name,
    nint address,
    nint netInfo,
    nint connectMsg,
    nint password,
    nint authTicket,
    int authTicketLength,
    bool isLowViolence
);

// A restricted server's door: the ConnectClient hook the match and practice
// plugins use, deciding against the panel's access list. A community server
// never loads either of those, so this is the only hook on it.
public partial class PlayerManagementPlugin
{
    private static readonly nint RefusedPasswordBuffer = Marshal.StringToCoTaskMemUTF8(
        ConnectRefusal.Password
    );

    /**
     * FiveStack_ConnectClient in shared/gamedata/fivestack.gamedata.json, which
     * ships with the plugin and which the gamedata validator checks after every
     * game update.
     *
     * Function signature:
     * <pre>
     * virtual CServerSideClientBase* CNetworkGameServerBase::ConnectClient(
     *     const char* name,
     *     ns_address* address,
     *     void* netInfo,
     *     C2S_CONNECT_Message* connectMsg,
     *     const char* password,
     *     const byte* authTicket,
     *     int authTicketLength,
     *     bool isLowViolence
     * );
     * </pre>
     */
    private const string ConnectClientSignature = "FiveStack_ConnectClient";

    private IUnmanagedFunction<ConnectClientDelegate>? _connectClientFunc;
    private Guid _connectClientHookId;

    private nint _passwordBuffer = nint.Zero;
    private string? _bufferedPassword;

    private void InstallConnectGate()
    {
        try
        {
            GamedataSignature? signature = GamedataUtility.Load(
                Core.PluginPath,
                ConnectClientSignature
            );

            nint? found =
                signature == null
                    ? null
                    : Core.Memory.GetAddressBySignature(signature.Library, signature.Pattern);

            if (found == null || found == nint.Zero)
            {
                _logger.LogError(
                    "ConnectClient signature not found; access lists are only enforced by kicking after join"
                );
                return;
            }

            _connectClientFunc = Core.Memory.GetUnmanagedFunctionByAddress<ConnectClientDelegate>(
                found.Value
            );

            _connectClientHookId = _connectClientFunc.AddHook(next =>
                (
                    server,
                    name,
                    address,
                    netInfo,
                    connectMsg,
                    password,
                    authTicket,
                    authTicketLength,
                    isLowViolence
                ) =>
                {
                    nint swapped = OnConnectClient(name, authTicket, authTicketLength);

                    return next()(
                        server,
                        name,
                        address,
                        netInfo,
                        connectMsg,
                        swapped != nint.Zero ? swapped : password,
                        authTicket,
                        authTicketLength,
                        isLowViolence
                    );
                }
            );

            _logger.LogInformation("ConnectClient hook installed for access lists");
        }
        catch (Exception error)
        {
            _connectClientFunc = null;
            _logger.LogError(
                error,
                "unable to hook ConnectClient; access lists are only enforced by kicking after join"
            );
        }
    }

    private void UninstallConnectGate()
    {
        try
        {
            if (_connectClientFunc != null && _connectClientHookId != Guid.Empty)
            {
                _connectClientFunc.RemoveHook(_connectClientHookId);
            }
        }
        catch (Exception error)
        {
            _logger.LogError(error, "unable to remove the ConnectClient hook");
        }

        _connectClientFunc = null;
        _connectClientHookId = Guid.Empty;

        if (_passwordBuffer != nint.Zero)
        {
            Marshal.FreeCoTaskMem(_passwordBuffer);
            _passwordBuffer = nint.Zero;
            _bufferedPassword = null;
        }
    }

    // The password to connect with in place of the client's, or nint.Zero to
    // keep it. Anything thrown here would unwind through the engine, so a
    // failure leaves the connect exactly as the client sent it.
    private nint OnConnectClient(nint name, nint authTicket, int authTicketLength)
    {
        try
        {
            ulong steamId = ServerAccessBook.TicketSteamId(authTicket, authTicketLength);
            eServerAccess access = _access.Decide(steamId.ToString());
            eSeatDecision seat =
                access == eServerAccess.Denied ? eSeatDecision.Admit : SeatFor(steamId);

            // Without a password there is no clean refusal at the door (an
            // empty ticket loops, and OnClientConnected can't carry a reason),
            // so a refused player is let in and kicked with the reason by Enforce.
            bool refuse =
                (access == eServerAccess.Denied || seat == eSeatDecision.RefuseFull)
                && ConnectRefusal.ByPassword(Core.ConVar.Find<string>("sv_password")?.Value);

            if (steamId != 0 && !refuse)
            {
                // Its own guard: a failure here must not skip the password swap.
                try
                {
                    _access.Connecting(
                        steamId.ToString(),
                        access == eServerAccess.Denied,
                        Humans().Any(player => SteamIdOf(player) == steamId)
                    );
                    _seats.Connecting(steamId.ToString(), seat, DateTime.UtcNow);
                }
                catch (Exception error)
                {
                    _logger.LogError(error, "access bookkeeping failed for {steamId}", steamId);
                }
            }

            if (seat != eSeatDecision.Admit)
            {
                _logger.LogInformation(
                    "connect {steamId} '{name}': {seat} with the server full | refused at the door: {refused}",
                    steamId,
                    Marshal.PtrToStringUTF8(name) ?? "",
                    seat,
                    refuse
                );
            }

            if (access is eServerAccess.Unknown or eServerAccess.Open)
            {
                return refuse ? RefusedPasswordBuffer : nint.Zero;
            }

            nint password = access == eServerAccess.Allowed ? ServerPassword() : nint.Zero;

            _logger.LogInformation(
                "connect {steamId} '{name}': {access} by access list {version} | password swapped: {swapped}",
                steamId,
                Marshal.PtrToStringUTF8(name) ?? "",
                access,
                _access.Snapshot().Version,
                password != nint.Zero
            );

            return refuse ? RefusedPasswordBuffer : password;
        }
        catch (Exception error)
        {
            _logger.LogError(error, "access check failed; leaving the connect to the engine");

            return nint.Zero;
        }
    }

    // Everyone already holding or taking a seat, not counting an earlier
    // session of the same player.
    private eSeatDecision SeatFor(ulong steamId)
    {
        ReservedSeatsConfig? seats = _access.Seats();

        if (seats == null)
        {
            return eSeatDecision.Admit;
        }

        string id = steamId.ToString();
        List<SeatClient> clients = SeatClients();

        // Already in, and connecting again.
        if (clients.Any(client => client.AuthorizedSteamId == id))
        {
            return eSeatDecision.Admit;
        }

        int occupied = clients.Count(client =>
            client.ClaimedSteamId != id && client.AuthorizedSteamId != id
        );

        return ReservedSeats.Decide(seats, id, occupied);
    }

    // Read at connect time: the owner can change sv_password over RCON while
    // the server hibernates, when nothing on a tick would notice.
    private nint ServerPassword()
    {
        string password = Core.ConVar.Find<string>("sv_password")?.Value ?? "";

        if (password.Length == 0)
        {
            return nint.Zero;
        }

        if (password != _bufferedPassword)
        {
            if (_passwordBuffer != nint.Zero)
            {
                Marshal.FreeCoTaskMem(_passwordBuffer);
            }

            _passwordBuffer = Marshal.StringToCoTaskMemUTF8(password);
            _bufferedPassword = password;
        }

        return _passwordBuffer;
    }
}
