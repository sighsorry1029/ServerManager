// Source-linked boundary test. Unity, authenticated sessions, profile storage and the
// world movement sink are fixtures. The target resolution and its deferred guard are production code.
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using ServerManager.Commands;
using ServerManager.Events;
using UnityEngine;

namespace UnityEngine
{
    internal struct Vector3 { internal float x, y, z; internal Vector3(float x,float y,float z) { this.x=x; this.y=y; this.z=z; } }
    internal struct Quaternion { internal float x,y,z,w; internal Quaternion(float x,float y,float z,float w) {this.x=x; this.y=y; this.z=z; this.w=w;} }
    internal sealed class Transform { internal Vector3 position; internal Quaternion rotation; }
}
namespace ServerManager.Events { internal sealed class ServerManagerCommandResult { internal string Code=""; } }
namespace ServerManager.Commands
{
    internal sealed class CommandCaller { internal bool Allowed = true; internal CancellationToken Cancellation; internal bool IsAuthorized() => Allowed; }
    internal static class ServerCommands { internal static ServerManagerCommandResult Failure(string code,string text) => new() { Code=code }; }
}
namespace ServerManager
{
    internal enum ZDOID { None, First, Second, Respawn }
    internal sealed class ZRpc { internal bool Ready = true; }
    internal sealed class ZNetPeer { internal ZRpc m_rpc=new(); internal ZDOID m_characterID; }
    internal sealed class ServerPeerIdentity { internal string HostId=""; internal long PeerUid; internal ZNetPeer Peer=null!; }
    internal sealed class ZNet
    {
        internal static ZNet instance = null!; internal bool Dedicated = true;
        internal readonly List<ZNetPeer> Peers = new();
        internal bool IsServer() => true; internal bool IsDedicated()=>Dedicated; internal List<ZNetPeer> GetPeers()=>Peers;
    }
    internal static class ZDOVars { internal const int s_dead=1,s_playerID=2,s_playerName=3; }
    internal sealed class ZDO
    {
        internal bool Dead, Valid=true; internal long Owner, Profile; internal int Prefab=101; internal string Name="";
        internal Vector3 Position=new(11,22,33); internal Quaternion Rotation=new(0,.6f,0,.8f);
        internal bool IsValid()=>Valid; internal long GetOwner()=>Owner; internal int GetPrefab()=>Prefab;
        internal bool GetBool(int k)=>k==ZDOVars.s_dead ? Dead : throw new ArgumentException();
        internal long GetLong(int k)=>k==ZDOVars.s_playerID ? Profile : throw new ArgumentException();
        internal string GetString(int k)=>k==ZDOVars.s_playerName ? Name : throw new ArgumentException();
        internal Vector3 GetPosition()=>Position; internal Quaternion GetRotation()=>Rotation;
    }
    internal sealed class ZDOMan
    {
        internal static ZDOMan instance=null!;
        internal readonly Dictionary<ZDOID,ZDO> Scene=new();
        internal ZDO GetZDO(ZDOID id)=>Scene.TryGetValue(id,out ZDO zdo) ? zdo : null!;
    }
    internal sealed class Game { internal static Game instance=null!; internal readonly object m_playerPrefab=new(); }
    internal sealed class ZNetScene
    {
        internal static ZNetScene instance=null!;
        internal object? GetPrefab(int key)=>key==101 ? Game.instance.m_playerPrefab : null;
    }
    internal sealed class Player
    {
        internal readonly Transform transform=new(); internal bool Dead, Teleporting; internal ZDOID Id=ZDOID.First;
        internal bool IsDead()=>Dead; internal bool IsTeleporting()=>Teleporting; internal ZDOID GetZDOID()=>Id;
    }
    internal sealed class CharacterIdentity
    {
        internal string AccountId, CharacterName;
        internal CharacterIdentity(string a,string n){ AccountId=a; CharacterName=n; }
        internal bool EqualsIdentity(CharacterIdentity i)=>AccountId==i.AccountId && CharacterName==i.CharacterName;
    }
    internal static class CharacterSteamIdentity {internal const string AccountPrefix="steamworks:";}
    internal static class CharacterNamePolicy
    {
        internal static string NormalizeAndValidate(string name)=>name.Length>=3 ? name : throw new CharacterProtocolException("short name");
    }
    internal sealed class CharacterSession
    {
        internal CharacterIdentity Identity=null!; internal long PlayerId; internal bool IsClosed;
    }
    internal sealed class CharacterProtocolException : Exception { internal CharacterProtocolException(string m):base(m){} }
    internal sealed class CharacterStorageException : Exception {}
    internal sealed class CharacterSnapshotService
    {
        internal readonly Dictionary<ZRpc,CharacterSession> Sessions=new();
        internal readonly List<(CharacterIdentity Identity, long Id)> Profiles=new();
        internal int Reads;
        internal bool TryGetServerSession(ZRpc peer,out CharacterSession? session)=>Sessions.TryGetValue(peer,out session);
        internal HashSet<long> GetGraveOwnerIds(CharacterIdentity target,long id,bool all)
        {
            Reads++;
            var resolver=new GraveRecallProfiles(target,id,all);
            foreach (var pair in Profiles) resolver.Observe(pair.Identity,pair.Id);
            return resolver.GetVerifiedIds();
        }
    }
    internal static class LocalHostCharacterRuntime
    {
        internal static Player? Host; internal static CharacterSession? Session;
        internal static bool TryGetReadyHostCharacter(out CharacterSession? session,out Player? player)
        { session=Session; player=Host; return session!=null && player!=null; }
    }
    internal static class GraveRecallWorld
    {
        internal static int Calls;
        internal static HashSet<long> Selected=null!; internal static Vector3 Origin; internal static Quaternion Rotation;
        internal static Func<bool>? Guard;
        internal static Task<ServerManagerCommandResult> Move(HashSet<long> owners,Vector3 pos,Quaternion rot,Func<bool> guard)
        {
            Calls++; Selected=owners; Origin=pos; Rotation=rot; Guard=guard;
            return Task.FromResult(new ServerManagerCommandResult { Code="move_received" });
        }
    }

