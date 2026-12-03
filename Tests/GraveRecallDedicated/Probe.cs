using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using BepInEx;
using BepInEx.Bootstrap;
using UnityEngine;

[BepInPlugin("local.servermanager.gravefixture", "Private grave recall fixture", "1.0")]
[BepInDependency("sighsorry.ServerManager")]
public sealed class GraveRecallDedicatedProbe : BaseUnityPlugin
{
    const string Marker = "servermanager.fixture.grave";
    const long Owner = 28041001, Alt = 28041002, Other = 28041003;
    const string DisplayName = "Fixture Name";
    const int Loaded = 1, Busy = 8, Foreign = 9;
    readonly string[] contents = new string[10];
    readonly long[] ticks = new long[10];
    readonly ZDO[] initial = new ZDO[10];
    readonly Vector3[] origin = new Vector3[10];
    string root;
    GameObject prefab;
    Vector3 target;
    string phase;
    string payload;

    static string S(float n) => n.ToString("R", CultureInfo.InvariantCulture);
    static float F(string n) => float.Parse(n, CultureInfo.InvariantCulture);
    static void Must(bool value, string reason) { if (!value) throw new Exception(reason); }
    static float XZ(Vector3 a, Vector3 b) => new Vector2(a.x-b.x, a.z-b.z).magnitude;
    void Note(string text)
    {
        Logger.LogInfo("GRAVE_PROBE " + text);
        File.AppendAllText(Path.Combine(root,"probe-" + phase + ".log"), text + Environment.NewLine);
    }
    // The fixture intentionally never runs in an ordinary game installation.
    IEnumerator Start()
    {
        root = Environment.GetEnvironmentVariable("SM_GRAVE_FIXTURE");
        if (string.IsNullOrEmpty(root) || !string.Equals(Path.GetFullPath(Paths.GameRootPath),Path.Combine(Path.GetFullPath(root),"host"),StringComparison.OrdinalIgnoreCase)) yield break;
        phase = Environment.GetEnvironmentVariable("SM_GRAVE_PHASE");
        IEnumerator check = Run();
        while (true)
        {
            object next;
            try { if (!check.MoveNext()) break; next = check.Current; }
            catch(Exception e) { Note("FAIL " + e); File.WriteAllText(Path.Combine(root,"FAIL-" + phase), e.ToString()); Application.Quit(1); yield break; }
            yield return next;
        }
        Note("PASS " + phase); File.WriteAllText(Path.Combine(root,"PASS-" + phase), "PASS");
        Application.Quit();
    }
    IEnumerator Run()
    {
        float until=Time.realtimeSinceStartup+160;
        while ((!ZNet.instance || ZDOMan.instance == null || !ZNetScene.instance || !ZoneSystem.instance || !ObjectDB.instance || !Game.instance) && Time.realtimeSinceStartup < until)
            yield return new WaitForSecondsRealtime(.2f);
        yield return new WaitForSecondsRealtime(1);
        Must(ZNet.instance && ZNet.instance.IsServer() && !Player.m_localPlayer && SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null,"Not an isolated dedicated server");
        prefab = ZNetScene.instance.m_prefabs.Single(p => p && string.Equals(p.name,"player_tombstone",StringComparison.OrdinalIgnoreCase));
        Note("prefab=" + prefab.name+" phase="+phase+" serverUid="+ZDOMan.GetSessionID());

        if (phase == "bootstrap") { ZNet.instance.Save(true); Note("Prepared a new chunked world without any test graves"); yield break; }
        var plugin=Chainloader.PluginInfos["sighsorry.ServerManager"].Instance;
        var runtime=plugin.GetType().Assembly.GetTypes().Single(t=>t.Name=="ServerManagerRuntime");
        if(phase!="preflight")
        {
            var eventStatus=plugin.GetType().Assembly.GetTypes().Single(t=>t.Name=="ServerEventRuntime").GetMethod("GetStatusSnapshot",BindingFlags.NonPublic|BindingFlags.Static);
            float deadlineWorld=Time.realtimeSinceStartup+65;
            while(true)
            {
                var status=eventStatus.Invoke(null,null);
                if((bool)status.GetType().GetProperty("WorldReady").GetValue(status)) break;
                Must(Time.realtimeSinceStartup<deadlineWorld,"ServerManager did not declare its world ready"); yield return new WaitForSecondsRealtime(.2f);
            }
            Note("ServerManager world_ready verified from the running server");
            if (phase == "reload") { VerifyPersisted(); yield break; }
            foreach(var entry in new[]{"name \"Fixture Absent\"","steamid 76561198000000019"})
            {
                var terminal = global::Console.instance; Must(terminal!=null,"Dedicated console missing");
                var queue = (IList)runtime.GetField("ConsoleCommands",BindingFlags.Static|BindingFlags.NonPublic).GetValue(null);
                int before=queue.Count;
                // Drive Valheim's real F5 command registry and ServerManager's local-console caller.
                terminal.TryRunCommand("sm:graverecall "+entry);
                Must(queue.Count==before+1,"Genuine terminal did not submit "+entry);
                var item=queue[queue.Count-1];
                var terminalTask=(Task)item.GetType().GetField("Item2").GetValue(item);
                float deadline=Time.realtimeSinceStartup+10;
                while(!terminalTask.IsCompleted && Time.realtimeSinceStartup<deadline) yield return null;
                Must(terminalTask.IsCompleted,"Genuine terminal timed out");
                terminalTask.GetAwaiter().GetResult();
                var reply=terminalTask.GetType().GetProperty("Result").GetValue(terminalTask);
                string code=(string)reply.GetType().GetProperty("Code").GetValue(reply);
                if(code!="target_not_found") File.AppendAllText(Path.Combine(root,"terminal-mismatch.txt"),"Unexpected terminal answer "+code+" for "+entry+Environment.NewLine);
                Note("genuine registered console sm:graverecall "+entry+" -> "+code); yield return null;
            }
        }
        // Use an actual server-owned instance plus several persistent ZDOs outside any active zone.
        target = new Vector3(4,ZoneSystem.instance.GetGroundHeight(new Vector3(4,32,3)) + 2,3);
        ZNet.instance.SetReferencePosition(target);
        Vector3 near=new Vector3(27,target.y+2,19);
        for(int i=1;i<=Foreign;i++)
        {
            long owner = i==Foreign?Other:i==6?Alt:Owner;
            origin[i] = i==Loaded || i==Busy ? near+Vector3.right*i : new Vector3(2650+90*i,44,3441+i*20);
            ZDO z;
            if(i==Loaded || i==Busy)
            {
                GameObject go=Instantiate(prefab,origin[i],Quaternion.identity);
                go.GetComponent<TombStone>().Setup(DisplayName,owner);
                Container container=go.GetComponent<Container>();
                Must(container.GetInventory().AddItem(ZNetScene.instance.GetPrefab("Wood"),3),"Could not populate actual grave");
                z=go.GetComponent<ZNetView>().GetZDO();
                Must(z.GetByteArray(ZDOVars.s_items)?.Length>0,"No native serialized inventory");
                if(i==Loaded) payload=Convert.ToBase64String(z.GetByteArray(ZDOVars.s_items));
                if(i==Busy)
                {
                    // Set the two states that vanilla UpdateUseVisual publishes for an open container.
                    // SetInUse additionally plays effects on a local player, absent on a dedicated host.
                    typeof(Container).GetField("m_inUse",BindingFlags.Instance|BindingFlags.NonPublic).SetValue(container,true);
                    z.Set(ZDOVars.s_inUse,1);
                }
            }
            else
            {
                z=ZDOMan.instance.CreateNewZDO(origin[i],prefab.name.GetStableHashCode());
                z.SetPrefab(prefab.name.GetStableHashCode()); z.Persistent=true;
                z.Set(ZDOVars.s_owner,owner); z.Set(ZDOVars.s_ownerName,DisplayName); z.Set(ZDOVars.s_timeOfDeath,10000000L+i);
                z.Set(ZDOVars.s_spawnPoint,origin[i]); z.Set(ZDOVars.s_items,Convert.FromBase64String(payload));
                if(i==3) z.SetOwner(0L);
                if(i==4) z.SetOwner(-7610331L); // disconnected old network owner, distinct from character owner
                Must(!ZNetScene.instance.FindInstance(z),"Unloaded fixture has Unity object");
            }
            contents[i]=Convert.ToBase64String(z.GetByteArray(ZDOVars.s_items));
            z.Set(Marker,i); initial[i]=z; ticks[i]=z.GetLong(ZDOVars.s_timeOfDeath);
            Note("seed "+i+" uid="+z.m_uid+" networkOwner="+z.GetOwner()+" from="+origin[i]);
        }
        if (phase == "preflight") { yield break; }
        var world=plugin.GetType().Assembly.GetTypes().Single(t=>t.Name=="GraveRecallWorld");
        var method=world.GetMethod("Move",BindingFlags.NonPublic|BindingFlags.Public|BindingFlags.Static);
        Task InvokeMove(Func<bool> guard) => (Task)method.Invoke(null,new object[]{new HashSet<long>{Owner,Alt},target,Quaternion.Euler(0,90,0),guard});
        object Reply(Task t) {t.GetAwaiter().GetResult(); return t.GetType().GetProperty("Result").GetValue(t);}
        string Code(Task t) {var r=Reply(t); return (string)r.GetType().GetProperty("Code").GetValue(r);}
        bool authorized=true;
        var cancelled=InvokeMove(()=>authorized);
        var second=InvokeMove(()=>true);
        Must(second.IsCompleted && Code(second)=="busy","Overlapping moves should not start");
        authorized=false;
        float cancellationLimit=Time.realtimeSinceStartup+5;
        while(!cancelled.IsCompleted && Time.realtimeSinceStartup<cancellationLimit) yield return null;
        Must(cancelled.IsCompleted && Code(cancelled)=="grave_recall_incomplete","Authorization loss did not cancel");
        for(int i=1;i<=Foreign;i++) Must(XZ(initial[i].GetPosition(),origin[i])<1,"Cancellation moved grave "+i);
        Note("Concurrent move refused; revoked target/authorization aborted before moving any of nine objects");
        object result=InvokeMove(()=>true);
        if (result is Task task)
        {
            float timeout=Time.realtimeSinceStartup+75;
            while(!task.IsCompleted && Time.realtimeSinceStartup<timeout) yield return null;
            Must(task.IsCompleted,"Move timed out"); task.GetAwaiter().GetResult(); result=task.GetType().GetProperty("Result").GetValue(task);
        }
        string moveCode=(string)result.GetType().GetProperty("Code").GetValue(result);
        string moveMessage=(string)result.GetType().GetProperty("Message").GetValue(result);
        Note("Move returned "+moveCode+" "+moveMessage);
        Must(moveCode=="grave_recall_incomplete" && moveMessage.Contains("matched 8, moved 7, in use 1, skipped 0, unconfirmed 0"),"Wrong partial result: "+moveMessage);
        var anchors=new List<string>(); var placed=new List<Vector3>();
        for(int i=1;i<=Foreign;i++)
        {
            var z=initial[i]; Must(z.IsValid() && ReferenceEquals(z,ZDOMan.instance.GetZDO(z.m_uid)), "Replaced original ZDO "+i);
            Vector3 anchor=z.GetVec3(ZDOVars.s_spawnPoint, Vector3.positiveInfinity);
            bool moved=i<Busy;
            Must(moved? XZ(z.GetPosition(),target)<32 && XZ(anchor,target)<32 && z.GetPosition().x>target.x : XZ(anchor,origin[i])<1 && XZ(z.GetPosition(),origin[i])<1,
                "Unexpected location marker "+i+" anchor "+anchor+" position "+z.GetPosition()+" origin "+origin[i]+" target "+target);
            Must(z.GetLong(ZDOVars.s_owner)==(i==Foreign?Other:i==6?Alt:Owner) && z.GetString(ZDOVars.s_ownerName)==DisplayName && z.GetLong(ZDOVars.s_timeOfDeath)==ticks[i], "Metadata changed "+i);
            string bytes=Convert.ToBase64String(z.GetByteArray(ZDOVars.s_items));
            Must(bytes==contents[i],"Contents changed "+i);
            if(moved) {Must(placed.All(p=>XZ(p,anchor)>.05),"Graves overlapped "+i); placed.Add(anchor);}
            if(i==Loaded) {var view=ZNetScene.instance.FindInstance(z); if(view) Must(XZ(view.transform.position,anchor)<1,"Visible transform did not move");}
            anchors.Add(string.Join("\t",new[]{i.ToString(),S(anchor.x),S(anchor.z),ticks[i].ToString(),z.GetLong(ZDOVars.s_owner).ToString(),bytes}));
            Note("post "+i+" uid="+z.m_uid+" position="+z.GetPosition()+" anchor="+anchor);
        }
        // Prove that the native periodic correction did not undo relocation.
        yield return new WaitForSecondsRealtime(4.3f);
        for(int i=1;i<Busy;i++) Must(XZ(initial[i].GetPosition(),target)<32,"Native correction reverted "+i);
        File.WriteAllLines(Path.Combine(root,"expected.tsv"),anchors.ToArray());
        ZNet.instance.Save(true);
        Note("Native world save completed");
    }
    void VerifyPersisted()
    {
        var found=new List<ZDO>();int cursor=0;
        while (!ZDOMan.instance.GetAllZDOsWithPrefabIterative(prefab.name,found,ref cursor)) {}
        var objects=found.Where(z=>z.GetInt(Marker)>0).ToDictionary(z=>z.GetInt(Marker));
        var expected=File.ReadAllLines(Path.Combine(root,"expected.tsv")); Must(objects.Count==Foreign && expected.Length==Foreign,"Lost or duplicate graves after server restart: "+objects.Count);
        foreach(string line in expected)
        {
            var v=line.Split('\t'); int i=int.Parse(v[0]); var z=objects[i]; var anchor=z.GetVec3(ZDOVars.s_spawnPoint, Vector3.positiveInfinity);
            Must(XZ(anchor,new Vector3(F(v[1]),0,F(v[2])))<.1f && XZ(anchor,z.GetPosition())<4.1f,"Location not retained after restart "+i);
            Must(z.GetLong(ZDOVars.s_timeOfDeath)==long.Parse(v[3]) && z.GetLong(ZDOVars.s_owner)==long.Parse(v[4]) && z.GetString(ZDOVars.s_ownerName)==DisplayName && Convert.ToBase64String(z.GetByteArray(ZDOVars.s_items))==v[5],"Metadata/contents changed after restart "+i);
            Note("reload "+i+" position="+z.GetPosition()+" anchor="+anchor);
        }
    }
}
