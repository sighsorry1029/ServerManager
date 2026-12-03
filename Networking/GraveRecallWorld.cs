using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
using ServerManager.Commands;
using ServerManager.Events;
using UnityEngine;

namespace ServerManager;

// One world operation at a time. Only the Unity thread accesses these objects.
internal static class GraveRecallWorld
{
    internal const string OwnerAction = "_sm_grave_move_v1";
    private const int RemoteSeconds = 8;
    private const int OperationSeconds = 12; // Leave time for the command adapters' 15s reply window.
    private static Run? _active;

    private sealed class Run
    {
        internal readonly ZDOMan World = ZDOMan.instance;
        internal readonly ZNet Network = ZNet.instance;
        internal readonly long Epoch = ServerEventRuntime.CommandWorldEpoch;
        internal readonly long Deadline = Stopwatch.GetTimestamp() + OperationSeconds * Stopwatch.Frequency;
        internal readonly List<ZDO> Page = new();
        internal readonly HashSet<ZDOID> Seen = new();
        internal readonly List<ZDOID> Graves = new();
        internal readonly Dictionary<Guid, Remote> Pending = new();
        internal readonly TaskCompletionSource<ServerManagerCommandResult> Completion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal HashSet<long> Owners = null!;
        internal Func<bool> Guard = null!;
        internal string PrefabName = null!;
        internal int PrefabHash;
        internal Vector3 Origin, Forward;
        internal bool Scanned;
        internal int Sector, Next, Moved, Busy, Skipped, Unconfirmed;
    }

    private sealed class Remote
    {
        internal ZRpc Rpc = null!;
        internal byte[] Session = null!;
        internal ZDOID Id;
        internal long Profile, Deadline;
        internal Vector3 Destination;
        internal bool Acknowledged;
        internal long Revision;
    }

    internal static Task<ServerManagerCommandResult> Move(HashSet<long> owners, Vector3 position,
        Quaternion rotation, Func<bool> stillAuthorizedAndTargetOnline)
    {
        if (_active != null)
            return Task.FromResult(ServerCommands.Failure("busy", "Another grave recall is in progress."));
        if (owners == null || owners.Count == 0 || owners.Contains(0L) || !Finite(position) ||
            ZNet.instance == null || !ZNet.instance.IsServer() || ZDOMan.instance == null || ZNetScene.instance == null ||
            !stillAuthorizedAndTargetOnline())
            return Task.FromResult(ServerCommands.Failure("target_unavailable", "The target or server world is unavailable."));
        GameObject? prefab = GetPlayerGravePrefab();
        if (prefab == null)
            return Task.FromResult(ServerCommands.Failure("grave_prefab_unavailable", "The player tombstone prefab is unavailable."));
        Vector3 forward = rotation * Vector3.forward;
        forward.y = 0f;
        if (!Finite(forward) || forward.sqrMagnitude < 0.001f)
            return Task.FromResult(ServerCommands.Failure("target_unavailable", "The target has no usable facing direction."));
        Run run = new() { Owners = new HashSet<long>(owners), Origin = position, Forward = forward.normalized,
            Guard = stillAuthorizedAndTargetOnline, PrefabName = prefab.name,
            PrefabHash = prefab.name.GetStableHashCode() };
        _active = run;
        return run.Completion.Task;
    }

