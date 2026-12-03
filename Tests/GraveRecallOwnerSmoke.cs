#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using ServerManager;
using ServerManager.Commands;
using ServerManager.Events;
using UnityEngine;

// Production GraveRecallWorld code is source-linked against in-memory peer/world boundaries.
// These tests do not claim a live Steam client, transport or physics simulation.
internal static class GraveRecallOwnerSmoke
{
    static int checks;
    static void Check(bool condition, string reason) { ++checks; if (!condition) throw new Exception(reason); }
    static int Main()
    {
        var prefab = new GameObject { name = "MixedCase_Grave" };
        prefab.Add(new TombStone()); prefab.Add(new Container());
        Game.instance.m_playerPrefab.Add(new Player { m_tombstone = prefab });
        ZNetScene.instance.Prefab = prefab;
        var rpc = new ZRpc();
        var server = new ZNet { Server = true, Session = 300, Peer = new ZNetPeer { m_rpc = rpc, Uid = 400 } };
        var client = new ZNet { Session = 400 };
        var original = new Vector3(3050, 2, 1150);
        var position = new Vector3(40, 33, 40);
        var world = new ZDOMan();
        var clientWorld = new ZDOMan();
        ZDO Make(ZDOMan manager)
        {
            ZDO z = new ZDO { m_uid = new ZDOID(300,9), Prefab = prefab.name.GetStableHashCode(), Profile = 48,
                Owner = 400, Position = original, Items = "original inventory payload" };
            z.Set(ZDOVars.s_spawnPoint, original); manager.Grave = z; return z;
        }
        var here = Make(world); var there = Make(clientWorld); bool permitted = true;
        System.Threading.Tasks.Task<ServerManagerCommandResult> Start()
        {
            ZNet.instance = server; ZDOMan.instance = world;
            var task = GraveRecallWorld.Move(new HashSet<long> {48}, position, new Quaternion(), () => permitted);
            GraveRecallWorld.Tick(); return task;
        }
        void UseOwner() { ZNet.instance = client; ZDOMan.instance = clientWorld; }
        void UseServer() { ZNet.instance = server; ZDOMan.instance = world; }
        AdminPacket Ack(Guid id, bool ok, string code, uint revision) =>
            new AdminPacket { RequestId=id, SessionId=new byte[]{ 42 }, Arguments=new[]{ ok?"1":"0",code,"" }, Revision=revision };
        // An authenticated server command dispatches only to the current owner. Never claim it.
        var task = Start(); var packet=ServerManagerRuntime.Last;
        Check(!task.IsCompleted && here.GetPosition().x==original.x && here.Owner==400,"no optimistic takeover");
        Check(packet.Arguments[0]==GraveRecallWorld.OwnerAction && packet.Arguments[1].Length==64,"bounded action");
        Check(GraveRecallWorld.Reply(new ZRpc(),Ack(packet.RequestId,true,"grave_applied",1)),"unknown sender consumed");
        GraveRecallWorld.Tick(); Check(!task.IsCompleted,"foreign sender ignored");
        UseOwner(); var opened = new Container { InUse=true }; var body = new Rigidbody();
        ZNetScene.instance.View = new ZNetView(there); ZNetScene.instance.View.Add(opened);
        ZNetScene.instance.View.Add(body); ZNetScene.instance.View.Add(new TombStone());
        var busy = GraveRecallWorld.Receive(packet.Arguments[1], out _);
        Check(!busy.Success && busy.Code=="grave_in_use" && there.Owner==400 && there.Position.x==original.x,"owner checks live open container");
        UseServer(); GraveRecallWorld.Reply(rpc,Ack(packet.RequestId,false,busy.Code,0)); GraveRecallWorld.Tick();
        Check(task.Result.Message.Contains("in use 1") && !task.Result.Success,"busy is not success");
        task = Start(); packet=ServerManagerRuntime.Last;
        UseOwner(); opened.InUse=false;
        there.Owner=99; Check(!GraveRecallWorld.Receive(packet.Arguments[1],out _).Success,"owner changed");
        there.Owner=400; there.Profile=49; Check(!GraveRecallWorld.Receive(packet.Arguments[1],out _).Success,"wrong character");
        there.Profile=48; there.Prefab=13; Check(!GraveRecallWorld.Receive(packet.Arguments[1],out _).Success,"wrong prefab");
        there.Prefab=prefab.name.GetStableHashCode();
        client.Time=server.Time+30; Check(!GraveRecallWorld.Receive(packet.Arguments[1],out _).Success,"expired request");
        client.Time=server.Time; client.World=14; Check(!GraveRecallWorld.Receive(packet.Arguments[1],out _).Success,"different world");
        client.World=server.World;
        Check(!GraveRecallWorld.Receive(packet.Arguments[1].Substring(1),out _).Success,"truncated packet");
        var result=GraveRecallWorld.Receive(packet.Arguments[1],out long rev);
        Check(result.Success && there.Position.z>position.z && there.Owner==400 && there.Items=="original inventory payload","move original at owner");
        Check(there.Position.z==body.position.z && there.Position.z==ZNetScene.instance.View.transform.position.z && clientWorld.Sent==1,"live body and forced replication");
        UseServer(); var reply=Ack(packet.RequestId,true,result.Code,(uint)rev);
        reply.SessionId=new byte[]{12}; GraveRecallWorld.Reply(rpc,reply); GraveRecallWorld.Tick();
        Check(!task.IsCompleted,"wrong session");
        reply.SessionId=new byte[]{42}; GraveRecallWorld.Reply(rpc,reply); GraveRecallWorld.Tick();
        Check(!task.IsCompleted,"reply alone is not replication");
        here.Set(ZDOVars.s_spawnPoint,there.Position); here.SetPosition(there.Position); here.DataRevision=(uint)rev-1;
        GraveRecallWorld.Tick(); Check(!task.IsCompleted,"older revision not acknowledged");
        here.DataRevision=(uint)rev; GraveRecallWorld.Tick();
        Check(task.Result.Success && task.Result.Message.Contains("matched 1, moved 1") && world.Dirty==1,"original replicated grave confirmed once");
        // The native page can repeat a processed sector; do not count or dispatch a duplicate.
        Check(ServerManagerRuntime.Sends==2,"one dispatch per command despite duplicate ZDO IDs");
        task=Start(); permitted=false; GraveRecallWorld.Tick();
        Check(!task.Result.Success && task.Result.Message.Contains("unconfirmed 1"),"authorization loss retires outstanding action");
        permitted=true;
        task=Start(); GraveRecallWorld.Clear(); Check(!task.Result.Success && task.Result.Message.Contains("unconfirmed 1"),"shutdown clears in-flight action");
        task=Start(); packet=ServerManagerRuntime.Last;
        var active=typeof(GraveRecallWorld).GetField("_active",BindingFlags.NonPublic|BindingFlags.Static).GetValue(null);
        var pending=(System.Collections.IDictionary)active.GetType().GetField("Pending",BindingFlags.NonPublic|BindingFlags.Instance).GetValue(active);
        var pendingItem=pending[packet.RequestId];
        pendingItem.GetType().GetField("Deadline",BindingFlags.NonPublic|BindingFlags.Instance).SetValue(pendingItem,0L);
        GraveRecallWorld.Tick(); Check(!task.Result.Success && task.Result.Message.Contains("unconfirmed 1"),"timeout without retry");
        ZoneSystem.instance.Floor=34;
        Check(Math.Abs(GraveRecallWorld.Place(position,Vector3.forward,0).y-34.35f)<0.01f,"nearby floor");
        ZoneSystem.instance.Floor=-60;
        Check(Math.Abs(GraveRecallWorld.Place(position,Vector3.forward,0).y-33.35f)<0.01f,"distant floor ignored");
        Console.WriteLine("PASS "+checks+" source-linked owner/replication checks"); return 0;
    }
}

