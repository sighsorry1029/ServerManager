using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using ServerManager.Commands;
using ServerManager.Events;
using UnityEngine;

namespace ServerManager;

internal static partial class ServerManagerRuntime
{
    private static Task<ServerManagerCommandResult> ExecuteGraveRecall(string[] args, CommandCaller caller)
    {
        Task<ServerManagerCommandResult> Fail(string code, string message) =>
            Task.FromResult(ServerCommands.Failure(code, message));
        ZNet? world = ZNet.instance;
        CharacterSnapshotService? service = _serverCharacterService;
        if (world == null || !world.IsServer() || ZDOMan.instance == null || ZNetScene.instance == null)
            return Fail("world_not_ready", "The managed world is not ready.");

        // A fresh dedicated server creates the character service only when its first peer joins.
        if (service == null) return Fail("target_not_found", "No managed online character is ready. No graves were moved.");

        bool byAccount = args[1] == "steamid";
        string selector;
        if (byAccount)
        {
            if (!TryAdminSteamSelector(args[2], out selector))
                return Fail("invalid_steamid", "Enter the target account's Steam64 ID.");
        }
        else
        {
            if (args[1] != "name") return Fail("invalid_selector", "Use steamid or name.");
            try { selector = CharacterNamePolicy.NormalizeAndValidate(args[2]); }
            catch (CharacterProtocolException) { return Fail("invalid_name", "Enter the full character name."); }
        }

        bool Matches(string account, string name) => byAccount
            ? string.Equals(account, CharacterSteamIdentity.AccountPrefix + selector, StringComparison.Ordinal)
            : string.Equals(name, selector, StringComparison.OrdinalIgnoreCase);

        int found = 0;
        CharacterSession? target = null;
        ZRpc? targetRpc = null;
        Player? host = null;
        foreach (ZNetPeer peer in world.GetPeers())
        {
            if (peer.m_rpc == null || !IsAdminSession(peer.m_rpc, out _, out ServerPeerIdentity peerIdentity, false) ||
                !service.TryGetServerSession(peer.m_rpc, out CharacterSession? session) || session == null || session.IsClosed ||
                session.Identity.AccountId != CharacterSteamIdentity.AccountPrefix + peerIdentity.HostId ||
                !Matches(session.Identity.AccountId, session.Identity.CharacterName)) continue;
            found++;
            target = session;
            targetRpc = peer.m_rpc;
        }
        if (!world.IsDedicated() && LocalHostCharacterRuntime.TryGetReadyHostCharacter(out CharacterSession? local, out Player? localPlayer) &&
            local != null && Matches(local.Identity.AccountId, local.Identity.CharacterName))
        {
            found++;
            target = local;
            host = localPlayer;
        }
        if (found != 1 || target == null)
            return Fail(found > 1 ? "ambiguous_target" : "target_not_found", found > 1
                ? "Multiple online characters match. Use the target's Steam64 ID."
                : "No matching online character is ready. No graves were moved.");

        bool SameSession() => _initialized && !_shuttingDown && ReferenceEquals(world, ZNet.instance) &&
            ReferenceEquals(service, _serverCharacterService) && !target.IsClosed &&
            !caller.Cancellation.IsCancellationRequested && caller.IsAuthorized();

        // The reference position can be a spectator/camera location and contains no facing.
        // Bind the actual spawned, living player object to the same validated profile and peer.
        ZDOID initialCharacter = ZDOID.None;
        bool TryPose(out Vector3 position, out Quaternion rotation)
        {
            position = default;
            rotation = default;
            if (!SameSession()) return false;
            ZDOID id;
            if (targetRpc == null)
            {
                if (!LocalHostCharacterRuntime.TryGetReadyHostCharacter(out CharacterSession? current, out Player? player) ||
                    !ReferenceEquals(current, target) || player == null || !ReferenceEquals(player, host) ||
                    player.IsDead() || player.IsTeleporting()) return false;
                id = player.GetZDOID();
                position = player.transform.position;
                rotation = player.transform.rotation;
            }
            else
            {
                if (!IsAdminSession(targetRpc, out _, out ServerPeerIdentity active, false) ||
                    !service.TryGetServerSession(targetRpc, out CharacterSession? session) || !ReferenceEquals(session, target) ||
                    target.Identity.AccountId != CharacterSteamIdentity.AccountPrefix + active.HostId) return false;
                id = active.Peer.m_characterID;
                if (id == ZDOID.None || ZDOMan.instance == null || Game.instance == null ||
                    Game.instance.m_playerPrefab == null || ZNetScene.instance == null) return false;
                ZDO zdo = ZDOMan.instance.GetZDO(id);
                if (zdo == null || !zdo.IsValid() || zdo.GetOwner() != active.PeerUid ||
                    ZNetScene.instance.GetPrefab(zdo.GetPrefab()) != Game.instance.m_playerPrefab ||
                    zdo.GetBool(ZDOVars.s_dead) || zdo.GetLong(ZDOVars.s_playerID) != target.PlayerId ||
                    !string.Equals(zdo.GetString(ZDOVars.s_playerName), target.Identity.CharacterName, StringComparison.Ordinal))
                    return false;
                position = zdo.GetPosition();
                rotation = zdo.GetRotation();
            }
            if (id == ZDOID.None || (initialCharacter != ZDOID.None && initialCharacter != id)) return false;
            initialCharacter = id;
            return true;
        }

        if (!TryPose(out Vector3 origin, out Quaternion facing))
            return Fail("target_not_ready", "The target must be alive and spawned. No graves were moved.");
        HashSet<long> owners;
        try { owners = service.GetGraveOwnerIds(target.Identity, target.PlayerId, byAccount); }
        catch (CharacterStorageException)
        {
            return Fail("profiles_unavailable", "Cannot verify stored character IDs. Check character storage or retry after the world checkpoint. No graves were moved.");
        }
        catch (CharacterProtocolException)
        {
            return Fail("unverified_owner", "Character ownership is missing, conflicting or invalid. No graves were moved.");
        }
        return GraveRecallWorld.Move(owners, origin, facing, () => TryPose(out _, out _));
    }
}