    internal static void Tick()
    {
        Run? run = _active;
        if (run == null) return;
        try
        {
            if (run.Epoch != ServerEventRuntime.CommandWorldEpoch || !ReferenceEquals(run.Network, ZNet.instance) ||
                !ReferenceEquals(run.World, ZDOMan.instance) || ZNetScene.instance == null || !run.Guard())
            {
                Finish(run, "The world, target or authorization changed.");
                return;
            }
            if (Stopwatch.GetTimestamp() >= run.Deadline)
            {
                Finish(run, "The command time limit was reached.");
                return;
            }
            if (!run.Scanned)
            {
                // Each vanilla call scans at most about 400 occupied sectors. Copy IDs immediately:
                // scene instances and pooled ZDO objects can disappear between frames.
                long slice = Stopwatch.GetTimestamp() + Math.Max(1, Stopwatch.Frequency / 500);
                do
                {
                    run.Page.Clear();
                    run.Scanned = run.World.GetAllZDOsWithPrefabIterative(run.PrefabName, run.Page, ref run.Sector);
                    foreach (ZDO grave in run.Page)
                        if (Matches(grave, run.PrefabHash, run.Owners) && run.Seen.Add(grave.m_uid))
                            run.Graves.Add(grave.m_uid);
                } while (!run.Scanned && Stopwatch.GetTimestamp() < slice);
                run.Page.Clear();
                if (!run.Scanned) return;
                run.Graves.Sort();
            }
            if (run.Pending.Count > 0)
            {
                List<Guid> finished = new();
                long now = Stopwatch.GetTimestamp();
                foreach (var pair in run.Pending)
                {
                    Remote request = pair.Value;
                    ZDO? current = run.World.GetZDO(request.Id);
                    if (request.Acknowledged && Matches(current, run.PrefabHash, request.Profile) &&
                        current!.DataRevision >= request.Revision && AtDestination(current, request.Destination))
                    {
                        // A remote update within one sector need not move its sector index.
                        // Include the received anchor in the next normal world checkpoint.
                        run.World.SetDirtySector(current);
                        ++run.Moved;
                    }
                    else if (now > request.Deadline) ++run.Unconfirmed;
                    else continue;
                    finished.Add(pair.Key);
                }
                foreach (Guid id in finished) run.Pending.Remove(id);
            }
            // Bound both per-frame work and packets outstanding, even on very old worlds.
            for (int step = 0; step < 16 && run.Pending.Count < 32 && run.Next < run.Graves.Count; ++step)
            {
                int slot = run.Next++;
                try { Dispatch(run, slot); }
                catch (Exception error) when (!IntegrityCanonical.IsFatal(error))
                {
                    ++run.Unconfirmed;
                    ServerManagerPlugin.Log.LogWarning("Grave recall could not confirm a move (" + error.GetType().Name + ").");
                }
            }
            if (run.Next == run.Graves.Count && run.Pending.Count == 0) Finish(run);
        }
        catch (Exception error) when (!IntegrityCanonical.IsFatal(error))
        {
            Finish(run, "The world scan or move could not continue (" + error.GetType().Name + ").");
        }
    }

    private static bool Matches(ZDO? zdo, int hash, HashSet<long> owners) => zdo != null && zdo.IsValid() &&
        zdo.Persistent && zdo.GetPrefab() == hash && owners.Contains(zdo.GetLong(ZDOVars.s_owner, 0L));
    private static bool Matches(ZDO? zdo, int hash, long owner) => zdo != null && zdo.IsValid() &&
        zdo.Persistent && zdo.GetPrefab() == hash && owner != 0 && zdo.GetLong(ZDOVars.s_owner, 0L) == owner;

    private static void Dispatch(Run run, int slot)
    {
        ZDO? grave = run.World.GetZDO(run.Graves[slot]);
        if (!Matches(grave, run.PrefabHash, run.Owners)) { ++run.Skipped; return; }
        long profile = grave!.GetLong(ZDOVars.s_owner, 0L);
        Vector3 dest = Place(run.Origin, run.Forward, slot);
        if (!Finite(dest)) { ++run.Skipped; return; }
        long owner = grave.GetOwner();
        ZNetPeer? peer = owner == 0 || grave.IsOwner() ? null : run.Network.GetPeer(owner);
        if (peer == null)
        {
            // No live foreign owner can be using this container. Claim only after checking local/replicated use.
            string result = Apply(grave, dest, allowClaim: true);
            if (result == "grave_applied") ++run.Moved;
            else if (result == "grave_in_use") ++run.Busy;
            else ++run.Skipped;
            return;
        }
        // Only the owner can reliably test m_inUse, which changes before its replicated bit arrives.
        // Do not take over an active peer's inventory, even if the server sees an idle ZDO.
        var rpc = peer.m_rpc;
        if (rpc == null || !ServerManagerRuntime.GravePeerSession(rpc, out byte[] session))
        { ++run.Skipped; return; }
        var packet = new ZPackage();
        packet.Write(run.Network.GetWorldUID());
        packet.Write(grave.m_uid);
        packet.Write(profile);
        packet.Write(dest);
        long now = Stopwatch.GetTimestamp();
        long deadline = Math.Min(run.Deadline, now + RemoteSeconds * Stopwatch.Frequency);
        // Avoid sending an operation that already cannot receive a useful acknowledgement.
        if (deadline - now < Stopwatch.Frequency) { ++run.Skipped; return; }
        packet.Write(run.Network.GetTimeSeconds() + (deadline - now) / (double)Stopwatch.Frequency);
        Guid requestId = Guid.NewGuid();
        Remote request = new() { Id = grave.m_uid, Profile = profile, Destination = dest, Rpc = rpc, Session = session,
            Deadline = deadline };
        if (!ServerManagerRuntime.SendGraveOwnerRequest(rpc, requestId, Convert.ToBase64String(packet.GetArray())))
        { ++run.Unconfirmed; return; }
        run.Pending.Add(requestId, request);
    }