namespace UnityEngine
{
    internal struct Vector3
    {
        public float x,y,z;
        public Vector3(float x,float y,float z){this.x=x;this.y=y;this.z=z;}
        public float sqrMagnitude=>x*x+y*y+z*z; public Vector3 normalized=>this*(float)(1/Math.Sqrt(sqrMagnitude));
        public static Vector3 zero=>default; public static Vector3 up=>new(0,1,0);public static Vector3 forward=>new(0,0,1);
        public static Vector3 Cross(Vector3 a,Vector3 b)=>new(a.y*b.z-a.z*b.y,a.z*b.x-a.x*b.z,a.x*b.y-a.y*b.x);
        public static Vector3 operator +(Vector3 a,Vector3 b)=>new(a.x+b.x,a.y+b.y,a.z+b.z);
        public static Vector3 operator -(Vector3 a,Vector3 b)=>new(a.x-b.x,a.y-b.y,a.z-b.z);
        public static Vector3 operator *(Vector3 a,float b)=>new(a.x*b,a.y*b,a.z*b);
    }
    internal struct Quaternion { public static Vector3 operator *(Quaternion _, Vector3 v)=>v; }
    internal class Transform { public Vector3 position; }
    internal class ComponentBag
    {
        readonly Dictionary<Type,object> values=new();
        public T GetComponent<T>() where T:class=>values.TryGetValue(typeof(T),out object v)?v as T:null;
        public void Add<T>(T v)=>values[typeof(T)]=v;
    }
    internal class Rigidbody { public Vector3 position,linearVelocity,angularVelocity; public bool isKinematic=false; }
    internal class GameObject:ComponentBag { public string name; }
}
internal static class S { public static int GetStableHashCode(this string s)=>s.GetHashCode(); }
internal class Container { public bool InUse; public bool IsInUse()=>InUse; }
internal class TombStone {}
internal class Player { public GameObject m_tombstone; }
internal class Game { public static Game instance=new(); public GameObject m_playerPrefab=new(); }
internal class ZoneSystem { public static ZoneSystem instance=new(); public float Floor=float.NaN; public bool FindFloor(Vector3 _,out float h){h=Floor;return !float.IsNaN(h);} }
internal readonly struct ZDOID : IComparable<ZDOID> { public readonly long UserID;public readonly uint ID;
    public ZDOID(long uid,uint id){UserID=uid;ID=id;} public int CompareTo(ZDOID other)=>ID.CompareTo(other.ID); }