    internal static partial class ServerManagerRuntime
    {
        private const string SteamA="76561198000000001", SteamB="76561198000000002";
        private const string NumericName=SteamB;
        private static CharacterSnapshotService? _serverCharacterService; private static bool _initialized,_shuttingDown;
        private static readonly Dictionary<ZRpc,ServerPeerIdentity> Identities=new();
        private static bool IsAdminSession(ZRpc peer,out object ignored,out ServerPeerIdentity identity,bool requireAdmin)
        { ignored=null!; return Identities.TryGetValue(peer,out identity) && peer.Ready && !requireAdmin; }
        private static bool TryAdminSteamSelector(string selector,out string account)
        {account=selector; return selector==SteamA || selector==SteamB;}
        private static int checks;
        private static CommandCaller caller=new();
        private static void Check(bool condition,string what) { checks++; if(!condition) throw new Exception(what); }
        private static void Reset()
        {
            _initialized=true; _shuttingDown=false; _serverCharacterService=new(); Identities.Clear();
            ZNet.instance=new(); Game.instance=new(); ZNetScene.instance=new(); ZDOMan.instance=new();
            LocalHostCharacterRuntime.Host=null; LocalHostCharacterRuntime.Session=null; caller=new();
            GraveRecallWorld.Guard=null; GraveRecallWorld.Calls=0;
        }
        private static CharacterSession Session(string account,string name,long id)
        {
            var session=new CharacterSession {Identity=new CharacterIdentity("steamworks:"+account,name), PlayerId=id};
            _serverCharacterService!.Profiles.Add((session.Identity,id)); return session;
        }
        private static ZNetPeer Add(string account,string name,long id,ZDOID zid)
        {
            var peer=new ZNetPeer {m_characterID=zid}; ZNet.instance.Peers.Add(peer);
            long peerId=(long)zid+123;
            Identities[peer.m_rpc]=new() { HostId=account, PeerUid=peerId, Peer=peer };
            _serverCharacterService!.Sessions[peer.m_rpc]=Session(account,name,id);
            ZDOMan.instance.Scene[zid]=new() {Name=name,Profile=id,Owner=peerId};
            return peer;
        }
        private static string Run(string mode,string value)=>ExecuteGraveRecall(new[]{"graverecall",mode,value},caller).GetAwaiter().GetResult().Code;
        private static void Reject(string mode,string value,string code)
        { int calls=GraveRecallWorld.Calls; Check(Run(mode,value)==code,code); Check(GraveRecallWorld.Calls==calls,"Rejected request moved graves"); }
        private static void PeerCases()
        {
            Reset();
            var a=Add(SteamA,NumericName,401,ZDOID.First); var b=Add(SteamB,"Other Viking",402,ZDOID.Second);
            Session(SteamA,"Alt Name",403);
            Check(Run("name",NumericName)=="move_received" && GraveRecallWorld.Selected.SetEquals(new long[]{401}),"Numeric name selected the wrong Steam account or alt.");
            Check(Run("steamid",SteamA)=="move_received" && GraveRecallWorld.Selected.SetEquals(new long[]{401,403}),"Account-wide owner selection");
            Check(GraveRecallWorld.Origin.Equals(ZDOMan.instance.Scene[ZDOID.First].Position) &&
                GraveRecallWorld.Rotation.Equals(ZDOMan.instance.Scene[ZDOID.First].Rotation),"Remote ZDO position and rotation passed intact");
            Check(Run("steamid",NumericName)=="move_received" && GraveRecallWorld.Selected.SetEquals(new long[]{402}),"SteamID with same spelling selected a character name");
            Check(Run("name","other viking")=="move_received","Complete literal name lookup should ignore case");
            Reject("name","Viking","target_not_found");
            Reject("steamid","invalid","invalid_steamid");
            _serverCharacterService!.Sessions[b.m_rpc].Identity.CharacterName=NumericName;
            Reject("name",NumericName,"ambiguous_target");
            b.m_rpc.Ready=false;
            var actor=ZDOMan.instance.Scene[ZDOID.First];
            actor.Dead=true; Reject("name",NumericName,"target_not_ready"); actor.Dead=false;
            actor.Profile++; Reject("name",NumericName,"target_not_ready"); actor.Profile--;
            actor.Name="Stale"; Reject("name",NumericName,"target_not_ready"); actor.Name=NumericName;
            actor.Owner++; Reject("name",NumericName,"target_not_ready"); actor.Owner--;
            actor.Prefab=999; Reject("name",NumericName,"target_not_ready"); actor.Prefab=101;
            Identities[a.m_rpc].HostId=SteamB; Reject("name",NumericName,"target_not_found"); Identities[a.m_rpc].HostId=SteamA;
            caller.Allowed=false; Reject("steamid",SteamA,"target_not_ready"); caller.Allowed=true;
            Check(Run("name",NumericName)=="move_received" && GraveRecallWorld.Guard!(),"Deferred remote guard initially valid");
            var guard=GraveRecallWorld.Guard!;
            caller.Allowed=false; Check(!guard(),"Revoked admin after acceptance"); caller.Allowed=true;
            a.m_rpc.Ready=false; Check(!guard(),"No ready session after acceptance"); a.m_rpc.Ready=true;
            var session=_serverCharacterService.Sessions[a.m_rpc];
            _serverCharacterService.Sessions[a.m_rpc]=Session(SteamA,NumericName,401);
            Check(!guard(),"Replaced session with same data"); _serverCharacterService.Sessions[a.m_rpc]=session;
            session.IsClosed=true; Check(!guard(),"Closed session"); session.IsClosed=false;
            ZDOMan.instance.Scene[ZDOID.Respawn]=actor; a.m_characterID=ZDOID.Respawn;
            Check(!guard(),"Respawned player cannot reuse a command for the prior player object");
            a.m_characterID=ZDOID.First; Check(guard(),"Fixture must restore the original valid target");
            caller.Cancellation=new CancellationToken(true); Check(!guard(),"Retired adapter"); caller.Cancellation=default;
            ZNet.instance=new(); Check(!guard(),"World replacement");
        }
        private static void HostCases()
        {
            Reset(); ZNet.instance.Dedicated=false;
            LocalHostCharacterRuntime.Session=Session(SteamA,"Host Viking",25);
            var host=LocalHostCharacterRuntime.Host=new Player();
            host.transform.position=new(-5,18,4); host.transform.rotation=new(0,-.6f,0,.8f);
            Check(Run("name","Host Viking")=="move_received" && GraveRecallWorld.Selected.SetEquals(new long[]{25}),"Listen host selected");
            Check(GraveRecallWorld.Origin.Equals(host.transform.position) && GraveRecallWorld.Rotation.Equals(host.transform.rotation),"Host transform passed intact");
            var guard=GraveRecallWorld.Guard!; Check(guard(),"Initial host guard");
            host.Dead=true; Check(!guard(),"Host death"); host.Dead=false;
            host.Teleporting=true; Check(!guard(),"Host teleport"); host.Teleporting=false;
            LocalHostCharacterRuntime.Host=new Player(); Check(!guard(),"Different host object"); LocalHostCharacterRuntime.Host=host;
            Add(SteamB,"HOST VIKING",99,ZDOID.Second); Reject("name","Host Viking","ambiguous_target");
            Check(Run("steamid",SteamA)=="move_received","SteamID disambiguates host and peer");
            _serverCharacterService=null; Reject("name","Host Viking","target_not_found");
        }
        internal static void Main()
        {
            PeerCases(); HostCases();
            Console.WriteLine("PASS grave recall target resolution ("+checks+" checks; isolated online peer and host).");
        }
    }
}