    // Compact rows expand in front of the player. Use the target's elevation even when
    // the dedicated server has no terrain colliders there or the player is inside a building.
    internal static Vector3 Place(Vector3 position, Vector3 forward, int slot)
    {
        int row = (int)Math.Sqrt(slot);
        int i = slot - row * row;
        int lateral = (i & 1) == 0 ? i / 2 : -(i + 1) / 2;
        Vector3 feet = position + forward * (2.25f + row * 1.5f) +
            Vector3.Cross(Vector3.up, forward) * (lateral * 1.5f);
        // FindFloor raycasts from one metre above the supplied point and may find a floor
        // far below a dungeon/bridge. Accept only a floor near the player's current level.
        if (ZoneSystem.instance != null && ZoneSystem.instance.FindFloor(feet, out float floor) &&
            Finite(floor) && Math.Abs(floor - position.y) <= 2f) feet.y = floor;
        return feet + Vector3.up * 0.35f;
    }

    private static bool Finite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);
    private static bool Finite(Vector3 v) => Finite(v.x) && Finite(v.y) && Finite(v.z);

    private static string Apply(ZDO grave, Vector3 dest, bool allowClaim)
    {
        ZNetView? view = ZNetScene.instance.FindInstance(grave);
        Rigidbody? body = null;
        if (view != null)
        {
            Container? container = view.GetComponent<Container>();
            if (!view.IsValid() || !ReferenceEquals(view.GetZDO(), grave) || view.GetComponent<TombStone>() == null ||
                container == null || (body = view.GetComponent<Rigidbody>()) == null) return "grave_changed";
            if (container.IsInUse()) return "grave_in_use";
        }
        if (grave.GetInt(ZDOVars.s_inUse, 0) != 0) return "grave_in_use";
        if (!grave.IsOwner())
        {
            if (!allowClaim || !ZNet.instance.IsServer() ||
                (grave.HasOwner() && ZNet.instance.GetPeer(grave.GetOwner()) != null)) return "grave_changed";
            grave.SetOwner(ZDOMan.GetSessionID());
            if (!grave.IsOwner()) return "grave_changed";
        }
        // PositionCheck resets a grave >4m from its stored spawn point. Keep the original ZDO,
        // inventory, character ownership and time-of-death; only physics/position are changed.
        grave.Set(ZDOVars.s_spawnPoint, dest);
        grave.SetPosition(dest);
        ClearVelocity(grave, ZDOVars.s_velHash);
        ClearVelocity(grave, ZDOVars.s_bodyVelHash);
        ClearVelocity(grave, ZDOVars.s_bodyAVelHash);
        if (view != null)
        {
            view.transform.position = dest;
            body!.position = dest;
            if (!body.isKinematic)
            {
                body.linearVelocity = Vector3.zero;
                body.angularVelocity = Vector3.zero;
            }
        }
        // Normal server sector replication invalidates the old sector and delivers the new one.
        // A remote owner must push its final state back even if the new sector is out of range.
        if (!ZNet.instance.IsServer()) ZDOMan.instance.ForceSendZDO(grave.m_uid);
        return "grave_applied";
    }

    private static void ClearVelocity(ZDO grave, int key)
    {
        if (grave.GetVec3(key, Vector3.zero).sqrMagnitude > 0f) grave.Set(key, Vector3.zero);
    }

    private static bool AtDestination(ZDO grave, Vector3 destination)
    {
        Vector3 delta = grave.GetPosition() - destination;
        return (grave.GetVec3(ZDOVars.s_spawnPoint, new Vector3(float.NaN, 0, 0)) - destination).sqrMagnitude < 0.001f &&
            Finite(delta) && delta.x * delta.x + delta.z * delta.z <= 16f && Math.Abs(delta.y) <= 6f;
    }

    internal static ServerManagerCommandResult Receive(string body, out long revision)
    {
        revision = 0;
        if (ZNet.instance == null || ZNet.instance.IsServer() || ZNetScene.instance == null ||
            ZDOMan.instance == null || body.Length != 64)
            return ServerCommands.Failure("grave_changed", "Grave request unavailable.");
        try
        {
            byte[] bytes = Convert.FromBase64String(body);
            if (bytes.Length != 48) return ServerCommands.Failure("grave_changed", "Invalid grave request.");
            var pkg = new ZPackage(bytes);
            long world = pkg.ReadLong();
            ZDOID id = pkg.ReadZDOID();
            long owner = pkg.ReadLong();
            Vector3 dest = pkg.ReadVector3();
            double remaining = pkg.ReadDouble() - ZNet.instance.GetTimeSeconds();
            if (world != ZNet.instance.GetWorldUID() || !Finite(dest) || !(remaining > 0 && remaining <= RemoteSeconds + 5))
                return ServerCommands.Failure("grave_changed", "The grave request expired or the world changed.");
            ZDO? grave = ZDOMan.instance.GetZDO(id);
            GameObject? prefab = GetPlayerGravePrefab();
            if (prefab == null || !Matches(grave, prefab.name.GetStableHashCode(), owner) || !grave!.IsOwner())
                return ServerCommands.Failure("grave_changed", "The grave or its network owner changed.");
            string result = Apply(grave, dest, allowClaim: false);
            revision = grave.DataRevision;
            return new ServerManagerCommandResult(result == "grave_applied", result, "", "", null!);
        }
        catch (Exception error) when (!IntegrityCanonical.IsFatal(error))
        { return ServerCommands.Failure("grave_unconfirmed", "Grave move could not be confirmed."); }
    }

    private static GameObject? GetPlayerGravePrefab()
    {
        // Use the same case-sensitive registered prefab as Player.CreateTombStone().
        // Other mods can create TombStone containers which are not player graves.
        GameObject? player = Game.instance != null ? Game.instance.m_playerPrefab : null;
        GameObject? grave = player != null ? player.GetComponent<Player>()?.m_tombstone : null;
        if (grave == null || ZNetScene.instance.GetPrefab(grave.name) != grave ||
            grave.GetComponent<TombStone>() == null || grave.GetComponent<Container>() == null) return null;
        return grave;
    }

    internal static bool Reply(ZRpc rpc, AdminPacket packet)
    {
        Run? run = _active;
        if (run == null || !run.Pending.TryGetValue(packet.RequestId, out Remote? request)) return false;
        if (!ReferenceEquals(request.Rpc, rpc) || !ProtocolByteUtil.FixedTimeEquals(request.Session, packet.SessionId)) return true;
        if (request.Acknowledged) return true;
        if (packet.Arguments[0] == "1" && packet.Arguments[1] == "grave_applied" &&
            packet.Revision >= 0 && packet.Revision <= uint.MaxValue)
        {
            request.Acknowledged = true;
            request.Revision = packet.Revision;
        }
        else
        {
            if (packet.Arguments[0] == "0" && packet.Arguments[1] == "grave_in_use") ++run.Busy;
            else if (packet.Arguments[0] == "0" && packet.Arguments[1] == "grave_changed") ++run.Skipped;
            else ++run.Unconfirmed;
            run.Pending.Remove(packet.RequestId);
        }
        return true; // Never forward a grave reply to the character-save action path.
    }

    internal static void Clear()
    {
        if (_active is Run run) Finish(run, "The server command session ended.");
    }

    private static void Finish(Run run, string? interrupted = null)
    {
        _active = null;
        run.Unconfirmed += run.Pending.Count;
        run.Skipped += run.Graves.Count - run.Next;
        bool success = interrupted == null && run.Unconfirmed == 0 && run.Busy == 0 && run.Skipped == 0;
        string text = $"Graves matched {run.Graves.Count}, moved {run.Moved}, in use {run.Busy}, skipped {run.Skipped}, unconfirmed {run.Unconfirmed}.";
        if (interrupted != null) text += " " + interrupted + (run.Scanned ? "" : " The search was incomplete.");
        if (run.Unconfirmed > 0) text += " Inspect the graves before retrying.";
        run.Completion.TrySetResult(new ServerManagerCommandResult(success,
            success ? (run.Moved > 0 ? "graves_moved" : "no_graves") : "grave_recall_incomplete", text, "", null!));
    }
}