internal static class ZDOVars { public const int s_spawnPoint=1,s_owner=2,s_inUse=3,s_velHash=4,s_bodyVelHash=5,s_bodyAVelHash=6; }
internal class ZDO
{
    public ZDOID m_uid; public bool Persistent=true;public int Prefab;public long Profile,Owner;public Vector3 Position; public string Items;public uint DataRevision;
    readonly Dictionary<int,Vector3> vectors=new(); public void Set(int k,Vector3 v){vectors[k]=v;DataRevision++;}
    public bool IsValid()=>true;public int GetPrefab()=>Prefab;public long GetLong(int _,long def)=>Profile;
    public int GetInt(int _,int def)=>0; public Vector3 GetVec3(int k,Vector3 d)=>vectors.TryGetValue(k,out var v)?v:d;
    public Vector3 GetPosition()=>Position; public void SetPosition(Vector3 v){Position=v;DataRevision++;}
    public long GetOwner()=>Owner;public bool IsOwner()=>Owner==ZDOMan.GetSessionID();public bool HasOwner()=>Owner!=0;public void SetOwner(long id)=>Owner=id;
}
internal class ZNetView:ComponentBag
{
    readonly ZDO z; public ZNetView(ZDO zdo){z=zdo;} public bool IsValid()=>true;public ZDO GetZDO()=>z; public Transform transform=new();
}
internal class ZNetScene
{ public static ZNetScene instance=new();public ZNetView View;public GameObject Prefab; public GameObject GetPrefab(string name)=>Prefab.name==name?Prefab:null;
  public ZNetView FindInstance(ZDO z)=>View!=null && ReferenceEquals(View.GetZDO(),z)?View:null; }
internal class ZDOMan
{ public static ZDOMan instance;public ZDO Grave;public int Sent,Dirty; public static long GetSessionID()=>ZNet.instance.Session;
  public ZDO GetZDO(ZDOID id)=>id.Equals(Grave.m_uid)?Grave:null;
  public bool GetAllZDOsWithPrefabIterative(string s,List<ZDO> a,ref int i){a.Add(Grave);a.Add(Grave);return true;}
  public void ForceSendZDO(ZDOID id)=>Sent++;public void SetDirtySector(ZDO zdo)=>Dirty++; }
internal class ZRpc {}
internal class ZNetPeer { public long Uid; public ZRpc m_rpc; }
internal class ZNet { public static ZNet instance;public bool Server;public long Session,World=25;public double Time=275;public ZNetPeer Peer;
    public ZNetPeer GetPeer(long id)=>Peer?.Uid==id?Peer:null;public bool IsServer()=>Server;public long GetWorldUID()=>World; public double GetTimeSeconds()=>Time; }
internal class ZPackage
{
    readonly MemoryStream s;readonly BinaryReader r;readonly BinaryWriter w;
    public ZPackage(){s=new();w=new(s);} public ZPackage(byte[] b){s=new(b);r=new(s);}
    public void Write(long v)=>w.Write(v); public void Write(ZDOID id){w.Write(id.UserID);w.Write(id.ID);}
    public void Write(Vector3 v){w.Write(v.x);w.Write(v.y);w.Write(v.z);} public void Write(double v)=>w.Write(v);
    public byte[] GetArray()=>s.ToArray();public long ReadLong()=>r.ReadInt64(); public ZDOID ReadZDOID()=>new(r.ReadInt64(),r.ReadUInt32());
    public Vector3 ReadVector3()=>new(r.ReadSingle(),r.ReadSingle(),r.ReadSingle());public double ReadDouble()=>r.ReadDouble();
}
namespace ServerManager
{
    internal static class ProtocolByteUtil {public static bool FixedTimeEquals(byte[] a,byte[] b)=>a.SequenceEqual(b);}
    internal static class IntegrityCanonical {public static bool IsFatal(Exception e)=>false;}
    internal static class ServerManagerPlugin { public static class Log{public static void LogWarning(string s)=>Console.WriteLine(s);} }
    internal class ConnectionSessionSnapshot {public byte[] SessionId={42};}
    internal static partial class ServerManagerRuntime
    {
        internal static int Sends; internal static AdminPacket Last; static object _client=new(), _deferredClientExit=null,_clientGameplayQuiescence=null;
        static bool IsAdminSession(ZRpc rpc,out ConnectionSessionSnapshot snap,out object _,bool b){snap=new();_=null;return true;}
        static bool SendAdminPacket(ZRpc rpc,AdminPacket p){Sends++;Last=p;return true;}
        static void SendAdminResult(ZRpc rpc,Guid id,AdminPacketKind k,ServerManagerCommandResult r,long rev){}
    }
}
namespace ServerManager.Events
{
    internal static class ServerEventRuntime { public static long CommandWorldEpoch=>1; }
    internal class ServerManagerCommandResult
    { public readonly bool Success; public readonly string Code,Message; public ServerManagerCommandResult(bool s,string c,string m,string id,object d){Success=s;Code=c;Message=m;} }
}
namespace ServerManager.Commands
{
    internal enum AdminPacketKind {PlayerAction,PlayerResult}
    internal class AdminPacket { public Guid RequestId;public byte[] SessionId;public string[] Arguments;public long Revision;public AdminPacketKind Kind; }
    internal static class ServerCommands { public static ServerManagerCommandResult Failure(string c,string s)=>new(false,c,s,"",null); }
}