internal static partial class ServerManagerRuntime
{
    internal static bool GravePeerSession(ZRpc rpc, out byte[] session)
    {
        if (IsAdminSession(rpc, out ConnectionSessionSnapshot snapshot, out _, false))
        { session = (byte[])snapshot.SessionId.Clone(); return true; }
        session = Array.Empty<byte>();
        return false;
    }

    internal static bool SendGraveOwnerRequest(ZRpc rpc, Guid id, string body) =>
        SendAdminPacket(rpc, new AdminPacket { Kind = AdminPacketKind.PlayerAction, RequestId = id,
            Arguments = new[] { GraveRecallWorld.OwnerAction, body } });

    // Called only after the existing channel validates direction, ready session, nonce and sequence.
    private static void ReceiveGraveOwnerAction(ZRpc rpc, AdminPacket packet)
    {
        long revision = 0;
        ServerManagerCommandResult result = _client == null || _deferredClientExit != null || _clientGameplayQuiescence != null ||
            packet.Arguments.Length != 2 ? ServerCommands.Failure("grave_changed", "The owner session is not ready.") :
            GraveRecallWorld.Receive(packet.Arguments[1], out revision);
        SendAdminResult(rpc, packet.RequestId, AdminPacketKind.PlayerResult, result, revision);
    }
}
