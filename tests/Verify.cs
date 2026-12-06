using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using L1nyux;

[assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.8")]

internal static partial class Verify {
    static void Check(bool ok,string what) {if(!ok)throw new Exception(what);Console.WriteLine("PASS "+what);}
    static void Reject(Action action,string what) {try {action();}catch(Exception){Check(true,what);return;}throw new Exception(what);}
    static object LocalParser(Action<string> content,Action<string> reasoning) {
        var type=typeof(LocalRuntime).Assembly.GetType("L1nyux.LocalResponse",true);
        return Activator.CreateInstance(type,BindingFlags.Instance|BindingFlags.NonPublic,null,
            new object[]{new Profile {Limit=1024,Model="fixture"},"question",content,reasoning},null);
    }
    static Turn LocalFrame(object parser,char type,byte[] bytes) {
        return (Turn)parser.GetType().GetMethod("Accept",BindingFlags.Instance|BindingFlags.NonPublic).Invoke(parser,new object[]{type,bytes});
    }
    static Turn LocalFrame(object parser,char type,string text) {return LocalFrame(parser,type,Encoding.UTF8.GetBytes(text));}
    static void LocalProtocol() {
        var p=Store.Json().Deserialize<Profile>("{\"Limit\":1024}");
        LocalRuntime.ValidateParameters(p);
        Check(p.MaxTokens==4096 && p.Temperature==0.65 && p.TopP==0.92 && p.TopK==40 && p.RepeatPenalty==1 &&
            p.Threads==0 && p.GpuLayers==0 && !p.EnableThinking && p.Stop.Length==0,"legacy profile uses safe local generation defaults");
        p=Store.Json().Deserialize<Profile>("{\"Limit\":1024,\"MaxTokens\":0,\"Temperature\":0,\"TopP\":0,\"TopK\":0,\"RepeatPenalty\":0,\"Stop\":null}");
        LocalRuntime.ValidateParameters(p);
        Check(p.MaxTokens==4096 && p.Temperature==0.65 && p.TopP==0.92 && p.TopK==40 && p.RepeatPenalty==1 && p.Stop.Length==0,
            "explicit legacy zero fields normalize before request serialization");
        foreach(var bad in new Action<Profile>[] {
            v=>v.MaxTokens=63,v=>v.MaxTokens=32769,v=>v.Temperature=-0.1,v=>v.Temperature=Double.NaN,
            v=>v.TopP=1.1,v=>v.TopP=Double.PositiveInfinity,v=>v.TopK=-1,v=>v.TopK=1001,
            v=>v.Threads=-1,v=>v.Threads=257,v=>v.GpuLayers=-1,v=>v.GpuLayers=10000,
            v=>v.RepeatPenalty=0.09,v=>v.RepeatPenalty=4.1,v=>v.Stop=new[]{""},v=>v.Stop=new[]{new string('中',342)},
            v=>v.Stop=Enumerable.Repeat("x",33).ToArray()}) {
            var invalid=new Profile {Limit=1024};bad(invalid);
            Reject(()=>LocalRuntime.ValidateParameters(invalid),"reject invalid local generation parameter");
        }
        var boundary=new Profile {Limit=256,MaxTokens=32768,Temperature=2,TopP=1,TopK=1000,RepeatPenalty=4,Threads=256,GpuLayers=9999};
        LocalRuntime.ValidateParameters(boundary);
        Check(boundary.MaxTokens==32768,"parameter budget may exceed context and is capped by native remaining space");
        var source=Store.Fresh(Space.Local);source.Profile.MaxTokens=128;source.Profile.Temperature=0.4;
        source.Profile.TopP=0.8;source.Profile.TopK=22;source.Profile.RepeatPenalty=1.2;source.Profile.Threads=3;
        source.Profile.GpuLayers=7;source.Profile.EnableThinking=true;source.Profile.Stop=new[]{"end"};
        var clone=(Workspace)typeof(Engine).GetMethod("RequestSnapshot",BindingFlags.NonPublic|BindingFlags.Static).Invoke(null,new object[]{source,source.Current()});
        var cp=clone.Profile;cp.Stop[0]="changed";
        Check(cp.MaxTokens==128 && cp.Temperature==0.4 && cp.TopP==0.8 && cp.TopK==22 && cp.RepeatPenalty==1.2 &&
            cp.Threads==3 && cp.GpuLayers==7 && cp.EnableThinking && source.Profile.Stop[0]=="end","request snapshot freezes all advanced settings and stop array");
        var content=new StringBuilder();var reasoning=new StringBuilder();
        var parser=LocalParser(s=>content.Append(s),s=>reasoning.Append(s));
        LocalFrame(parser,'P',"20");var utf=Encoding.UTF8.GetBytes("中");
        LocalFrame(parser,'T',new[]{utf[0]});LocalFrame(parser,'R',new[]{utf[0],utf[1]});
        LocalFrame(parser,'T',new[]{utf[1],utf[2]});LocalFrame(parser,'R',new[]{utf[2]});
        const string metric="{\"ttft_ms\":5,\"prompt_ms\":3,\"gen_ms\":7,\"total_ms\":16,\"tok_per_sec\":12.5,\"kv_reused\":19}";
        LocalFrame(parser,'M',metric);var turn=LocalFrame(parser,'D',"2");
        Check(turn.Answer=="中" && turn.Reasoning=="中" && content.ToString()=="中" && reasoning.ToString()=="中",
            "interleaved R and T frames independently decode split UTF-8 and emit deltas");
        Check(turn.Input==20 && turn.Output==2 && turn.CachedInput==19 && turn.Metrics.KvReusedTokens==19 &&
            turn.Metrics.TtftMs==5 && turn.Metrics.PromptMs==3 && turn.Metrics.GenMs==7 && turn.Metrics.TotalMs==16 && turn.Metrics.TokensPerSec==12.5,
            "M frame fills persisted Turn metrics and cached input");
        Reject(()=>LocalFrame(parser,'D',"2"),"reject frames after terminal D");
        var legacy=LocalParser(null,null);LocalFrame(legacy,'P',"4");LocalFrame(legacy,'T',"legacy");
        Check(LocalFrame(legacy,'D',"1").Metrics.TotalMs==0,"legacy P/T/D responses remain supported without M");
        var reasonOnly=LocalParser(null,null);LocalFrame(reasonOnly,'P',"4");LocalFrame(reasonOnly,'R',"thinking budget exhausted");
        Check(LocalFrame(reasonOnly,'D',"64").Reasoning.Length>0,"reasoning-only token-limited responses preserve their text");
        Reject(()=>LocalFrame(LocalParser(null,null),'T',"early"),"reject text before P");
        var overContext=LocalParser(null,null);
        Check(LocalFrame(overContext,'P',"2048")==null,"accept exact oversized P count so following E can explain the context error");
        foreach(string badMetric in new[]{"oops","{}",metric.Replace("12.5","\"12.5\""),metric.Replace("19}","20}"),metric.Replace("\"gen_ms\":7","\"gen_ms\":-1")}) {
            var bad=LocalParser(null,null);LocalFrame(bad,'P',"20");
            Reject(()=>LocalFrame(bad,'M',badMetric),"reject malformed or unsafe metrics");
        }
        var order=LocalParser(null,null);LocalFrame(order,'P',"20");LocalFrame(order,'M',metric);
        Reject(()=>LocalFrame(order,'R',"late"),"reject text after final M");
        Reject(()=>LocalFrame(order,'M',metric),"reject duplicate M");
        var malformed=LocalParser(null,null);LocalFrame(malformed,'P',"20");LocalFrame(malformed,'T',new[]{(byte)0xe4});
        Reject(()=>LocalFrame(malformed,'D',"1"),"reject incomplete UTF-8 at end of stream");
        var callback=LocalParser(s=>{throw new Exception("callback fixture");},null);
        LocalFrame(callback,'P',"20");LocalFrame(callback,'T',"text");LocalFrame(callback,'M',metric);
        Reject(()=>LocalFrame(callback,'D',"1"),"callback errors drain response through D before reporting failure");
        var read=typeof(LocalRuntime).Assembly.GetType("L1nyux.LocalResponse").GetMethod("ReadFrame",BindingFlags.Static|BindingFlags.NonPublic);
        using(var data=new MemoryStream()) {
            var writer=new BinaryWriter(data);writer.Write((byte)'R');writer.Write(3);writer.Write(utf);data.Position=0;
            object[] args={new BinaryReader(data),null};var result=(byte[])read.Invoke(null,args);
            Check((char)args[1]=='R' && result.SequenceEqual(utf),"wire frame uses one type byte plus little-endian uint32 byte length");
        }
        foreach(int size in new[]{-1,1048577,4})using(var data=new MemoryStream()) {
            var writer=new BinaryWriter(data);writer.Write((byte)'T');writer.Write(size);writer.Write((byte)1);data.Position=0;
            Reject(()=>read.Invoke(null,new object[]{new BinaryReader(data),null}),"reject oversized, negative or truncated frame payload");
        }
    }
    static string StreamData="data: {\"choices\":[{\"delta\":{\"content\":\"hello\"}}]}\n\ndata: {\"choices\":[],\"usage\":{\"prompt_tokens\":17,\"completion_tokens\":3}}\n\ndata: [DONE]\n\n";
    class Recorder : HttpMessageHandler {
        public List<string> Bodies=new List<string>();
        public List<string> Paths=new List<string>();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken token) {
            string path=req.RequestUri.AbsolutePath;Paths.Add(path);
            Bodies.Add(req.Content==null?"":await req.Content.ReadAsStringAsync());
            return new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(StreamData)};
        }
    }
    class GateRecorder : HttpMessageHandler {
        public readonly TaskCompletionSource<HttpResponseMessage> Response=new TaskCompletionSource<HttpResponseMessage>();
        public string Body;
        public Action OnRequest;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken token) {
            if(OnRequest!=null)OnRequest();
            Body=await req.Content.ReadAsStringAsync();
            using(token.Register(()=>Response.TrySetCanceled()))return await Response.Task;
        }
        public void Complete() {Response.SetResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(StreamData)});}
        public void Complete(string data) {Response.SetResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(data)});}
    }
    class ErrorRecorder : HttpMessageHandler {
        public string Key;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken token) {
            Key=req.Headers.Authorization.Parameter;
            var body=Store.Json().Serialize(new {error=new {message="Fixture provider rejected the model ("+Key+")"},ignored=Key});
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden) {
                Content=new StringContent(body,Encoding.UTF8,"application/json")
            });
        }
    }

    static string[] DiagnosticLines(string marker) {
        return Directory.GetFiles(Diagnostics.LogDirectory(),"harness-*.jsonl")
            .SelectMany(path=>File.ReadAllLines(path,Encoding.UTF8)).Where(line=>line.Contains(marker)).ToArray();
    }

    static void DiagnosticsAndOnlineError() {
        const string key="fixture-api-credential-for-redaction";
        var profile=Store.Fresh(Space.Online);
        profile.Profile.Model="error-fixture";
        profile.Profile.ProtectedKey=Store.Encrypt(key);
        var clientField=typeof(Engine).GetField("client",BindingFlags.NonPublic|BindingFlags.Static);
        var old=clientField.GetValue(null);
        var handler=new ErrorRecorder();
        try {
            using(var client=new HttpClient(handler)) {
                clientField.SetValue(null,client);
                try {
                    Engine.Send(profile,profile.Current(),"fixture",s=>{},CancellationToken.None).GetAwaiter().GetResult();
                    throw new Exception("HTTP 403 was accepted");
                } catch(InvalidOperationException e) {
                    Check(handler.Key==key && e.Message.Contains("HTTP 403") && e.Message.Contains("Fixture provider rejected the model") &&
                        !e.Message.Contains(key),"online failure preserves provider error.message and redacts the actual API key");
                }
            }
        } finally { clientField.SetValue(null,old); }
        var online=DiagnosticLines("Fixture provider rejected the model");
        Check(online.Length>0 && online.All(line=>!line.Contains(key) && line.Contains("online.http")),"online failure is logged after redaction");

        string marker="diagnostics-fixture-"+Guid.NewGuid().ToString("N");
        Diagnostics.Log("verify","warning",marker+" Bearer bearer-fixture; API Key: sample-key; OAuth PIN=123456; JWT Secret='secret phrase'",
            new Dictionary<string,object> {
                {"status",403},{"ProtectedPin","encrypted-fixture"},{"nested",new object[] {
                    new Dictionary<string,object> {{"API_KEY","nested-key"},{"safe","visible"}}
                }}
            });
        string record=DiagnosticLines(marker).Single();
        var parsed=Store.Json().Deserialize<Dictionary<string,object>>(record);
        Check((string)parsed["category"]=="verify" && (string)parsed["level"]=="warning" && parsed.ContainsKey("timestamp") &&
            record.Contains("visible") && record.Contains("403"),"diagnostics writes a structured UTF-8 JSON line");
        Check(new[]{"bearer-fixture","sample-key","123456","secret phrase","ProtectedPin","encrypted-fixture","nested-key"}
            .All(value=>!record.Contains(value)),"diagnostics redacts free text and removes nested credential fields");
    }

    static ProcessStartInfo JobFixtureInfo(string mode) {
        return new ProcessStartInfo(Assembly.GetExecutingAssembly().Location,mode) {
            UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true
        };
    }

    static void JobLifetime() {
        using(var parent=Process.Start(JobFixtureInfo("job-parent"))) {
            Process child=null;
            try {
                var line=parent.StandardOutput.ReadLineAsync();
                int id;
                Check(line.Wait(10000) && Int32.TryParse(line.Result,out id) && id>0,"parent starts a process attached to its Windows job");
                child=Process.GetProcessById(Int32.Parse(line.Result));
                Check(!child.HasExited,"job child is alive before its parent is killed");
                parent.Kill();
                Check(parent.WaitForExit(5000) && child.WaitForExit(5000),"Windows job kills child when parent is force terminated");
            } finally {
                if(!parent.HasExited) parent.Kill();
                if(child!=null) {
                    if(!child.HasExited) child.Kill();
                    child.Dispose();
                }
            }
        }
    }
    static void Until(Func<bool> done) {
        var deadline=DateTime.UtcNow.AddSeconds(10);
        while(!done() && DateTime.UtcNow<deadline) {Tick();Thread.Sleep(10);}
        if(!done())throw new TimeoutException("UI operation did not finish");
        Tick();
    }
    static void PersistenceChild(string root) {
        typeof(Store).GetField("RootOverride",BindingFlags.NonPublic|BindingFlags.Static).SetValue(null,root);
        var w=Store.Load(Space.Online);var chat=w.Current();
        chat.Pending=new Turn {Id="crash-turn",User="sent before crash"};
        chat.Draft="next draft";Store.SaveChatDraft(w,chat);
        Store.AppendTurn(w,chat,new Turn {Id="crash-turn",User="sent before crash",Answer="durable answer",Reasoning="trace",
            Input=100,Output=20,CachedInput=60,Model="fixture",Estimated=true,
            Attachments=new List<ProjectAttachment> {new ProjectAttachment {ProjectId="p",RelativePath="old.txt",Content="frozen"}},
            ToolSteps=new List<ToolStep> {new ToolStep {Id="tool-1",Name="read",ArgumentsJson="{\"path\":\"old.txt\"}",Output="result",DurationMs=12}},
            Metrics=new TurnMetrics {TtftMs=30,TotalMs=120,TokensPerSec=12.5,KvReusedTokens=64,PromptMs=25,GenMs=90}});
        Store.AppendChatEvent(w,chat.Id,new ChatEvent {Type="checkpoint",Id="checkpoint-1",Payload=new Dictionary<string,object> {{"turn", "crash-turn"}}});
        Store.AppendChatEvent(w,chat.Id,new ChatEvent {Type="compaction",Id="compaction-1",Payload=new Dictionary<string,object> {{"summary","retained context"}}});
        // No final Save and no clearing of Pending: model an abrupt process exit.
        Environment.Exit(0);
    }
    static void Persistence(string dir) {
        string root=Path.Combine(dir,"persistence");Directory.CreateDirectory(root);
        var rootField=typeof(Store).GetField("RootOverride",BindingFlags.NonPublic|BindingFlags.Static);
        object previous=rootField.GetValue(null);rootField.SetValue(null,root);
        try {
            var online=Store.Fresh(Space.Online);var first=online.Current();first.Id="legacy-first";
            first.Pinned=true;first.CustomTitle="迁移标题";first.ProjectId="p";
            first.Turns.Add(Store.Json().Deserialize<Turn>("{\"User\":\"old question\",\"Answer\":\"old answer\",\"Input\":3,\"Output\":4}"));
            first.Draft="unsent";
            first.Attachments.Add(new ProjectAttachment {ProjectId="p",RelativePath="new.txt",Content="new"});
            first.Pending=new Turn {User="interrupted",Attachments=new List<ProjectAttachment> {
                new ProjectAttachment {ProjectId="p",RelativePath="old.txt",Content="old"}}};
            first.Options["temperature"]=0.5;
            online.Profile.ProtectedKey=Store.Encrypt("migration-key");online.SendWithShiftEnter=true;
            online.Projects.Items.Add(new Project {Id="p",Name="project",Path=dir});online.Projects.Selected="p";
            online.Extensions[1].Enabled=true;online.NewChat();online.Current().Id="legacy-second";online.Active="legacy-second";
            online.Current().Draft="second draft";
            string modeDir=Store.DirectoryFor(Space.Online);Directory.CreateDirectory(modeDir);
            string legacy=Path.Combine(modeDir,"workspace.json");
            string original=Store.Json().Serialize(online);File.WriteAllText(legacy,original,new UTF8Encoding(false));
            var migrated=Store.Load(Space.Online);var chat=migrated.Chats.Single(c=>c.Id==first.Id);
            Check(!File.Exists(legacy) && File.ReadAllText(legacy+".migrated.bak")==original && File.Exists(Path.Combine(modeDir,"meta.json")),"legacy workspace migrates and preserves an exact backup");
            Check(migrated.Chats.Count==2 && migrated.Active=="legacy-second" && chat.Pinned && chat.CustomTitle=="迁移标题" && chat.ProjectId=="p" &&
                migrated.SendWithShiftEnter && migrated.Projects.Selected=="p" && migrated.Extensions[1].Enabled && Store.Decrypt(migrated.Profile.ProtectedKey)=="migration-key",
                "migration preserves multiple chats, metadata, projects, extensions and encrypted credentials");
            Check(chat.Draft=="interrupted"+Environment.NewLine+Environment.NewLine+"unsent" && chat.Pending==null && chat.Attachments.Count==2 &&
                chat.Attachments.Any(a=>a.Content=="old") && chat.Attachments.Any(a=>a.Content=="new") && Convert.ToDouble(chat.Options["temperature"])==0.5,
                "migration recovers pending input and attachments without losing the next draft or options");
            Check(chat.Turns.Single().Answer=="old answer" && chat.Turns[0].ToolSteps.Count==0 && chat.Turns[0].Metrics.TotalMs==0 && chat.Turns[0].Reasoning=="",
                "legacy turns receive compatible agent schema defaults");
            string eventsPath=Path.Combine(modeDir,"chats",chat.Id+".events.jsonl");
            byte[] history=File.ReadAllBytes(eventsPath);DateTime stamp=File.GetLastWriteTimeUtc(eventsPath);
            string workspaceMeta=File.ReadAllText(Path.Combine(modeDir,"meta.json"));
            chat.Draft="changed draft";chat.Options["limit"]=100;Store.SaveChatDraft(migrated,chat);
            Check(history.SequenceEqual(File.ReadAllBytes(eventsPath)) && stamp==File.GetLastWriteTimeUtc(eventsPath) &&
                workspaceMeta==File.ReadAllText(Path.Combine(modeDir,"meta.json")),"SaveChatDraft writes only its chat metadata and never rewrites history or workspace index");
            using(File.Open(eventsPath,FileMode.Open,FileAccess.Read,FileShare.None)) {
                var indexed=Store.Load(Space.Online);Store.Save(indexed);
                Check(indexed.Chats.Single(c=>c.Id==chat.Id).Title()=="迁移标题","index loading, sidebar title and save leave unopened history untouched");
            }
            var reopened=Store.Load(Space.Online);
            Check(reopened.Chats.Single(c=>c.Id==chat.Id).Draft=="changed draft" && reopened.Chats.Single(c=>c.Id==chat.Id).Pending==null,
                "pending recovery is persisted once and remains idempotent on restart");
            Store.Save(reopened);Store.Save(reopened);
            Check(history.SequenceEqual(File.ReadAllBytes(eventsPath)),"compatibility Save deduplicates already committed turns");
            string metaText=File.ReadAllText(Path.Combine(modeDir,"meta.json"));
            Check(metaText.Contains("\"SchemaVersion\":2") && metaText.Contains("\"TurnCount\":1") && metaText.Contains("\"PreviewTitle\"") && !metaText.Contains("old answer"),
                "workspace metadata contains chat indexes without historical response bodies");
            // Simulate interruption before migration publishes meta.json. Existing
            // event IDs must survive a second migration without duplicated turns.
            File.Copy(legacy+".migrated.bak",legacy);File.SetLastWriteTimeUtc(legacy,File.GetLastWriteTimeUtc(legacy+".migrated.bak"));
            File.Delete(Path.Combine(modeDir,"meta.json"));
            migrated=Store.Load(Space.Online);
            Check(Store.LoadChatEvents(Space.Online,chat.Id).Count==1 && File.ReadAllText(legacy+".migrated.bak")==original,
                "interrupted migration retries without duplicating events or replacing the original backup");
            var local=Store.Load(Space.Local);local.Current().Draft="LOCAL-ONLY";Store.Save(local);
            Check(Store.Load(Space.Online).Chats.All(c=>c.Draft!="LOCAL-ONLY") && Store.Load(Space.Local).Current().Draft=="LOCAL-ONLY",
                "new persistence keeps local and online disk data isolated");
            Reject(()=>Store.LoadChatEvents(Space.Online,"../escape"),"event paths reject traversal chat IDs");
            Reject(()=>Store.AppendTurn(migrated,local.Current(),new Turn()),"append rejects a chat from another mode");
            var info=new ProcessStartInfo(Assembly.GetExecutingAssembly().Location,"persistence-child \""+root+"\"") {UseShellExecute=false,CreateNoWindow=true};
            using(var child=Process.Start(info))Check(child.WaitForExit(15000) && child.ExitCode==0,"independent process commits turns and agent events before abrupt exit");
            var crashed=Store.Load(Space.Online);var current=crashed.Current();
            var complete=current.Turns.Single(t=>t.Id=="crash-turn");
            Check(current.Pending==null && current.Draft=="next draft" && complete.Answer=="durable answer" && complete.Reasoning=="trace" &&
                complete.CachedInput==60 && complete.Attachments.Single().Content=="frozen" && complete.ToolSteps.Single().DurationMs==12 &&
                complete.Metrics.TtftMs==30 && complete.Metrics.TokensPerSec==12.5 && complete.Metrics.PromptMs==25 && complete.Metrics.GenMs==90 && complete.TimestampUtc.EndsWith("Z"),
                "restart replays complete turn schema and suppresses a committed pending message");
            var events=Store.LoadChatEvents(Space.Online,current.Id);
            Check(events.Count==3 && events[0].Payload.ContainsKey("TurnId") && events.Any(e=>e.Type=="checkpoint") && events.Any(e=>e.Type=="compaction"),
                "generic checkpoint and compaction payloads survive process restart");
            Store.AppendTurn(crashed,current,complete);Store.AppendChatEvent(crashed,current.Id,events.Last());
            Check(Store.LoadChatEvents(Space.Online,current.Id).Count==3,"turn and event retries are idempotent by stable ID");
            events[0].Payload["Answer"]="external mutation";
            Check((string)Store.LoadChatEvents(Space.Online,current.Id)[0].Payload["Answer"]=="durable answer","event readers cannot mutate the persistence cache");
            string log=Path.Combine(modeDir,"chats",current.Id+".events.jsonl");
            var intent=new ChatEvent {Type="checkpoint",Id="torn-append",TimestampUtc=DateTime.UtcNow.ToString("o"),Payload=new Dictionary<string,object> {{"state","recovered"}}};
            byte[] bytes=Encoding.UTF8.GetBytes(Store.Json().Serialize(intent)+"\n");long offset=new FileInfo(log).Length;
            File.WriteAllText(log+".append.json",Store.Json().Serialize(new {Offset=offset,Event=intent}),new UTF8Encoding(false));
            using(var stream=new FileStream(log,FileMode.Append,FileAccess.Write)) {stream.Write(bytes,0,bytes.Length/2);stream.Flush(true);}
            Check(Store.LoadChatEvents(Space.Online,current.Id).Count==4 && !File.Exists(log+".append.json") && File.ReadAllBytes(log).Last()==10,
                "atomic append intent repairs a torn JSONL record exactly once");
            Store.AppendChatEvent(crashed,current.Id,intent);
            Check(Store.LoadChatEvents(Space.Online,current.Id).Count==4,"recovered append remains idempotent");
            File.AppendAllText(log,"{\"Type\":\"unfinished",new UTF8Encoding(false));
            Check(Store.LoadChatEvents(Space.Online,current.Id).Count==4,"uncommitted final JSONL fragments are never replayed");
            Store.AppendChatEvent(crashed,current.Id,new ChatEvent {Type="checkpoint",Id="after-tail"});
            Check(Store.LoadChatEvents(Space.Online,current.Id).Count==5,"next append removes only an uncommitted suffix");
            var tasks=Enumerable.Range(0,12).Select(i=>Task.Run(()=>Store.AppendChatEvent(crashed,current.Id,
                new ChatEvent {Type="checkpoint",Id="parallel-"+i}))).ToArray();Task.WaitAll(tasks);
            Check(Store.LoadChatEvents(Space.Online,current.Id).Count==17,"concurrent append calls produce complete unique event lines");
            File.SetAttributes(log,File.GetAttributes(log)|FileAttributes.Hidden);
            try {Reject(()=>Store.LoadChatEvents(Space.Online,current.Id),"persistence rejects hidden event files even with a warm cache");}
            finally {File.SetAttributes(log,FileAttributes.Normal);}
            var conflict=Store.LoadChatEvents(Space.Online,current.Id).Last();conflict.Payload["changed"]=true;
            Reject(()=>Store.AppendChatEvent(crashed,current.Id,conflict),"conflicting event IDs cannot overwrite committed history");
            var other=crashed.Chats.Single(c=>c.Id!=current.Id);
            Store.AppendChatEvent(crashed,other.Id,new ChatEvent {Type="turn_complete",Id="generic-turn-event",Payload=new Dictionary<string,object> {
                {"TurnId","generic-turn"},{"User","generic"},{"Answer","generic answer"}}});
            Check(Store.Load(Space.Online).Chats.Single(c=>c.Id==other.Id).Turns.Any(t=>t.Id=="generic-turn" && t.Answer=="generic answer"),
                "generic turn_complete events materialize transcript turns on restart");
            // The index is a cache: restart must recover a turn committed before
            // the corresponding TurnCount update reached disk.
            string stale=File.ReadAllText(Path.Combine(modeDir,"meta.json"));
            Store.AppendTurn(crashed,current,new Turn {Id="after-stale-index",User="last",Answer="last answer"});
            File.WriteAllText(Path.Combine(modeDir,"meta.json"),stale,new UTF8Encoding(false));
            Check(Store.Load(Space.Online).Current().Turns.Any(t=>t.Id=="after-stale-index"),"replay repairs a stale workspace turn index after a crash");
            var defaults=Store.Json().Deserialize<Chat>("{\"Id\":\"old-defaults\"}");
            Check(defaults.Options.Count==0 && new ChatEvent().Payload.Count==0 && new ToolStep().ArgumentsJson=="{}",
                "old JSON and new event models initialize optional containers");
            var parameterSpace=Store.Fresh(Space.Local);parameterSpace.Profile.MaxTokens=64;parameterSpace.Profile.Threads=2;parameterSpace.Profile.EnableThinking=true;
            parameterSpace.Profile.RepeatPenalty=1.1;parameterSpace.Profile.Stop=new[]{"END"};Store.SaveWorkspaceMeta(parameterSpace);
            var loaded=Store.Load(Space.Local);
            Check(loaded.Profile.MaxTokens==64 && loaded.Profile.Threads==2 && loaded.Profile.EnableThinking && loaded.Profile.RepeatPenalty==1.1 &&
                loaded.Profile.Stop.Single()=="END","advanced local generation settings persist in isolated local metadata");
            string localMeta=Path.Combine(Store.DirectoryFor(Space.Local),"meta.json");
            File.WriteAllText(localMeta,File.ReadAllText(localMeta).Replace("\"MaxTokens\":64","\"MaxTokens\":0").Replace("\"Temperature\":0.65","\"Temperature\":0"),new UTF8Encoding(false));
            var oldLocal=Store.Load(Space.Local);
            Check(oldLocal.Profile.MaxTokens==4096 && oldLocal.Profile.Temperature==0.65 && oldLocal.Profile.Threads==2,
                "workspace reading layer repairs old zero generation fields without discarding configured values");
        } finally {rootField.SetValue(null,previous);}
    }
    class RetryRecorder : HttpMessageHandler {
        public int Calls;
        public int[] Statuses=new[]{429,503,200};
        public bool FailConnect,Truncate;
        public string Body,Authorization;
        public readonly List<long> Times=new List<long>();
        readonly Stopwatch clock=Stopwatch.StartNew();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token) {
            Times.Add(clock.ElapsedMilliseconds);Calls++;
            Body=await request.Content.ReadAsStringAsync();
            Authorization=request.Headers.Authorization==null?"":request.Headers.Authorization.Parameter;
            if(FailConnect && Calls<3)throw new HttpRequestException("synthetic connection reset");
            int status=Statuses[Math.Min(Calls-1,Statuses.Length-1)];
            var response=new HttpResponseMessage((HttpStatusCode)status) {Content=new StringContent(Truncate?StreamData.Replace("data: [DONE]",""):StreamData)};
            if(status==429)response.Headers.RetryAfter=new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.Zero);
            return response;
        }
    }
    static string Frame(object value) {return "data: "+Store.Json().Serialize(value)+"\r\n\r\n";}
    class GatedStream : MemoryStream {
        readonly int split;
        public readonly TaskCompletionSource<bool> Finish=new TaskCompletionSource<bool>();
        public GatedStream(string prefix,string suffix) : base(Encoding.UTF8.GetBytes(prefix+suffix)) {split=Encoding.UTF8.GetByteCount(prefix);}
        public override async Task<int> ReadAsync(byte[] buffer,int offset,int count,CancellationToken token) {
            if(Position>=split && Position<Length) {
                using(token.Register(()=>Finish.TrySetCanceled()))await Finish.Task.ConfigureAwait(false);
            }
            int available=Position<split?split-(int)Position:count;
            return await base.ReadAsync(buffer,offset,Math.Min(count,available),token).ConfigureAwait(false);
        }
        protected override void Dispose(bool disposing) {if(disposing)Finish.TrySetCanceled();base.Dispose(disposing);}
    }
    class WaitingReader : TextReader {
        public readonly TaskCompletionSource<string> Line=new TaskCompletionSource<string>();
        public override Task<string> ReadLineAsync() {return Line.Task;}
    }
    static void Transport(string dir) {
        string sse=": keepalive\r\nevent: message\r\n"+
            Frame(new {choices=new[]{new {delta=new {reasoning_content="先想",tool_calls=new[]{new {index=1,id="call_",function=new {name="read_",arguments="{\"path\":"}}}}}}})+
            Frame(new {choices=new[]{new {delta=new {reasoning="再想",content="答",tool_calls=new[]{new {index=0,id="a",function=new {name="list",arguments="{}"}},new {index=1,id="b",function=new {name="file",arguments="\"x\"}"}}}}}}})+
            "data: {\"choices\":[{\"delta\":\r\ndata: {\"content\":\"案\"},\"finish_reason\":\"tool_calls\"}]}\r\n\r\n"+
            Frame(new {choices=new object[0],usage=new {prompt_tokens=50,completion_tokens=12,prompt_tokens_details=new {cached_tokens=31}}})+
            "data: [DONE]\r\n\r\n";
        var events=new List<StreamEvent>();
        var result=OpenAiCompatTransport.ReadStreamAsync(new StringReader(sse),1,events.Add,CancellationToken.None).GetAwaiter().GetResult();
        Check(result.Answer=="答案" && result.Reasoning=="先想再想" && result.FinishReason=="tool_calls" && result.ToolCalls.Count==2 &&
            result.ToolCalls[0].Index==0 && result.ToolCalls[1].Id=="call_b" && result.ToolCalls[1].Name=="read_file" && result.ToolCalls[1].ArgumentsJson=="{\"path\":\"x\"}",
            "SSE assembles reasoning aliases, multiline content and interleaved indexed tool fragments");
        Check(result.Usage.PromptTokens==50 && result.Usage.CompletionTokens==12 && result.Usage.CachedTokens==31 && !result.Usage.Estimated &&
            result.Metrics.TtftMs>=0 && result.Metrics.TotalMs>=result.Metrics.TtftMs && result.Metrics.TokensPerSec>0 &&
            events.Last().Kind==StreamEventKind.Done && events.Last().FinishReason=="tool_calls" && events.Count(e=>e.Kind==StreamEventKind.Usage)==1 &&
            String.Concat(events.Where(e=>e.Kind==StreamEventKind.ReasoningDelta).Select(e=>e.Text))==result.Reasoning,
            "transport reports cached usage, timing metrics, text deltas and one terminal Done event");
        var legacy=Engine.ReadStream(new StringReader(sse),"fixture","q",1,s=>{},CancellationToken.None).GetAwaiter().GetResult();
        Check(legacy.Answer=="答案" && legacy.Reasoning=="先想再想" && legacy.CachedInput==31,"legacy SSE entry point retains reasoning, cached tokens and metrics");
        var toolOnly=OpenAiCompatTransport.ReadStreamAsync(new StringReader(Frame(new {choices=new[]{new {delta=new {tool_calls=new[]{new {index=0,id="t",function=new {name="f",arguments="{}"}}}},finish_reason="tool_calls"}}})+"data: [DONE]\n"),0,null,CancellationToken.None).GetAwaiter().GetResult();
        Check(toolOnly.Answer=="" && toolOnly.ToolCalls.Count==1 && toolOnly.Usage.Estimated,"tool-only completions are valid for the future agent loop");
        Reject(()=>OpenAiCompatTransport.ReadStreamAsync(new StringReader(sse.Replace("data: [DONE]","")),1,null,CancellationToken.None).GetAwaiter().GetResult(),"finish_reason alone never commits an interrupted stream");
        using(var waiting=new WaitingReader())
        using(var cts=new CancellationTokenSource()) {
            var timer=Stopwatch.StartNew();cts.CancelAfter(40);
            Reject(()=>OpenAiCompatTransport.ReadStreamAsync(waiting,0,null,cts.Token).GetAwaiter().GetResult(),"cancel interrupts a stalled SSE reader without waiting for another line");
            Check(cts.IsCancellationRequested && timer.ElapsedMilliseconds<1000,"stalled SSE cancellation is prompt");waiting.Line.TrySetResult(null);
        }

        var provider=new ProviderPreset {Model="fixture",ProtectedKey=Store.Encrypt("transport-fixture-key"),SendStreamOptions=false};
        var req=new ChatRequest {Messages=new List<Message> {new Message {role="user",content="test"}},ToolsJson="[{\"type\":\"function\",\"function\":{\"name\":\"f\",\"parameters\":{\"type\":\"object\"}}}]",MaxTokens=123,Temperature=0};
        var retry=new RetryRecorder();
        using(var http=new HttpClient(retry)) {
            var transport=new OpenAiCompatTransport(provider,http);
            provider.Endpoint="https://changed.invalid/v1";
            var ok=transport.StreamAsync(req,null,CancellationToken.None).GetAwaiter().GetResult();
            Check(retry.Calls==3 && ok.Answer=="hello" && retry.Times[1]-retry.Times[0]<240 && retry.Times[2]-retry.Times[1]>=450,
                "HTTP 429 honors Retry-After and HTTP 503 backs off before eventual success");
            var body=Store.Json().Deserialize<Dictionary<string,object>>(retry.Body);
            Check(!body.ContainsKey("stream_options") && body.ContainsKey("tools") && Convert.ToInt32(body["max_tokens"])==123 && Convert.ToDouble(body["temperature"])==0 && retry.Authorization=="transport-fixture-key",
                "SendStreamOptions=false omits stream_options; tools, greedy sampling and frozen credentials reach the request");
        }
        retry=new RetryRecorder {Statuses=new[]{200},FailConnect=true};
        using(var http=new HttpClient(retry)) {
            new OpenAiCompatTransport(provider,http).StreamAsync(req,null,CancellationToken.None).GetAwaiter().GetResult();
            Check(retry.Calls==3 && retry.Times[1]-retry.Times[0]>=200 && retry.Times[2]-retry.Times[1]>=450,"connection resets retry with exponential backoff");
        }
        retry=new RetryRecorder {Statuses=new[]{200}};
        provider.SendStreamOptions=true;provider.MaxTokens=222;provider.Temperature=0.3;
        using(var http=new HttpClient(retry)) {
            new OpenAiCompatTransport(provider,http).StreamAsync(new ChatRequest {Messages=req.Messages},null,CancellationToken.None).GetAwaiter().GetResult();
            var body=Store.Json().Deserialize<Dictionary<string,object>>(retry.Body);
            Check(body.ContainsKey("stream_options") && Convert.ToInt32(body["max_tokens"])==222 && Convert.ToDouble(body["temperature"])==0.3,
                "default requests inherit saved provider sampling settings and include stream_options");
        }
        retry=new RetryRecorder {Statuses=new[]{503}};
        using(var http=new HttpClient(retry)) {
            Reject(()=>new OpenAiCompatTransport(provider,http).StreamAsync(req,null,CancellationToken.None).GetAwaiter().GetResult(),"persistent transient failure is surfaced");
            Check(retry.Calls==3,"connection attempts are capped at three");
        }
        retry=new RetryRecorder {Statuses=new[]{401}};
        using(var http=new HttpClient(retry)) {
            Reject(()=>new OpenAiCompatTransport(provider,http).StreamAsync(req,null,CancellationToken.None).GetAwaiter().GetResult(),"unauthorized response fails immediately");
            Check(retry.Calls==1,"HTTP 401 is never retried");
        }
        retry=new RetryRecorder {Statuses=new[]{200},Truncate=true};
        using(var http=new HttpClient(retry)) {
            Reject(()=>new OpenAiCompatTransport(provider,http).StreamAsync(req,null,CancellationToken.None).GetAwaiter().GetResult(),"stream failure propagates after response headers");
            Check(retry.Calls==1,"a partially received response is never automatically replayed");
        }
        retry=new RetryRecorder {Statuses=new[]{503}};
        using(var http=new HttpClient(retry))
        using(var cts=new CancellationTokenSource()) {
            cts.CancelAfter(50);
            Reject(()=>new OpenAiCompatTransport(provider,http).StreamAsync(req,null,cts.Token).GetAwaiter().GetResult(),"cancellation interrupts backoff");
            Check(retry.Calls==1,"canceled backoff sends no second request");
        }
        var selector=typeof(Engine).GetMethod("ClientFor",BindingFlags.NonPublic|BindingFlags.Static);
        Check(Object.ReferenceEquals(selector.Invoke(null,new object[]{true}),selector.Invoke(null,new object[]{true})) &&
            Object.ReferenceEquals(selector.Invoke(null,new object[]{false}),selector.Invoke(null,new object[]{false})) &&
            !Object.ReferenceEquals(selector.Invoke(null,new object[]{true}),selector.Invoke(null,new object[]{false})),"proxy and direct connections use separate cached HTTP clients");

        var rootField=typeof(Store).GetField("RootOverride",BindingFlags.NonPublic|BindingFlags.Static);object old=rootField.GetValue(null);
        try {
            rootField.SetValue(null,Path.Combine(dir,"provider-presets"));
            var w=Store.Fresh(Space.Online);var a=w.ActivePreset();
            w.Profile.Endpoint="https://a.invalid/v1";w.Profile.Model="model-a";w.Profile.ProtectedKey=Store.Encrypt("key-a");w.Profile.Limit=64000;
            var b=new ProviderPreset {Name="B",Endpoint="https://b.invalid/v1",Model="model-b",ProtectedKey=Store.Encrypt("key-b"),ContextLimit=32000,SendStreamOptions=false,UseSystemProxy=false,Temperature=0};
            w.Presets.Add(b);w.SelectPreset(b.Id);Store.Save(w);
            w=Store.Load(Space.Online);
            Check(w.Presets.Count==2 && w.ActivePresetId==b.Id && w.Profile.Endpoint==b.Endpoint && Store.Decrypt(w.Profile.ProtectedKey)=="key-b" &&
                !w.Profile.SendStreamOptions && !w.Profile.UseSystemProxy && w.Profile.Limit==32000 && w.Profile.Temperature==0,"active preset and compatibility profile survive disk reload with all options");
            w.SelectPreset(a.Id);
            Check(w.Profile.Endpoint=="https://a.invalid/v1" && w.Profile.Model=="model-a" && Store.Decrypt(w.Profile.ProtectedKey)=="key-a" && w.Profile.Limit==64000,"switching presets restores each endpoint's independent encrypted credential");
            string meta=File.ReadAllText(Path.Combine(Store.DirectoryFor(Space.Online),"meta.json"));
            Check(!meta.Contains("key-a") && !meta.Contains("key-b"),"preset storage contains no plaintext keys");
            w.Profile.Endpoint="https://other.invalid/v1";Store.Save(w);
            Check(String.IsNullOrEmpty(w.Profile.ProtectedKey) && String.IsNullOrEmpty(w.ActivePreset().ProtectedKey),"legacy endpoint edits clear the previous endpoint credential");
            b=w.Presets.First(p=>p.Id==b.Id);b.Endpoint="https://changed.invalid/v1";
            Check(String.IsNullOrEmpty(b.ProtectedKey),"direct preset endpoint edits invalidate the bound key");
            var migrated=Store.Json().Deserialize<Workspace>("{\"Mode\":1,\"Profile\":{\"Endpoint\":\"https://legacy.invalid/v1\",\"Model\":\"old\"}}");
            Check(migrated.ActivePreset().Model=="old" && migrated.Presets.Count==1 && migrated.Profile.Limit==128000 && migrated.ActivePreset().SendStreamOptions && migrated.ActivePreset().UseSystemProxy,"old profile-only workspaces migrate to one default 128000-token preset");
            var local=Store.Fresh(Space.Local);Check(local.ActivePreset()==null && local.Presets.Count==0,"local mode never creates or selects online presets");
            Reject(()=>local.SelectPreset(a.Id),"local mode rejects API preset switching");
        } finally {rootField.SetValue(null,old);}
    }
    static void FileAttachments(string dir,Recorder recorder) {
        var mode=Store.Fresh(Space.Online);mode.Profile.Model="fixture";var chat=mode.Current();
        mode.Active=chat.Id="file-test";
        string first=Path.Combine(Directory.CreateDirectory(Path.Combine(dir,"files-a")).FullName,"notes.txt");
        string second=Path.Combine(Directory.CreateDirectory(Path.Combine(dir,"files-b")).FullName,"notes.txt");
        File.WriteAllText(first,"FILE-ONE",Encoding.UTF8);File.WriteAllText(second,"FILE-TWO",Encoding.UTF8);
        chat.Attachments.Add(ProjectFiles.Read(null,first));chat.Attachments.Add(ProjectFiles.Read(null,second));
        File.WriteAllText(first,"changed after selection");
        Check(chat.Title()=="notes.txt" && chat.Attachments[0].LocalFileId!=chat.Attachments[1].LocalFileId,
            "file-only draft gets a title and distinguishes same names from different folders");
        var turn=Engine.Send(mode,chat,"",null,CancellationToken.None).GetAwaiter().GetResult();
        string body=recorder.Bodies.Last();
        Check(body.Contains("FILE-ONE")&&body.Contains("FILE-TWO")&&!body.Contains("files-a")&&!body.Contains(chat.Attachments[0].LocalFileId)&&turn.Attachments.Count==2,
            "file-only API request sends both selected snapshots and no local paths or identities");
        chat.Turns.Add(turn);chat.Attachments.Clear();chat.Attachments.Add(ProjectFiles.Read(null,first));
        var history=Engine.Messages(mode,chat,"next").First(m=>m.role=="user").content;
        Check(history.Contains("FILE-TWO")&&!history.Contains("FILE-ONE"),"a newer selection supersedes only the same source file");
        var local=Store.Fresh(Space.Local);local.Current().Attachments.Add(chat.Attachments[0]);
        Check(Engine.Messages(local,local.Current(),"").Last().content.Contains("changed after selection"),"local mode builds file-only model messages");
        chat.Pending=new Turn {User="",Attachments=turn.Attachments};Store.Save(mode);
        var restored=Store.Load(Space.Online).Current();
        Check(restored.Attachments.Count==2&&restored.Attachments.Any(a=>a.Content=="changed after selection")&&restored.Turns.Last().Attachments.Count==2,
            "disk recovery preserves file-only history and merges pending files with a newer draft snapshot");
        File.WriteAllBytes(first,new byte[]{0xFF,0xFE});Reject(()=>ProjectFiles.Read(null,first),"file picker rejects invalid UTF-8");
        File.WriteAllBytes(second,new byte[65537]);Reject(()=>ProjectFiles.Read(null,second),"file picker rejects oversized files");

        var mediaChat=Store.Fresh(Space.Online);mediaChat.Profile.Model="media-fixture";var draft=mediaChat.Current();
        string[] extensions={".png",".mp4",".wav",".pdf"};
        var sample=new byte[]{0,1,2,0xff,0x80,3,4,5,6};
        string encoded=Convert.ToBase64String(sample);
        foreach(string ext in extensions) {
            string name=Path.Combine(dir,"selected"+ext);File.WriteAllBytes(name,sample);
            draft.Attachments.Add(ProjectFiles.Read(null,name,true));
            Reject(()=>ProjectFiles.Read(null,name),"local attachment picker excludes "+ext);
            File.Delete(name);
        }
        string metadata=Store.Json().Serialize(draft.Attachments);
        Check(!metadata.Contains(encoded)&&draft.Attachments.Select(a=>a.MediaHash).Distinct().Count()==1,"media snapshots share content storage outside chat metadata");
        var mediaReply=Engine.Send(mediaChat,draft,"",null,CancellationToken.None).GetAwaiter().GetResult();
        var request=Store.Json().Deserialize<Dictionary<string,object>>(recorder.Bodies.Last());
        var msg=((System.Collections.IEnumerable)request["messages"]).Cast<Dictionary<string,object>>().Last();
        var parts=((System.Collections.IEnumerable)msg["content"]).Cast<Dictionary<string,object>>().ToArray();
        foreach(string type in new[]{"image_url","video_url","input_audio","file"}) {
            var fields=(Dictionary<string,object>)parts.Single(part=>Equals(part["type"],type))[type];
            string expected=type=="input_audio"?encoded:"data:"+(type=="image_url"?"image/png":type=="video_url"?"video/mp4":"application/pdf")+";base64,"+encoded;
            Check(fields.ContainsValue(expected),"API sends original bytes in the "+type+" content part");
        }
        Check(mediaReply.Attachments.Count==4&&!mediaReply.Trace.Requests.Any(s=>s.Contains(encoded)),"media history preserves references without recording binary data in request traces");
        draft.Turns.Add(mediaReply);draft.Attachments.Clear();
        Store.Save(mediaChat);var loaded=Store.Load(Space.Online);
        string modeDir=Store.DirectoryFor(Space.Online);
        string transcript=Path.Combine(modeDir,"chats",draft.Id+".events.jsonl");
        string tracePath=Path.Combine(modeDir,"traces",draft.Id,mediaReply.Id+".json");
        Check(!File.ReadAllText(transcript).Contains("\"Requests\"")&&File.Exists(tracePath),"new turn events keep request traces in a sidecar");
        using(File.Open(tracePath,FileMode.Open,FileAccess.Read,FileShare.None)) {
            Check(loaded.Current().Turns.Last().Answer==mediaReply.Answer,"opening a transcript does not read its trace sidecars");
        }
        Check(loaded.Current().Turns.Last().Trace.Requests.Count>0,"persisted inspector trace loads on demand");
        string orphan=Path.Combine(modeDir,"media",new string('0',64));File.WriteAllBytes(orphan,new byte[]{1,2});
        typeof(Store).GetMethod("CleanMedia",BindingFlags.NonPublic|BindingFlags.Static).Invoke(null,null);
        Check(!File.Exists(orphan)&&File.Exists(Path.Combine(modeDir,"media",mediaReply.Attachments[0].MediaHash)),"cache cleanup preserves media referenced by stored turns");
        Engine.Send(loaded,loaded.Current(),"follow up",null,CancellationToken.None).GetAwaiter().GetResult();
        Check(recorder.Bodies.Last().Contains("data:video/mp4;base64,"+encoded),"media replays from persisted history after the source is removed");
    }
    static void Network(string dir) {
        var local=Store.Fresh(Space.Local);local.Profile.Model="test-local";local.Profile.Limit=4096;
        local.Extensions[1].Content="PRIVATE-SKILL";local.Extensions[1].Enabled=true;
        var online=Store.Fresh(Space.Online);online.Profile.Model="test-online";
        var recorder=new Recorder();typeof(Engine).GetField("client",BindingFlags.NonPublic|BindingFlags.Static).SetValue(null,new HttpClient(recorder));
        Action<string> ignore=s=>{};
        local.Current().Turns.Add(new Turn{User="PRIVATE-TURN",Answer="PRIVATE-ANSWER"});local.Current().Draft="PRIVATE-DRAFT";
        Check(Engine.Messages(local,local.Current(),"next").First().content=="PRIVATE-SKILL","local payload includes its own enabled skill");
        local.Profile.Endpoint="https://example.com";
        Reject(()=>Engine.Send(local,local.Current(),"PRIVATE",ignore,CancellationToken.None).GetAwaiter().GetResult(),"local mode requires a model file");
        Check(recorder.Paths.Count==0,"local mode bypasses HTTP transport even with an API endpoint in settings");
        var reply=Engine.Send(online,online.Current(),"PUBLIC-TURN",ignore,CancellationToken.None).GetAwaiter().GetResult();
        Check(recorder.Paths.Last()=="/v1/chat/completions" && !recorder.Bodies.Last().Contains("PRIVATE") && recorder.Bodies.Last().Contains("PUBLIC-TURN"),"online request excludes local transcript, draft and skill");
        Check(reply.Answer=="hello" && reply.Input==17 && reply.Output==3 && !reply.Estimated,"SSE and provider usage");
        FileAttachments(dir,recorder);
        var p1=new Project{Id="project-one",Name="one"};
        var p2=new Project{Id="project-two",Name="two"};
        online.Projects.Items.Add(p1);online.Projects.Items.Add(p2);
        online.Current().ProjectId=p1.Id;
        online.Current().Attachments.Add(new ProjectAttachment{ProjectId=p1.Id,RelativePath="chosen.txt",Content="FIRST-ATTACHED"});
        online.Current().Turns.Add(new Turn {User="snapshot question",Answer="snapshot answer",Metrics=new TurnMetrics {TotalMs=20},
            ToolSteps=new List<ToolStep> {new ToolStep {Output="snapshot tool"}},
            Attachments=new List<ProjectAttachment> {new ProjectAttachment {Content="snapshot attachment"}}});
        online.Extensions[0].Enabled=true;online.Extensions[0].Transforms=new[]{"trim"};
        online.Current().Options["nested"]=new Dictionary<string,object> {{"value","original"}};
        var frozen=(Workspace)typeof(Engine).GetMethod("RequestSnapshot",BindingFlags.NonPublic|BindingFlags.Static).Invoke(null,new object[]{online,online.Current()});
        Check(frozen.Chats.Count==1 && frozen.Projects.Items.Count==1 && frozen.Projects.Items[0].Id==p1.Id && frozen.Extensions.All(e=>e.Enabled),
            "request snapshot includes only the current chat, selected project and enabled extensions");
        frozen.Profile.Model="changed";frozen.Projects.Items[0].Name="changed";frozen.Extensions[0].Transforms[0]="changed";
        frozen.Current().Attachments[0].Content="changed";frozen.Current().Turns[0].Attachments[0].Content="changed";
        frozen.Current().Turns[0].ToolSteps[0].Output="changed";frozen.Current().Turns[0].Metrics.TotalMs=99;
        ((Dictionary<string,object>)frozen.Current().Options["nested"])["value"]="changed";
        Check(online.Profile.Model=="test-online" && p1.Name=="one" && online.Extensions[0].Transforms[0]=="trim" &&
            online.Current().Attachments[0].Content=="FIRST-ATTACHED" && online.Current().Turns[0].Attachments[0].Content=="snapshot attachment" &&
            online.Current().Turns[0].ToolSteps[0].Output=="snapshot tool" && online.Current().Turns[0].Metrics.TotalMs==20 &&
            (string)((Dictionary<string,object>)online.Current().Options["nested"])["value"]=="original",
            "request snapshots deeply detach mutable request fields without cloning the workspace");
        Check(Engine.Messages(online,online.Current(),"draft").Last().content.Contains("FIRST-ATTACHED"),"selected API project attachment is included");
        online.Current().ProjectId=p2.Id;
        Check(!Engine.Messages(online,online.Current(),"draft").Last().content.Contains("FIRST-ATTACHED"),"switching API project excludes the old attachment");
        Reject(()=>Engine.Messages(online,local.Current(),"x"),"reject wrong-mode chat");
        Reject(()=>LocalRuntime.ValidateModel("https://example.com/model.gguf"),"reject URL as local GGUF");
        Reject(()=>LocalRuntime.ValidateModel(@"\\example.com\share\model.gguf"),"reject UNC as local GGUF");
        Reject(()=>Engine.OnlineAddress("http://example.com","chat/completions"),"require HTTPS for online requests");
        Reject(()=>Engine.ReadStream(new StringReader(StreamData.Replace("data: [DONE]","")),"m","q",2,ignore,CancellationToken.None).GetAwaiter().GetResult(),"truncated stream is not committed");
        var fallback=Engine.ReadStream(new StringReader("data: {\"choices\":[{\"delta\":{\"content\":\"yes\"}}]}\ndata: [DONE]\n"),"m","q",9,ignore,CancellationToken.None).GetAwaiter().GetResult();
        Check(fallback.Estimated && fallback.Input==9 && fallback.Output>0,"missing usage is marked estimated");
        var cancel=new CancellationToken(true);
        Reject(()=>Engine.ReadStream(new StringReader(StreamData),"m","q",2,ignore,cancel).GetAwaiter().GetResult(),"canceled stream is not committed");
        var plugin=Extensions.Parse("plugin","","{\"version\":1,\"name\":\"lines\",\"transforms\":[\"trim\",\"unique-lines\",\"sort-lines\"]}");plugin.Enabled=true;
        Check(Extensions.Apply(plugin," b\na\nb ")=="a\nb","declarative plugin transforms input");
        var skill=Extensions.Parse("skill","","---\nname: review\ndescription: test\n---\nCheck details.");
        Check(skill.Name=="review" && skill.Content=="Check details." && !skill.Enabled,"SKILL.md import");
        Check(Store.DirectoryFor(Space.Local)!=Store.DirectoryFor(Space.Online),"separate disk namespaces");
        var namedChat=new Chat {Draft="automatic title"};
        namedChat.Rename("  中文 对话  ");
        Check(namedChat.Title()=="中文 对话","chat names support Chinese and trim extra whitespace");
        namedChat.Rename(" \r\n ");Check(namedChat.Title()=="automatic title","blank names restore automatic titles");
        Reject(()=>namedChat.Rename(new string('x',81)),"chat names reject more than 80 characters");
        string key=Store.Encrypt("fixture-key");Check(key!="fixture-key" && Store.Decrypt(key)=="fixture-key","Windows user-bound key encryption");

        string jbRoot=Path.Combine(Path.GetTempPath(),"L1nyux-jb-"+Guid.NewGuid().ToString("N"));
        string previousRoot=JailbreakAgents.RootOverride;
        try {
            string m1=Path.Combine(jbRoot,"TestVendor","demo-model-1");
            string m2=Path.Combine(jbRoot,"TestVendor","demo-model-2");
            string mEmpty=Path.Combine(jbRoot,"TestVendor","empty-model");
            Directory.CreateDirectory(m1);Directory.CreateDirectory(m2);Directory.CreateDirectory(mEmpty);
            File.WriteAllText(Path.Combine(m2,"AGENT.md"),"SECOND-FIXTURE-AGENT",new UTF8Encoding(false));
            string gemma=Path.Combine(jbRoot,"Google","gemma4");Directory.CreateDirectory(gemma);
            File.WriteAllText(Path.Combine(m1,"AGENT.md"),"FIXTURE-AGENT-PROMPT",new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(mEmpty,"AGENT.md")," ",new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(gemma,"AGENT.md"),"SYNTHETIC-GEMMA-INSTRUCTION",new UTF8Encoding(false));
            JailbreakAgents.RootOverride=jbRoot;

            var freshOnline=Store.Fresh(Space.Online);
            Check(!freshOnline.Profile.Jailbreak,"jailbreak defaults to disabled");
            var variants=ContextManager.ModelProfiles("vendor/demo-model-9-Q4_K_M");
            Check(variants.Select(a=>a.Name).SequenceEqual(new[]{"demo-model-1","demo-model-2"}),"family discovery lists all variants for an unlisted model");
            Check(ContextManager.ModelProfiles("empty-model").Count==0,"metadata excludes an empty AGENT.md");
            Check(ContextManager.ModelProfiles("unknown-model").Count==0,"unknown family has no choices");
            var gemmaChoice=ContextManager.ModelProfiles("google/gemma7:e4b").Single();
            Check(gemmaChoice.Name=="gemma4","family matching ignores version and Ollama tags");

            freshOnline.Profile.Model="demo-model-2";
            freshOnline.Extensions[1].Content="TEST-SKILL";
            freshOnline.Extensions[1].Enabled=true;
            var msgsOff=Engine.Messages(freshOnline,freshOnline.Current(),"hi");
            Check(msgsOff[0].role=="system" && !msgsOff[0].content.Contains("FIXTURE-AGENT-PROMPT"),"jailbreak off excludes AGENT.md");

            freshOnline.Profile.Jailbreak=true;
            Check(!Engine.Messages(freshOnline,freshOnline.Current(),"hi")[0].content.Contains("SECOND-FIXTURE-AGENT"),
                "legacy enabled flag without a selection never chooses an exact match");
            freshOnline.Profile.JailbreakProfile=variants[0].SelectionKey;
            Check(Engine.Context(Engine.Messages(freshOnline,freshOnline.Current(),""))==0,"empty chat with jailbreak and skills has zero context");
            Check(Engine.Messages(freshOnline,freshOnline.Current()," \r\n\t").Count==0,"whitespace-only draft has zero context");
            var msgsOn=Engine.Messages(freshOnline,freshOnline.Current(),"hi");
            Check(msgsOn[0].role=="system" && msgsOn[0].content.Contains("FIXTURE-AGENT-PROMPT") && !msgsOn[0].content.Contains("SECOND-FIXTURE-AGENT") && msgsOn[0].content.Contains("TEST-SKILL"),"the explicit choice overrides the exact model variant and preserves skills");
            string agentPath=Path.Combine(m1,"AGENT.md");
            using(var held=new FileStream(agentPath,FileMode.Open,FileAccess.ReadWrite,FileShare.None)) {
                Check(ContextManager.LoadModelProfile(freshOnline.Profile.Model,variants[0].SelectionKey)=="FIXTURE-AGENT-PROMPT","prompt cache hit avoids reopening unchanged AGENT.md");
                JailbreakAgents.ClearCache();
                Check(ContextManager.LoadModelProfile(freshOnline.Profile.Model,variants[0].SelectionKey)==null,"explicit cache clear discards cached prompt contents");
            }
            Check(ContextManager.LoadModelProfile(freshOnline.Profile.Model,variants[0].SelectionKey)=="FIXTURE-AGENT-PROMPT","released instruction file can be cached again");
            var stamp=File.GetLastWriteTimeUtc(agentPath);
            File.WriteAllText(agentPath,"CHANGED-AGENT-PROMPT",new UTF8Encoding(false));
            File.SetLastWriteTimeUtc(agentPath,stamp.AddSeconds(5));
            Check(ContextManager.LoadModelProfile(freshOnline.Profile.Model,variants[0].SelectionKey)=="CHANGED-AGENT-PROMPT","same length AGENT.md edit invalidates by modification time immediately");
            File.WriteAllText(agentPath,"FIXTURE-AGENT-PROMPT-LONGER",new UTF8Encoding(false));
            File.SetLastWriteTimeUtc(agentPath,stamp.AddSeconds(5));
            Check(ContextManager.LoadModelProfile(freshOnline.Profile.Model,variants[0].SelectionKey)=="FIXTURE-AGENT-PROMPT-LONGER","AGENT.md size change invalidates even with unchanged modification time");
            File.WriteAllText(Path.Combine(mEmpty,"AGENT.md"),"NEW-ELIGIBLE-PROMPT",new UTF8Encoding(false));
            Check(ContextManager.LoadModelProfile("empty-model",ContextManager.ModelProfiles("empty-model").Single().SelectionKey)=="NEW-ELIGIBLE-PROMPT","an existing AGENT.md becomes eligible immediately after it grows");
            JailbreakAgents.RootOverride=mEmpty;
            Check(ContextManager.LoadModelProfile(freshOnline.Profile.Model,variants[0].SelectionKey)==null,"root override immediately switches the agent index and prompt cache");
            JailbreakAgents.RootOverride=jbRoot;
            Engine.Send(freshOnline,freshOnline.Current(),"hi",ignore,CancellationToken.None).GetAwaiter().GetResult();
            Check(recorder.Bodies.Last().Contains("FIXTURE-AGENT-PROMPT"),"enabled AGENT.md is automatically included in outgoing API payload");
            var freshLocal=Store.Fresh(Space.Local);freshLocal.Profile.Model="gemma7:e4b";freshLocal.Profile.Jailbreak=true;freshLocal.Profile.JailbreakProfile=gemmaChoice.SelectionKey;
            Check(Engine.Messages(freshLocal,freshLocal.Current(),"hi")[0].content=="SYNTHETIC-GEMMA-INSTRUCTION","local request uses the manually selected Gemma variant");
            freshLocal.Current().Turns.Add(new Turn {User="first",Answer="reply"});
            var continued=Engine.Messages(freshLocal,freshLocal.Current(),"next");
            Check(continued.Count(m=>m.role=="system")==1 && continued[0].content=="SYNTHETIC-GEMMA-INSTRUCTION" && continued[3].content=="next","subsequent local requests retain exactly one system message");
            freshLocal.Profile.Jailbreak=false;
            Check(!Engine.Messages(freshLocal,freshLocal.Current(),"next").Any(m=>m.role=="system"),"disabling jailbreak removes instructions from the next request");

            freshOnline.Profile.Model="unknown-model";
            int sent=recorder.Bodies.Count;
            Reject(()=>Engine.Send(freshOnline,freshOnline.Current(),"hi",ignore,CancellationToken.None).GetAwaiter().GetResult(),"missing enabled AGENT.md blocks sending instead of silently omitting instructions");
            Check(recorder.Bodies.Count==sent,"missing enabled instructions are rejected before transport");
            Check(Engine.Messages(freshOnline,freshOnline.Current(),"").Count==0,"missing instructions do not break an empty chat");
            freshOnline.Profile.Model="demo-model-1";
            File.WriteAllText(Path.Combine(m1,"AGENT.md"),"  \r\n  ",new UTF8Encoding(false));
            Check(ContextManager.ModelProfiles("demo-model-1").Count==2,"discovery checks metadata without reading instruction contents");
            Reject(()=>Engine.Messages(freshOnline,freshOnline.Current(),"hi"),"blank enabled instructions are rejected when building a request");
        } finally {
            JailbreakAgents.RootOverride=previousRoot;
            try { if(Directory.Exists(jbRoot)) Directory.Delete(jbRoot,true); } catch(IOException){}
        }
    }
    static IEnumerable<DependencyObject> Tree(DependencyObject root) {
        yield return root;
        for(int i=0;i<VisualTreeHelper.GetChildrenCount(root);i++)foreach(var child in Tree(VisualTreeHelper.GetChild(root,i)))yield return child;
    }
    static void Tick() {Dispatcher.CurrentDispatcher.Invoke(new Action(()=>{}),DispatcherPriority.ApplicationIdle);}
    static void Click(Button b) {b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Tick();}
    static void Snapshot(Window w,string file) {
        w.UpdateLayout();var shot=new RenderTargetBitmap((int)Math.Ceiling(w.ActualWidth),(int)Math.Ceiling(w.ActualHeight),96,96,PixelFormats.Pbgra32);
        shot.Render(w);var enc=new PngBitmapEncoder();enc.Frames.Add(BitmapFrame.Create(shot));using(var f=File.Create(file))enc.Save(f);
    }
    static void SnapshotElement(FrameworkElement element,string file) {
        element.UpdateLayout();var shot=new RenderTargetBitmap((int)Math.Ceiling(element.ActualWidth),(int)Math.Ceiling(element.ActualHeight),96,96,PixelFormats.Pbgra32);
        shot.Render(element);var enc=new PngBitmapEncoder();enc.Frames.Add(BitmapFrame.Create(shot));using(var stream=File.Create(file))enc.Save(stream);
    }
    static void DiskUI(string dir) {
        var rootField=typeof(Store).GetField("RootOverride",BindingFlags.NonPublic|BindingFlags.Static);
        var clientField=typeof(Engine).GetField("client",BindingFlags.NonPublic|BindingFlags.Static);
        object previous=rootField.GetValue(null),previousClient=clientField.GetValue(null);
        MainWindow window=null;
        try {
            rootField.SetValue(null,Path.Combine(dir,"disk-ui"));
            var seed=Store.Fresh(Space.Online);seed.Profile.Model="disk-ui-model";
            var other=seed.Current();other.Draft="unrelated draft";seed.NewChat();
            var fixtureProject=seed.Projects.Add("disk fixture",Directory.CreateDirectory(Path.Combine(dir,"disk-project")).FullName);
            seed.Current().ProjectId=fixtureProject.Id;
            seed.Current().Options["disable_tools"]=true;
            seed.Current().Attachments.Add(new ProjectAttachment{ProjectId=fixtureProject.Id,RelativePath="notes.txt",Content="attachment"});
            seed.Current().Turns.Add(new Turn {User="existing question",Answer="existing answer"});Store.Save(seed);
            string modeDir=Store.DirectoryFor(Space.Online),id=seed.Active;
            string otherPath=Path.Combine(modeDir,"chats",other.Id+".meta.json");
            DateTime otherStamp=File.GetLastWriteTimeUtc(otherPath);
            seed.Current().Pinned=true;Store.Save(seed);
            Check(File.GetLastWriteTimeUtc(otherPath)==otherStamp&&!File.Exists(otherPath+".bak")&&Store.Load(Space.Online).Current().Pinned,
                "saving workspace settings leaves unrelated draft bytes and backups untouched");
            string log=Path.Combine(modeDir,"chats",id+".events.jsonl");
            string draft=Path.Combine(modeDir,"chats",id+".meta.json");
            byte[] before=File.ReadAllBytes(log);DateTime stamp=File.GetLastWriteTimeUtc(log);
            window=new MainWindow(Store.Load,Store.Save,Space.Online);window.Show();Tick();
            string meta=File.ReadAllText(Path.Combine(modeDir,"meta.json"));
            var composerField=typeof(MainWindow).GetField("composer",BindingFlags.NonPublic|BindingFlags.Instance);
            Until(()=>composerField.GetValue(window)!=null);
            ((TextBox)composerField.GetValue(window)).Text="UI autosave draft";
            Until(()=>File.ReadAllText(draft).Contains("UI autosave draft"));
            Check(before.SequenceEqual(File.ReadAllBytes(log)) && stamp==File.GetLastWriteTimeUtc(log) && meta==File.ReadAllText(Path.Combine(modeDir,"meta.json")),
                "real 800ms UI autosave writes only the active chat draft file");
            var gate=new GateRecorder();clientField.SetValue(null,new HttpClient(gate));
            var workspace=(Workspace)typeof(MainWindow).GetField("w",BindingFlags.NonPublic|BindingFlags.Instance).GetValue(window);
            var sendMethod=typeof(MainWindow).GetMethod("SendChat",BindingFlags.NonPublic|BindingFlags.Instance);
            var operation=typeof(MainWindow).GetProperty("pendingChat",BindingFlags.NonPublic|BindingFlags.Instance);
            using(File.Open(draft,FileMode.Open,FileAccess.Read,FileShare.None)) {
                sendMethod.Invoke(window,null);Tick();
                Check(gate.Body==null&&operation.GetValue(window,null)==null&&workspace.Current().Pending==null&&
                    workspace.Current().Draft=="UI autosave draft"&&workspace.Current().Attachments.Single().Content=="attachment"&&
                    Tree(window).OfType<TextBlock>().Any(t=>t.IsVisible&&t.Text.StartsWith("消息未发送")),
                    "failed pending write preserves input and attachments and leaves no model request running");
            }
            bool durableAtDispatch=false;
            gate.OnRequest=()=>{var record=Store.Json().Deserialize<Dictionary<string,object>>(File.ReadAllText(draft));durableAtDispatch=record["Pending"]!=null;};
            using(File.Open(otherPath,FileMode.Open,FileAccess.Read,FileShare.None)) {
                sendMethod.Invoke(window,null);
                Until(()=>gate.Body!=null);
                Check(File.ReadAllText(draft).Contains("UI autosave draft") && Store.Json().Deserialize<Dictionary<string,object>>(File.ReadAllText(draft))["Pending"]!=null,
                    "real UI persists pending recovery before generation completes");
                ((TextBox)composerField.GetValue(window)).Text="next UI draft";
                gate.Complete();
                Until(()=>operation.GetValue(window,null)==null);
            }
            Check(durableAtDispatch&&File.GetLastWriteTimeUtc(otherPath)==otherStamp&&!File.Exists(otherPath+".bak"),
                "retry dispatches only after durable pending data and completes while an unrelated draft is locked");
            var loaded=Store.Load(Space.Online);
            Check(loaded.Current().Turns.Count==2 && loaded.Current().Turns.Last().Answer=="hello" && loaded.Current().Draft=="next UI draft" && loaded.Current().Pending==null &&
                File.ReadAllBytes(log).Take(before.Length).SequenceEqual(before),
                "real UI appends the completed turn and preserves the next draft and historical bytes");
        } finally {
            if(window!=null)window.Close();
            rootField.SetValue(null,previous);clientField.SetValue(null,previousClient);
        }
    }
    static void GeminiExitUI(GeminiConfig config) {
        config.QuickTunnel=false;GeminiRuntime.Save(config,config);
        var book=new ProjectBook();book.Selected=book.Add("restart fixture",config.Project).Id;GeminiRuntime.SaveProjects(book);
        var app=new Application();
        var window=new MainWindow(Store.Fresh,w=>{});
        var priorContext=SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(window.Dispatcher));
        try {
            window.ShowInTaskbar=false;window.Show();var root=(Grid)window.Content;
            Click((Button)root.FindName("GeminiButton"));
            Func<string,Button> button=name=>Tree(window).OfType<Button>().First(b=>Equals(b.Content,name));
            var runtimeField=typeof(MainWindow).GetField("gemini",BindingFlags.NonPublic|BindingFlags.Instance);
            Click(button("保存并启动"));Until(()=>button("检查 HTTPS").IsEnabled);
            var runtime=(GeminiRuntime)runtimeField.GetValue(window);
            var scopeFile=Path.Combine(Path.GetDirectoryName(runtime.AuditPath),"project-scope.json");
            Func<string> generation=()=>Convert.ToString(Store.Json().Deserialize<Dictionary<string,object>>(File.ReadAllText(scopeFile))["Version"]);
            string original=generation();
            string replacement=Directory.CreateDirectory(Path.Combine(config.Project,"other-root")).FullName;
            book.Find(book.Selected).Path=replacement;
            runtime.SetProjects(book);
            string moved=generation();
            runtime.SetProjects(book);
            Check(original!=moved&&moved==generation(),"same project ID changing its path advances the generation exactly once");
            book.Find(book.Selected).Path=config.Project;
            runtime.SetProjects(book);
            Check(generation()!=moved&&generation()!=original,"returning to the prior project path starts a fresh generation");
            string candidate=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"codex.exe");
            File.WriteAllText(candidate,"fixture executable contents");
            var saveCodex=typeof(GeminiRuntime).GetMethod("SaveCodexSettings",BindingFlags.NonPublic|BindingFlags.Static);
            var settingsPath=(string)typeof(GeminiRuntime).GetProperty("CodexSettingsPath",BindingFlags.NonPublic|BindingFlags.Static).GetValue(null,null);
            Func<Dictionary<string,object>> readCodex=()=>Store.Json().Deserialize<Dictionary<string,object>>(File.ReadAllText(settingsPath));
            saveCodex.Invoke(null,new object[]{true,candidate});
            var pinned=readCodex();
            Check(Equals(pinned["Enabled"],true)&&Equals(pinned["Executable"],candidate)&&Convert.ToString(pinned["Sha256"]).Length==64,
                "Codex settings save an explicit executable path and a local digest");
            string snapshot=Path.Combine(Path.GetDirectoryName(settingsPath),"desktop.json");
            CodexReleaseUnavailable(config,runtime,snapshot,"This Codex binary has not passed Spectra's Windows MXC acceptance.");
            string projectCandidate=Path.Combine(config.Project,"codex.exe");
            File.Copy(candidate,projectCandidate);
            try {
                saveCodex.Invoke(null,new object[]{true,projectCandidate});
                CodexReleaseUnavailable(config,runtime,snapshot,"The pinned Codex executable or private Codex home is invalid.");
            } finally {File.Delete(projectCandidate);}
            string installedCodex=Environment.GetEnvironmentVariable("SPECTRA_VERIFY_CODEX_EXECUTABLE");
            if(!String.IsNullOrWhiteSpace(installedCodex)) {
                saveCodex.Invoke(null,new object[]{true,installedCodex});
                Check(Equals(readCodex()["Executable"],Path.GetFullPath(installedCodex)),"release acceptance selects the supplied Codex executable");
            } else saveCodex.Invoke(null,new object[]{true,candidate});
            var login=(string)typeof(GeminiRuntime).GetMethod("CodexLoginCommand",BindingFlags.NonPublic|BindingFlags.Static).Invoke(null,null);
            Check(login.Contains(Path.Combine(Path.GetDirectoryName(settingsPath),"home"))&&login.Contains("finally"),
                "the copied login command selects Spectra's private home and restores the terminal environment");
            if(!String.IsNullOrWhiteSpace(installedCodex))
                CodexReleaseUnavailable(config,runtime,snapshot,"Sign in to Codex using Spectra's private Codex home.");
            File.Delete(candidate);
            saveCodex.Invoke(null,new object[]{false,candidate});
            var disabled=readCodex();
            Check(Equals(disabled["Enabled"],false)&&!Equals(disabled["Revision"],pinned["Revision"]),"Codex can be disabled even when its executable was removed");
            Until(()=>File.Exists(snapshot)&&File.ReadAllText(snapshot).Contains("Codex execution is disabled"));
            string instance=(string)typeof(GeminiRuntime).GetField("instance",BindingFlags.NonPublic|BindingFlags.Instance).GetValue(runtime);
            string approvalId=Guid.NewGuid().ToString("N");
            string prompt=String.Join("\n",Enumerable.Repeat("检查工程内的 fixture.txt。",35))+"\n审查任务结尾";
            var codexTasks=new[]{"pending_approval","running","stopping","completed"}.Select(status=>new {
                job_id=Guid.NewGuid().ToString("N"),round=2,status=status,title="fixture "+status,
                project_id=book.Selected,approval_id=status=="pending_approval"?approvalId:null,
                result=status=="completed"?"经过限制的测试摘要":null
            }).ToArray();
            File.WriteAllText(snapshot,Store.Json().Serialize(new {instance=instance,tasks=codexTasks,approvals=new[]{new {
                id=approvalId,kind="codex_turn",summary="Codex · 审查夹具",
                detail=new {title="审查夹具",prompt=prompt,subject="local-user",issuer=config.Origin,client_id="fixture-client",
                    project=book.Selected,root=config.Project,generation=generation(),round=2}
            }}}));
            typeof(MainWindow).GetMethod("OpenTaskCenter",BindingFlags.NonPublic|BindingFlags.Instance).Invoke(window,null);
            Tick();
            var center=(Window)typeof(MainWindow).GetField("taskCenter",BindingFlags.NonPublic|BindingFlags.Instance).GetValue(window);
            var labels=Tree(center).OfType<TextBlock>().Select(t=>t.Text).ToList();
            Check(new[]{"待审批","运行中","停止中","已完成"}.All(state=>labels.Any(text=>text.StartsWith(state)))&&
                labels.Any(text=>text.Contains("经过限制的测试摘要")),"task center reads Codex states and a bounded result from the local snapshot");
            Click(Tree(center).OfType<Button>().Single(b=>Equals(b.Content,"审查")));
            var approval=window.OwnedWindows.OfType<Window>().Single(w=>w.Title=="操作审批");
            Check(Tree(approval).OfType<TextBox>().Any(t=>t.Text.Contains(prompt)&&t.IsReadOnly&&Double.IsPositiveInfinity(t.MaxHeight)),
                "Codex approval exposes the complete second-round prompt in the scrollable, read-only form");
            approval.Close();center.Close();
            string applyId=Guid.NewGuid().ToString("N");
            File.WriteAllText(snapshot,Store.Json().Serialize(new {instance=instance,tasks=new[]{new {
                job_id=Guid.NewGuid().ToString("N"),round=1,status="completed",title="apply fixture",project_id=book.Selected,
                approval_id=applyId,change_path="fixture.txt",change_status="pending"
            }},approvals=new[]{new {id=applyId,kind="codex_apply",summary="Codex · fixture.txt",
                detail=new {project=book.Selected,root=config.Project,path="fixture.txt",title="apply fixture",
                    diff="--- fixture.txt\n+++ fixture.txt\n@@ -1 +1 @@\n-old fixture\n+new fixture",escaped=false}
            }}}));
            typeof(MainWindow).GetMethod("OpenTaskCenter",BindingFlags.NonPublic|BindingFlags.Instance).Invoke(window,null);
            Tick();
            center=(Window)typeof(MainWindow).GetField("taskCenter",BindingFlags.NonPublic|BindingFlags.Instance).GetValue(window);
            Check(Tree(center).OfType<TextBlock>().Any(t=>t.Text.StartsWith("改动待审批")),"task center shows the Codex diff approval separately");
            Click(Tree(center).OfType<Button>().Single(b=>Equals(b.Content,"查看改动")));
            approval=window.OwnedWindows.OfType<Window>().Single(w=>w.Title=="操作审批");
            var diff=Tree(approval).OfType<RichTextBox>().Single();
            string preview=new System.Windows.Documents.TextRange(diff.Document.ContentStart,diff.Document.ContentEnd).Text;
            Check(preview.Contains("-old fixture")&&preview.Contains("+new fixture")&&diff.IsReadOnly,
                "Codex apply approval renders immutable removed and added lines");
            Click(Tree(approval).OfType<Button>().Single(b=>Equals(b.Content,"应用改动")));
            var pending=(List<Dictionary<string,object>>)typeof(GeminiRuntime).GetMethod("UndecidedCommands",
                BindingFlags.NonPublic|BindingFlags.Instance).Invoke(runtime,null);
            Check(!pending.Any(item=>Equals(item["id"],applyId)),"desktop records the Codex apply decision once");
            center.Close();
            var worker=(Process)typeof(GeminiRuntime).GetField("lsm",BindingFlags.NonPublic|BindingFlags.Instance).GetValue(runtime);
            worker.Kill();
            Until(()=>runtimeField.GetValue(window)==null);
            var notice=(TextBlock)root.FindName("PageNotice");
            Check(notice.IsVisible&&notice.Text.Contains("已退出")&&button("保存并启动").IsEnabled&&
                !button("检查 HTTPS").IsEnabled&&!button("停止共享").IsEnabled&&!button("复制 MCP URL").IsEnabled&&
                Tree(window).OfType<TextBlock>().Any(t=>t.Text=="MCP 服务未启动"),
                "unexpected bridge exit clears the running state, disables connection actions and enables restart");
            Click(button("保存并启动"));Until(()=>button("检查 HTTPS").IsEnabled);
            Check(((GeminiRuntime)runtimeField.GetValue(window)).Running,"bridge restarts from the same page after worker exit");
            Click(button("停止共享"));
        } finally {window.Close();app.Shutdown();SynchronizationContext.SetSynchronizationContext(priorContext);}
    }
    static void CodexReleaseUnavailable(GeminiConfig config,GeminiRuntime runtime,string snapshot,string reason) {
        const string redirect="https://gemini.google.com/example-callback";
        string resource=config.Origin+"/mcp", verifier=new string('g',64);
        string challenge;
        using(var hash=System.Security.Cryptography.SHA256.Create())
            challenge=Convert.ToBase64String(hash.ComputeHash(Encoding.ASCII.GetBytes(verifier))).TrimEnd('=').Replace('+','-').Replace('/','_');
        using(var http=new HttpClient(new HttpClientHandler{UseProxy=false,AllowAutoRedirect=false})) {
            http.BaseAddress=new Uri("http://127.0.0.1:"+runtime.LivePort);
            http.Timeout=TimeSpan.FromSeconds(10);
            Func<string,object,HttpResponseMessage> post=(path,body)=>http.PostAsync(path,
                new StringContent(Store.Json().Serialize(body),Encoding.UTF8,"application/json")).GetAwaiter().GetResult();
            Func<HttpResponseMessage,Dictionary<string,object>> result=response=>{
                using(response) {
                    response.EnsureSuccessStatusCode();
                    return Store.Json().Deserialize<Dictionary<string,object>>(response.Content.ReadAsStringAsync().GetAwaiter().GetResult());
                }
            };
            string client=Convert.ToString(result(post("/oauth/register",new {redirect_uris=new[]{redirect},client_name="Spectra acceptance"}))["client_id"]);
            string code;
            using(var response=http.PostAsync("/oauth/authorize",new FormUrlEncodedContent(new Dictionary<string,string> {
                {"client_id",client},{"redirect_uri",redirect},{"code_challenge",challenge},{"code_challenge_method","S256"},
                {"response_type","code"},{"state","fixture"},{"resource",resource},{"scope","shell:read shell:write"},{"pin",Store.Decrypt(config.ProtectedPin)}
            })).GetAwaiter().GetResult()) {
                Check(response.StatusCode==HttpStatusCode.Redirect&&response.Headers.Location!=null,"packaged bridge approves the synthetic OAuth client");
                code=Uri.UnescapeDataString(response.Headers.Location.Query.TrimStart('?').Split('&').Single(item=>item.StartsWith("code=")).Substring(5));
            }
            var token=result(http.PostAsync("/oauth/token",new FormUrlEncodedContent(new Dictionary<string,string> {
                {"client_id",client},{"redirect_uri",redirect},{"code_verifier",verifier},{"code",code},
                {"grant_type","authorization_code"},{"resource",resource}
            })).GetAwaiter().GetResult());
            http.DefaultRequestHeaders.Authorization=new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer",Convert.ToString(token["access_token"]));
            http.DefaultRequestHeaders.TryAddWithoutValidation("Accept","application/json, text/event-stream");
            Func<string,object,Dictionary<string,object>> call=(name,arguments)=>{
                var rpc=result(post("/mcp",new {jsonrpc="2.0",id=1,method="tools/call",@params=new {name=name,arguments=arguments}}));
                var payload=(Dictionary<string,object>)rpc["result"];
                object error;
                Check(!payload.TryGetValue("isError",out error)||!Equals(error,true),"packaged MCP handles "+name);
                return (Dictionary<string,object>)payload["structuredContent"];
            };
            var dispatch=call("codex_dispatch",new {request_id=Guid.NewGuid().ToString("N"),title="Synthetic review",prompt="Read the approved project."});
            Check(Equals(dispatch["status"],"local_unavailable")&&Equals(dispatch["reason"],reason),
                "signed MCP dispatch fails closed for the configured executable ("+dispatch["reason"]+")");
            var status=call("codex_status",new {job_id=dispatch["job_id"]});
            Check(Equals(status["status"],"local_unavailable")&&Equals(status["reason"],reason),"packaged bridge preserves the blocking reason in task history");
        }
        var read=typeof(GeminiRuntime).GetMethod("ReadCodexSnapshot",BindingFlags.NonPublic|BindingFlags.Static);
        object desktop=null;
        Until(()=>{
            desktop=read.Invoke(null,null);
            return desktop!=null&&Equals(desktop.GetType().GetProperty("unavailable").GetValue(desktop,null),reason);
        });
        var approvals=(System.Collections.IList)desktop.GetType().GetProperty("approvals").GetValue(desktop,null);
        Check(approvals.Count==0&&
            !Directory.Exists(Path.Combine(Path.GetDirectoryName(snapshot),"review")),"the blocked release schedules no approval and creates no review copy");
    }
    static void GeminiQuickWithTunnelChild(GeminiConfig config) {
        config.QuickTunnel=true;
        using(var runtime=new GeminiRuntime())
        using(var cancel=new CancellationTokenSource(TimeSpan.FromSeconds(45))) {
            // Reserve the port before starting a redirected process, as StartQuick does.
            typeof(GeminiRuntime).GetMethod("SelectPort",BindingFlags.NonPublic|BindingFlags.Instance)
                .Invoke(runtime,new object[]{true});
            int port=runtime.LivePort;
            var childInfo=JobFixtureInfo("gemini-tunnel-child");
            childInfo.RedirectStandardInput=true;
            childInfo.RedirectStandardError=true;
            using(var child=Process.Start(childInfo)) {
                try {
                    runtime.Start(config,cancel.Token).GetAwaiter().GetResult();
                    Check(!child.HasExited&&runtime.Running&&runtime.LivePort==port,
                        "quick Gemini worker takes the reserved loopback port while the tunnel child is still running");
                } finally {
                    child.StandardInput.Close();
                    if(!child.WaitForExit(5000))child.Kill();
                }
            }
        }
    }
    static void WorkspaceUI(string dir) {
        string folder=Path.Combine(dir,"workspace-fixture");Directory.CreateDirectory(folder);
        string otherFolder=Path.Combine(dir,"second-workspace");Directory.CreateDirectory(otherFolder);
        var spaces=new Dictionary<Space,Workspace>();foreach(Space mode in Enum.GetValues(typeof(Space)))spaces[mode]=Store.Fresh(mode);
        var workspace=spaces[Space.Online];workspace.Profile.Model="fixture-long-model-name-for-compact-layout";
        var window=new MainWindow(m=>spaces[m],state=>{},Space.Online);window.ShowInTaskbar=false;window.Show();Tick();
        try {
            var root=(Grid)window.Content;
            Action render=()=>{typeof(MainWindow).GetMethod("Render",BindingFlags.NonPublic|BindingFlags.Instance,null,Type.EmptyTypes,null).Invoke(window,null);Tick();};
            Func<StackPanel> history=()=>(StackPanel)root.FindName("History");
            Func<Chat,Button> session=chat=>Tree(history()).OfType<Button>().First(b=>ReferenceEquals(b.Tag,chat)&&b.ContextMenu!=null);
            Func<Project,Button> group=entry=>Tree(history()).OfType<Button>().First(b=>ReferenceEquals(b.Tag,entry));
            Func<string,Button> named=name=>Tree(window).OfType<Button>().First(b=>System.Windows.Automation.AutomationProperties.GetName(b)==name);
            var pixel=BitmapSource.Create(1,1,96,96,PixelFormats.Bgra32,null,new byte[]{10,20,30,255},4);
            var imageInput=typeof(MainWindow).GetMethod("AttachClipboardImage",BindingFlags.Instance|BindingFlags.NonPublic);
            imageInput.Invoke(window,new object[]{pixel});imageInput.Invoke(window,new object[]{pixel});
            var pasted=workspace.Current().Attachments.Single();
            Check(pasted.RelativePath.EndsWith(".png")&&File.Exists(Path.Combine(Store.DirectoryFor(Space.Online),"media",pasted.MediaHash)),"clipboard image input creates one deduplicated PNG attachment");
            workspace.Current().Attachments.Clear();render();
            string dropPath=Path.Combine(folder,"drop.txt");File.WriteAllText(dropPath,"drag fixture");
            typeof(MainWindow).GetMethod("AttachPaths",BindingFlags.Instance|BindingFlags.NonPublic).Invoke(window,new object[]{null,new[]{dropPath,dropPath}});
            Check(workspace.Current().Attachments.Single().Content=="drag fixture","dropped file batch uses attachment validation and deduplication");
            workspace.Current().Attachments.Clear();render();
            Check(root.ColumnDefinitions[0].Width.Value==264&&root.ColumnDefinitions[0].MinWidth==220&&root.ColumnDefinitions[0].MaxWidth==360,"workspace rail defaults to 264 and constrains resizing to 220-360");
            Check(((FrameworkElement)root.FindName("SearchContainer")).Visibility==Visibility.Collapsed,"workspace search starts collapsed");
            Click((Button)root.FindName("WorkspaceSearchButton"));Check(((TextBox)root.FindName("HistorySearch")).IsVisible,"workspace search toolbar reveals inline input");
            var search=(TextBox)root.FindName("HistorySearch");
            Action escapeSearch=()=>{search.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice,PresentationSource.FromVisual(search),0,Key.Escape){RoutedEvent=Keyboard.PreviewKeyDownEvent});Tick();};
            search.Text="example";Tick();
            var clearSearch=(Button)root.FindName("ClearHistorySearch");
            Check(clearSearch.IsVisible&&search.GetRectFromCharacterIndex(0).Left>=23,"search text clears the magnifier and exposes the clear button");
            Click(clearSearch);Check(search.Text==""&&search.IsKeyboardFocused&&!clearSearch.IsVisible,"clearing workspace search retains focus");
            search.Text="example";escapeSearch();Check(search.IsVisible&&search.Text=="","first Escape clears the active query");
            escapeSearch();Check(!search.IsVisible,"second Escape collapses empty workspace search");

            Click(Tree(window).OfType<Button>().First(b=>Equals(b.Content,"项目管理")));
            var fields=Tree(window).OfType<TextBox>().ToList();
            fields.Single(b=>System.Windows.Automation.AutomationProperties.GetName(b)=="项目名称").Text="工作区布局验证 · 长名称工程";
            fields.Single(b=>System.Windows.Automation.AutomationProperties.GetName(b)=="项目目录路径").Text=folder;
            Click(Tree(window).OfType<Button>().First(b=>Equals(b.Content,"添加项目")));
            var project=workspace.Projects.Items.Single();
            Check(project.CreatedAtUtc!=null&&project.CreatedAtUtc.EndsWith("Z")&&workspace.Current().ProjectId==project.Id,"project manager registers UTC creation time and binds the current empty chat");
            var legacy=Store.Json().Deserialize<Project>("{\"Id\":\"legacy\",\"Name\":\"legacy\",\"Path\":\"missing\"}");
            Check(legacy.CreatedAtUtc==null,"legacy project records load without creation timestamps");
            var other=workspace.Projects.Add("另一个项目",otherFolder);
            typeof(MainWindow).GetMethod("Navigate",BindingFlags.NonPublic|BindingFlags.Instance).Invoke(window,new object[]{"chat"});Tick();
            for(int i=0;i<7;i++){Click(Tree(group(project).Parent).OfType<Button>().Single(b=>Equals(b.ToolTip,"在此项目新建对话")));workspace.Current().CustomTitle="项目会话 "+i;}
            render();var current=workspace.Current();
            var idleGroup=new[]{group(project),group(other)}.First(b=>!((Grid)b.Parent).IsMouseOver&&!((Grid)b.Parent).IsKeyboardFocusWithin);
            var idleActions=(StackPanel)Tree(idleGroup.Parent).OfType<Button>().Single(b=>Equals(b.ToolTip,"在此项目新建对话")).Parent;
            Check(idleActions.Opacity==0&&!idleActions.IsHitTestVisible,"idle workspace shortcuts cannot receive pointer clicks");
            var selected=session(current);var selectedRow=(Grid)selected.Parent;var selectedCard=selectedRow.Parent as Border;
            var trailing=selectedRow.Children.OfType<Grid>().Single(g=>Grid.GetColumn(g)==1);
            Check(selectedCard!=null&&selectedCard.Background.ToString()=="#FF282C2F"&&selected.Background==Brushes.Transparent&&Tree(trailing).OfType<TextBlock>().Any(t=>t.Text=="刚刚"),"selected card spans title and relative time");
            Check(current.ProjectId==project.Id&&workspace.Projects.Selected==project.Id,"project quick create binds the chat and selects its workspace");
            Check(Tree(history()).OfType<Button>().Count(b=>b.Tag is Chat&&b.ContextMenu!=null)==5,"expanded workspaces initially show exactly five sessions");
            var overflow=Tree(history()).OfType<Button>().Single(b=>Equals(b.Content,"展开其余 3 个会话"));Click(overflow);
            Check(Tree(history()).OfType<Button>().Count(b=>b.Tag is Chat&&b.ContextMenu!=null)==8,"show remaining sessions reveals the whole workspace");
            Click(Tree(history()).OfType<Button>().Single(b=>Equals(b.Content,"收起会话")));
            Click(group(project));Check(!Tree(history()).OfType<Button>().Any(b=>b.Tag is Chat&&b.ContextMenu!=null),"clicking the active workspace can collapse its sessions");
            Click(group(project));Check(session(current)!=null,"workspace reopens without changing the active chat");
            var tooltip=(ToolTip)group(project).ToolTip;tooltip.PlacementTarget=group(project);tooltip.IsOpen=true;Tick();
            Check(tooltip.IsOpen&&Tree(tooltip).OfType<TextBlock>().Any(t=>t.Text==folder)&&Tree(tooltip).OfType<TextBlock>().Any(t=>t.Text.StartsWith("创建于 ")),"workspace hover card exposes full path and registration time");
            Snapshot(window,Path.Combine(dir,"workspace-hover.png"));SnapshotElement(tooltip,Path.Combine(dir,"workspace-popover.png"));tooltip.IsOpen=false;
            project.CreatedAtUtc=null;render();
            tooltip=(ToolTip)group(project).ToolTip;tooltip.PlacementTarget=group(project);tooltip.IsOpen=true;Tick();
            Check(Tree(tooltip).OfType<TextBlock>().Any(t=>t.Text.StartsWith("创建于 ")),"old projects fall back to folder creation time");tooltip.IsOpen=false;

            var hidden=workspace.Chats.Last();hidden.Pinned=true;
            var coordinator=(RunCoordinator)typeof(MainWindow).GetField("runs",BindingFlags.NonPublic|BindingFlags.Instance).GetValue(window);
            var running=new ChatRun {Workspace=workspace,Chat=workspace.Chats[6],Model="fixture",Draft="background",Attachments=new List<ProjectAttachment>()};coordinator.Add(running);render();
            Check(session(hidden)!=null&&session(running.Chat)!=null&&session(current)!=null&&Tree(history()).OfType<Button>().Count(b=>b.Tag is Chat&&b.ContextMenu!=null)==5,"pinned active and running sessions stay visible within the collapsed limit");
            Check(Tree(session(running.Chat)).OfType<System.Windows.Shapes.Path>().Any(p=>p.RenderTransform is RotateTransform),"running sessions display an animated loading ring");
            Click((Button)root.FindName("WorkspaceFilterButton"));var filterButton=(Button)root.FindName("WorkspaceFilterButton");
            filterButton.ContextMenu.IsOpen=false;
            filterButton.ContextMenu.Items.OfType<MenuItem>().Single(m=>Equals(m.Header,"仅运行中")).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));Tick();
            Check(Tree(history()).OfType<Button>().Count(b=>b.Tag is Chat&&b.ContextMenu!=null)==1&&session(running.Chat)!=null,"running filter keeps only background generation sessions");
            Click(filterButton);filterButton.ContextMenu.IsOpen=false;
            filterButton.ContextMenu.Items.OfType<MenuItem>().Single(m=>Equals(m.Header,"仅置顶")).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));Tick();
            Check(Tree(history()).OfType<Button>().Count(b=>b.Tag is Chat&&b.ContextMenu!=null)==1&&session(hidden)!=null,"pinned filter keeps only pinned sessions");
            var filterIcon=(System.Windows.Shapes.Path)filterButton.Content;
            Check(filterButton.Background.ToString()=="#FF242628"&&filterIcon.Stroke.ToString()=="#FF60A5FA","pinned filter shows the online mode accent");
            Click(filterButton);filterButton.ContextMenu.IsOpen=false;
            filterButton.ContextMenu.Items.OfType<MenuItem>().Single(m=>Equals(m.Header,"全部会话")).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));coordinator.Remove(running);render();

            Check(filterButton.Background==Brushes.Transparent&&filterIcon.Stroke.ToString()=="#FFA8B3BF","all sessions restores the neutral filter button");
            var sessionMenu=session(current).ContextMenu;sessionMenu.PlacementTarget=session(current);sessionMenu.IsOpen=true;Tick();
            var move=sessionMenu.Items.OfType<MenuItem>().Single(m=>Equals(m.Header,"移动到项目"));
            move.IsSubmenuOpen=true;Tick();
            var popup=move.Template.FindName("PART_Popup",move) as System.Windows.Controls.Primitives.Popup;
            var checkedTarget=move.Items.OfType<MenuItem>().Single(m=>m.IsChecked);
            var checkMark=checkedTarget.Template.FindName("check",checkedTarget) as System.Windows.Shapes.Path;
            Check(popup!=null&&popup.IsOpen&&checkedTarget.IsVisible&&checkMark!=null&&checkMark.IsVisible,"move submenu opens and marks the current workspace");
            sessionMenu.IsOpen=false;
            current.Attachments.Add(new ProjectAttachment {ProjectId=project.Id,RelativePath="notes.txt",Content="fixture"});
            current.Attachments.Add(new ProjectAttachment {LocalFileId="selected-file",RelativePath="local.txt",Content="local fixture"});
            checkedTarget.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));Tick();
            Check(current.Attachments.Count==2&&checkedTarget.IsChecked,"choosing the current workspace preserves pending attachments");
            move.Items.OfType<MenuItem>().Single(m=>Equals(m.Header,other.Name)).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));Tick();
            Check(current.ProjectId==other.Id&&workspace.Projects.Selected==other.Id&&session(current)!=null&&current.Attachments.Single().LocalFileId=="selected-file","moving a session clears old project files and retains general files");
            move=session(current).ContextMenu.Items.OfType<MenuItem>().Single(m=>Equals(m.Header,"移动到项目"));
            move.Items.OfType<MenuItem>().Single(m=>Equals(m.Header,"常规对话")).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));Tick();
            Check(current.ProjectId==null&&Tree(history()).OfType<Button>().Any(b=>System.Windows.Automation.AutomationProperties.GetName(b)=="工作区 · 常规对话"),"unassigned conversations appear under the general group");
            var plus=named("快捷添加");Click(plus);
            Check(plus.ContextMenu.Items.OfType<MenuItem>().Any(m=>Equals(m.Header,"添加文件…")),"general chats offer the file picker");
            plus.ContextMenu.IsOpen=false;
            Check(Tree(window).OfType<Button>().Single(b=>Equals(b.Content,"发送")).IsEnabled,"file-only draft enables Send");
            Snapshot(window,Path.Combine(dir,"general-file-draft.png"));
            Click(named("移除附件 · local.txt"));
            Check(!Tree(window).OfType<Button>().Single(b=>Equals(b.Content,"发送")).IsEnabled,"removing the only file disables Send again");
            hidden.Turns.Add(new Turn {User="find-me-in-workspace",Answer="search-result",Model="fixture"});render();Click(group(project));
            search.Text="search-result";Until(()=>Tree(history()).OfType<Button>().Any(b=>ReferenceEquals(b.Tag,hidden)&&b.ContextMenu!=null));
            Check(search.IsVisible&&!Tree(history()).OfType<Button>().Any(b=>ReferenceEquals(b.Tag,current)),"background search reveals matching sessions inside collapsed workspaces");
            Check(Tree(session(hidden)).OfType<TextBlock>().Any(text=>text.Text.Contains("search-result")),"search result shows the matching message excerpt");
            Click(session(hidden));
            Check(workspace.Current()==hidden&&Tree(window).OfType<Button>().Any(b=>Equals(b.Content,"返回最新消息")),"opening a search result jumps into the matching turn");
            Snapshot(window,Path.Combine(dir,"workflow-search.png"));
            search.Text="";workspace.Active=current.Id;render();

            current.ProjectId=project.Id;workspace.Projects.Selected=project.Id;render();
            Check(Tree(window).OfType<Button>().Any(b=>Equals(b.Content,"梳理项目结构")),"empty workspace chats offer starter draft prompts");
            Click(Tree(window).OfType<Button>().Single(b=>Equals(b.Content,"梳理项目结构")));
            Check(current.Draft=="梳理项目结构"&&current.Turns.Count==0,"starter prompts fill the composer without sending");
            Func<TextBox> workspaceComposer=()=>(TextBox)typeof(MainWindow).GetField("composer",BindingFlags.NonPublic|BindingFlags.Instance).GetValue(window);
            Click(named("上下文与更多"));var more=named("上下文与更多");
            var agents=more.ContextMenu.Items.OfType<MenuItem>().Single(m=>Equals(m.Header,"注入 AGENTS.md"));agents.IsChecked=false;agents.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Check(Object.Equals(current.Options["disable_project_agents"],true),"composer overflow toggles project instructions");more.ContextMenu.IsOpen=false;
            var permission=Tree(window).OfType<ComboBox>().Single(c=>System.Windows.Automation.AutomationProperties.GetName(c)=="工具权限");permission.SelectedIndex=0;
            Check(Convert.ToString(current.Options["permission"])=="ReadOnly","compact permission selector persists read-only policy");
            Snapshot(window,Path.Combine(dir,"workspace-tree.png"));
            Click((Button)root.FindName("ThemeButton"));Snapshot(window,Path.Combine(dir,"workspace-tree-dark.png"));
            window.Width=window.MinWidth;window.Height=window.MinHeight;Tick();
            Snapshot(window,Path.Combine(dir,"workspace-compact-dark.png"));
            current.Attachments.Add(new ProjectAttachment {ProjectId=project.Id,RelativePath=new string('a',120)+"/file.cs",Content="fixture"});render();
            var attachment=Tree(window).OfType<Button>().Single(b=>Equals(b.ToolTip,"移除工程文件"));
            Check(attachment.ActualWidth<=240&&workspaceComposer().IsVisible,"long attachment names remain constrained in compact composers");
            Snapshot(window,Path.Combine(dir,"workspace-attachment-compact.png"));Click(attachment);
            Check(current.Attachments.Count==0&&current.Draft=="梳理项目结构","attachment pills remove files while preserving the draft");
            root.ColumnDefinitions[0].Width=new GridLength(360);Tick();Snapshot(window,Path.Combine(dir,"workspace-wide-rail-compact.png"));
            foreach(var button in new[]{(Button)root.FindName("LocalButton"),(Button)root.FindName("OnlineButton"),(Button)root.FindName("GeminiButton"),named("上下文与更多"),Tree(window).OfType<Button>().First(b=>Equals(b.Content,"发送"))}) {
                var point=button.TranslatePoint(new Point(0,0),root);Check(point.X>=0&&point.X+button.ActualWidth<=root.ActualWidth+1&&point.Y+button.ActualHeight<=root.ActualHeight+1,"compact layout keeps "+Convert.ToString(button.Content)+" within the window");
            }
            Click((Button)root.FindName("SidebarToggle"));Check(root.ColumnDefinitions[0].ActualWidth==0&&workspaceComposer().IsVisible,"collapsing the sidebar releases reading and composer space");
            Click((Button)root.FindName("SidebarToggle"));Check(root.ColumnDefinitions[0].ActualWidth==360,"expanding the sidebar restores its user-selected width");
            Click((Button)root.FindName("SettingsButton"));var save=Tree(window).OfType<Button>().First(b=>Equals(b.Content,"保存并返回对话"));
            var savePoint=save.TranslatePoint(new Point(0,0),root);Check(savePoint.Y>=0&&savePoint.Y+save.ActualHeight<=root.ActualHeight,"settings save stays visible in compact windows");
            Snapshot(window,Path.Combine(dir,"settings-compact-dark.png"));
            Click((Button)root.FindName("ExtensionsButton"));
            var addServer=Tree(window).OfType<Expander>().Single(x=>x.Header is TextBlock&&((TextBlock)x.Header).Text=="添加 MCP 服务");
            addServer.IsExpanded=true;Tick();
            Click(Tree(addServer).OfType<Button>().Single(b=>Equals(b.Content,"添加服务")));
            var pageNotice=(TextBlock)root.FindName("PageNotice");
            Check(pageNotice.IsVisible&&pageNotice.Text.Length>0,"invalid MCP settings display the validation message on the extensions page");
            var server=new McpServerConfig {Name="before",Transport="http",Url="https://example.test/mcp",Enabled=true,ProtectedHeaders=Store.Encrypt("{\"X-Test\":\"fixture\"}")};
            workspace.McpServers.Add(server);render();
            var editor=Tree(window).OfType<Expander>().Single(x=>Equals(x.Header,"编辑"));editor.IsExpanded=true;Tick();
            Tree(editor).OfType<TextBox>().First(x=>x.Text=="before").Text="after";
            Click(Tree(editor).OfType<Button>().Single(b=>Equals(b.Content,"保存修改")));
            var savedServer=workspace.McpServers.Single();
            Check(savedServer.Id==server.Id&&savedServer.Name=="after"&&savedServer.Enabled&&savedServer.ProtectedHeaders==server.ProtectedHeaders,"in-place MCP edit retains ID, enabled state and same-address credentials");
            var plugin=workspace.Extensions.First(x=>x.Kind=="plugin");plugin.Enabled=true;render();
            Click(Tree(window).OfType<Button>().First(b=>Equals(b.Content,"编辑")));
            Tree(window).OfType<TextBox>().First(x=>x.Text==plugin.Name).Text="Renamed";
            Click(Tree(window).OfType<Button>().Single(b=>Equals(b.Content,"保存修改")));
            Check(workspace.Extensions.First(x=>x.Kind=="plugin").Name=="Renamed"&&workspace.Extensions.First(x=>x.Kind=="plugin").Enabled,"editing a plugin replaces its existing configuration and retains activation");
            var geminiBook=new ProjectBook();geminiBook.Items.Add(project);geminiBook.Items.Add(other);
            typeof(MainWindow).GetField("geminiProjects",BindingFlags.NonPublic|BindingFlags.Instance).SetValue(window,geminiBook);
            Click((Button)root.FindName("GeminiButton"));Tick();
            var geminiSide=(StackPanel)root.FindName("GeminiSidebar");
            Check(Tree(geminiSide).OfType<Button>().Count(b=>b.ToolTip is ToolTip)==2,"Gemini sidebar lists registered clickable workspaces with path cards");
            Click(Tree(geminiSide).OfType<Button>().Last(b=>b.ToolTip is ToolTip));
            Check(geminiBook.Selected==other.Id,"Gemini workspace rows switch the shared project");
            Snapshot(window,Path.Combine(dir,"gemini-workspaces-compact.png"));
            Click(Tree(window).OfType<Button>().Single(b=>Equals(b.Content,"工具审计")));
            Check(pageNotice.IsVisible&&pageNotice.Text.Contains("启动 Gemini 桥接"),"offline Gemini audit shows a visible notice");
            Click(Tree(window).OfType<Button>().Single(b=>Equals(b.Content,"最近改动")));
            Check(pageNotice.IsVisible&&pageNotice.Text.Contains("暂无 Gemini 文件改动"),"empty Gemini change history shows a visible notice");
        } finally {window.Close();}
    }

    static void UI(string dir) {
        var app=new Application();var spaces=new Dictionary<Space,Workspace>();foreach(Space mode in Enum.GetValues(typeof(Space)))spaces[mode]=Store.Fresh(mode);
        bool savedDark=false;
        var savedWorkspaces=new Dictionary<Space,string>();
        var w=new MainWindow(m=>spaces[m],state=>{spaces[state.Mode]=state;savedWorkspaces[state.Mode]=Store.Json().Serialize(state);},Space.Local,null,false,d=>savedDark=d);
        w.ShowInTaskbar=false;w.ShowActivated=false;w.Show();Tick();var grid=(Grid)w.Content;
        // Programmatically raised events and reflection calls in this fixture run outside the WPF message loop.
        var priorContext=SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(w.Dispatcher));
        Func<Chat,Button> historyButton=chat=>Tree((StackPanel)grid.FindName("History")).OfType<Button>().First(b=>ReferenceEquals(b.Tag,chat) && b.ContextMenu!=null);
        Action<Chat,string> historyAction=(chat,action)=>{historyButton(chat).ContextMenu.Items.OfType<MenuItem>().First(i=>Equals(i.Header,action)).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));Tick();};
        Func<TextBox> nameEditor=()=>Tree(w).OfType<TextBox>().First(t=>System.Windows.Automation.AutomationProperties.GetName(t)=="对话名称");
        Action<Key> renameKey=key=>{var editor=nameEditor();editor.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice,PresentationSource.FromVisual(editor),0,key){RoutedEvent=Keyboard.PreviewKeyDownEvent});Tick();};
        Check(((SolidColorBrush)grid.Resources["AppBg"]).Color.ToString()=="#FFF5F6F4","initial theme is light mode");
        Snapshot(w,Path.Combine(dir,"chat.png"));
        Click((Button)grid.FindName("ThemeButton"));
        Check(savedDark && ((SolidColorBrush)grid.Resources["AppBg"]).Color.ToString()=="#FF0F1419" && ((TextBlock)grid.FindName("ThemeButtonText")).Text=="浅色模式","dark mode toggles and updates resources");
        Snapshot(w,Path.Combine(dir,"chat-dark.png"));
        Click((Button)grid.FindName("SettingsButton"));
        Snapshot(w,Path.Combine(dir,"settings-dark.png"));
        var advanced=Tree(w).OfType<Expander>().Single(e=>System.Windows.Automation.AutomationProperties.GetName(e)=="高级推理参数");
        Check(!advanced.IsExpanded,"advanced inference settings are collapsed by default");
        advanced.IsExpanded=true;Tick();advanced.BringIntoView();Tick();
        Check(Tree(w).OfType<TextBox>().Single(t=>System.Windows.Automation.AutomationProperties.GetName(t)=="GPU 卸载层数（0–9999）").IsEnabled==LocalRuntime.SupportsGpuOffload,
            "GPU offload input reflects the selected build backend");
        Snapshot(w,Path.Combine(dir,"advanced-settings-dark.png"));advanced.IsExpanded=false;
        foreach(var size in new[]{16,32,64,128,256}) {
            Click(Tree(w).OfType<Button>().First(b=>Equals(b.Content,size+"k")));
            Check(Tree(w).OfType<TextBox>().First(t=>System.Windows.Automation.AutomationProperties.GetName(t)=="上下文上限").Text==(size*1024).ToString(),size+"k context preset selects the exact token limit");
        }
        Click(Tree(w).OfType<Button>().First(b=>Equals(b.Content,"8k")));
        Click((Button)grid.FindName("ThemeButton"));
        Check(!savedDark && ((SolidColorBrush)grid.Resources["AppBg"]).Color.ToString()=="#FFF5F6F4","toggling theme again restores light mode");
        Click(Tree(w).OfType<Button>().First(b=>Equals(b.Content,"← 返回对话")));
        Func<TextBox> composer=()=>Tree(w).OfType<TextBox>().First(t=>System.Windows.Automation.AutomationProperties.GetName(t)=="消息");
        composer().Text="local-only draft";Click((Button)grid.FindName("OnlineButton"));Check(composer().Text=="","mode switch clears local composer");
        var modeBody=(Grid)grid.FindName("Body");
        var modePill=(Border)grid.FindName("ModeIndicator");
        var modeSlide=(TranslateTransform)modePill.RenderTransform;
        if(VisualEffects.CurrentOptics!=OpticsLevel.Quiet && SystemParameters.ClientAreaAnimation)
            Check(modeBody.HasAnimatedProperties && modeSlide.HasAnimatedProperties,"switching between two chat workspaces animates both the page and mode indicator");
        Until(()=>modeBody.Opacity==1 && modeSlide.X==(double)modeSlide.GetAnimationBaseValue(TranslateTransform.XProperty));
        ApplicationCommands.Undo.Execute(null,composer());Check(composer().Text=="","online composer cannot undo into local draft");
        composer().Text="online-only draft";Click((Button)grid.FindName("LocalButton"));Check(composer().Text=="local-only draft","return restores local draft");
        Click((Button)grid.FindName("SettingsButton"));Snapshot(w,Path.Combine(dir,"settings.png"));
        string fixture=Path.Combine(dir,"测试 fixture.gguf");WriteGgufHeader(fixture,"llama");
        string projector=Path.Combine(dir,"projector.gguf");WriteGgufHeader(projector,"clip");
        File.WriteAllText(Path.Combine(dir,"broken.gguf"),"junk");
        var catalog=ModelCatalog.Scan(spaces[Space.Local].Profile,dir);
        Check(catalog.Any(x=>x.Path==fixture) && !catalog.Any(x=>x.Name=="broken"||x.Path==projector),"catalog includes text GGUF and excludes invalid files and CLIP projectors");
        var picker=Tree(w).OfType<ListBox>().First();
        picker.ItemsSource=catalog;
        picker.SelectedItem=catalog.First(x=>x.Path==fixture);Tick();
        Check(spaces[Space.Local].Profile.ModelPath==fixture,"model selection persists without pressing Save");
        var mdl=Tree(w).OfType<TextBox>().First(t=>System.Windows.Automation.AutomationProperties.GetName(t)=="GGUF 模型文件路径");
        var btn=Tree(w).OfType<Button>().First(b=>Equals(b.Content,"保存并返回对话"));
        mdl.Text="https://example.org/example.gguf";Click(btn);
        Check(spaces[Space.Local].Profile.ModelPath==fixture,"UI rejects a remote path and keeps the saved model");
        mdl.Text=fixture;Click(btn);
        Check(spaces[Space.Local].Profile.Model=="测试 fixture" && spaces[Space.Local].Profile.ModelPath==fixture,"GGUF settings save through UI");
        Click((Button)grid.FindName("SettingsButton"));
        advanced=Tree(w).OfType<Expander>().Single(e=>System.Windows.Automation.AutomationProperties.GetName(e)=="高级推理参数");advanced.IsExpanded=true;Tick();
        Func<string,TextBox> parameter=name=>Tree(w).OfType<TextBox>().Single(t=>System.Windows.Automation.AutomationProperties.GetName(t)==name);
        parameter("最大输出（64–32768 tokens）").Text="63";
        Click(Tree(w).OfType<Button>().First(b=>Equals(b.Content,"保存并返回对话")));
        Check(spaces[Space.Local].Profile.MaxTokens==4096 && Tree(w).OfType<Expander>().Any(),"invalid advanced values keep settings open and preserve saved profile");
        parameter("最大输出（64–32768 tokens）").Text="128";
        parameter("CPU 线程数（0 自动，最大 256）").Text="2";
        parameter("Temperature（0 使用默认 0.65）").Text="0.4";
        parameter("额外停止词").Text="END\nSTOP";
        advanced.BringIntoView();Tick();Snapshot(w,Path.Combine(dir,"advanced-settings.png"));
        Click(Tree(w).OfType<Button>().First(b=>Equals(b.Content,"保存并返回对话")));
        Check(spaces[Space.Local].Profile.MaxTokens==128 && spaces[Space.Local].Profile.Threads==2 && spaces[Space.Local].Profile.Temperature==0.4 &&
            spaces[Space.Local].Profile.Stop.SequenceEqual(new[]{"END","STOP"}),"advanced inference form validates and saves all changed fields");
        string localJbRoot=Path.Combine(dir,"local-jb-ui");
        string localAgent=Path.Combine(localJbRoot,"TestVendor","测试 fixture");Directory.CreateDirectory(localAgent);
        File.WriteAllText(Path.Combine(localAgent,"AGENT.md"),"LOCAL-UI-SYNTHETIC-INSTRUCTION",new UTF8Encoding(false));
        string previousAgentRoot=JailbreakAgents.RootOverride;
        string previousLocalDraft=spaces[Space.Local].Current().Draft;
        JailbreakAgents.RootOverride=localJbRoot;
        Click((Button)grid.FindName("SettingsButton"));
        var localPicker=Tree(w).OfType<ComboBox>().Single(c=>System.Windows.Automation.AutomationProperties.GetName(c)=="越狱型号");
        Check(localPicker.IsEnabled && localPicker.SelectedIndex==-1,"local model offers its variant and waits for a selection");
        localPicker.SelectedIndex=0;
        Click(Tree(w).OfType<Button>().First(b=>Equals(b.Content,"保存并返回对话")));
        Check(spaces[Space.Local].Profile.JailbreakProfile!=null && !spaces[Space.Local].Profile.Jailbreak,
            "saving local settings retains the selected variant independently of the switch");
        spaces[Space.Local].Profile.Jailbreak=true;spaces[Space.Local].Extensions[1].Enabled=true;
        composer().Text="";
        Action render=()=>{typeof(MainWindow).GetMethod("Render",BindingFlags.NonPublic|BindingFlags.Instance,null,Type.EmptyTypes,null).Invoke(w,null);Tick();};
        Func<TextBlock> contextMeter=()=>(TextBlock)typeof(MainWindow).GetField("meter",BindingFlags.NonPublic|BindingFlags.Instance).GetValue(w);
        Func<Border> contextFill=()=>(Border)typeof(MainWindow).GetField("contextBarFill",BindingFlags.NonPublic|BindingFlags.Instance).GetValue(w);
        render();
        Check(contextMeter().Text.StartsWith("上下文 ≈ 0 / ") && contextFill().Width==0,"empty local chat shows zero context and an empty gauge with jailbreak and skills enabled");
        Click((Button)grid.FindName("ThemeButton"));Snapshot(w,Path.Combine(dir,"empty-agent-dark.png"));
        composer().Text="test draft";
        Check(contextFill().Width==0,"typing defers context estimation");
        Until(()=>contextFill().Width>0);
        Check(!contextMeter().Text.StartsWith("上下文 ≈ 0 / ") && contextFill().Width>0,"draft context and gauge include automatically injected instructions");
        composer().Text="";Until(()=>contextFill().Width==0);
        Check(contextMeter().Text.StartsWith("上下文 ≈ 0 / ") && contextFill().Width==0,"clearing the last draft resets context and gauge to zero");
        spaces[Space.Local].Current().Turns.Add(new Turn {User="history",Answer="reply",Input=42,Output=2});render();
        Check(!contextMeter().Text.StartsWith("上下文 ≈ 0 / ") && contextMeter().Text.Contains("累计输入 42 / 输出 2"),"history context and completed usage remain visible without a draft");
        spaces[Space.Local].Current().Turns.Clear();spaces[Space.Local].Profile.Model="missing-instruction-model";
        composer().Text="retry";render();
        Check(contextMeter().Text.Contains("无法估算") && contextMeter().ToolTip.ToString().Contains("无法加载"),"instruction load failures show an actionable meter error without crashing the UI");
        spaces[Space.Local].Profile.Model="测试 fixture";spaces[Space.Local].Profile.Jailbreak=false;spaces[Space.Local].Extensions[1].Enabled=false;
        spaces[Space.Local].Current().Draft=previousLocalDraft;JailbreakAgents.RootOverride=previousAgentRoot;render();
        Click((Button)grid.FindName("ThemeButton"));
        Click((Button)grid.FindName("ExtensionsButton"));Snapshot(w,Path.Combine(dir,"extensions.png"));Click(Tree(w).OfType<Button>().First(b=>Equals(b.Content,"导入扩展")));
        Check(Tree(w).OfType<TextBlock>().Any(t=>t.Text=="扩展内容"),"extension import page opens");
        Click((Button)grid.FindName("NewButton"));Check(composer().Text=="" && spaces[Space.Local].Chats.Count==2,"new chat preserves previous draft");
        Click((Button)grid.FindName("GeminiButton"));
        Check(!Tree(w).OfType<TextBox>().Any(t=>System.Windows.Automation.AutomationProperties.GetName(t)=="消息"),"Gemini workspace does not display local chat");
        Snapshot(w,Path.Combine(dir,"gemini.png"));
        Click((Button)grid.FindName("OnlineButton"));
        Click((Button)grid.FindName("SettingsButton"));
        var modelName=Tree(w).OfType<TextBox>().First(t=>System.Windows.Automation.AutomationProperties.GetName(t)=="模型名称");
        modelName.Text="test-first-api";
        var password=Tree(w).OfType<PasswordBox>().First();
        password.Password="fixture-key";
        password.RaiseEvent(new KeyboardFocusChangedEventArgs(Keyboard.PrimaryDevice,0,password,modelName) {RoutedEvent=Keyboard.LostKeyboardFocusEvent});
        Check(spaces[Space.Online].Profile.Model=="test-first-api" && Store.Decrypt(spaces[Space.Online].Profile.ProtectedKey)=="fixture-key","completed API configuration autosaves encrypted credentials");

        var onlinePresets=spaces[Space.Online];string originalPreset=onlinePresets.ActivePresetId;
        Click(Tree(w).OfType<Button>().First(b=>Equals(b.Content,"复制")));
        Check(onlinePresets.Presets.Count==2 && onlinePresets.ActivePresetId!=originalPreset && Store.Decrypt(onlinePresets.Profile.ProtectedKey)=="fixture-key","copy preset creates an independent saved entry with the same bound encrypted key");
        string copiedPreset=onlinePresets.ActivePresetId;
        Func<string,TextBox> apiField=name=>Tree(w).OfType<TextBox>().Single(t=>System.Windows.Automation.AutomationProperties.GetName(t)==name);
        apiField("预设名称").Text="备用 Provider";apiField("API 基础地址").Text="https://backup.invalid/v1";
        apiField("模型名称").Text="backup-model";apiField("上下文容量（tokens）").Text="32000";
        Check(Tree(w).OfType<TextBlock>().Any(t=>t.Text.StartsWith("基础地址已变更") && t.Visibility==Visibility.Visible),"changing a copied endpoint shows credential invalidation guidance");
        var backupKey=Tree(w).OfType<PasswordBox>().First();backupKey.Password="backup-key";
        Tree(w).OfType<CheckBox>().Single(c=>System.Windows.Automation.AutomationProperties.GetName(c)=="发送 stream_options").IsChecked=false;
        Click(Tree(w).OfType<Button>().First(b=>Equals(b.Content,"保存并返回对话")));
        Check(onlinePresets.ActivePreset().Name=="备用 Provider" && onlinePresets.Profile.Limit==32000 && !onlinePresets.Profile.SendStreamOptions && Store.Decrypt(onlinePresets.Profile.ProtectedKey)=="backup-key","API form saves preset name, capacity, compatibility toggle and endpoint-bound key");
        composer().Text="estimate provider capacity";
        Until(()=>contextFill().Width>0);
        Check(contextMeter().Text.Contains("/ 32,000") && contextFill().Width>0,"online capacity gauge uses the selected preset context limit");
        var modelChip=Tree(w).OfType<Button>().First(b=>Equals(b.Content,"backup-model"));Click(modelChip);
        Check(modelChip.ContextMenu.IsOpen && modelChip.ContextMenu.Items.OfType<MenuItem>().Count()==3,"model chip opens saved preset choices and settings entry");
        var firstPresetItem=modelChip.ContextMenu.Items.OfType<MenuItem>().First();modelChip.ContextMenu.IsOpen=false;
        firstPresetItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));Tick();
        Check(onlinePresets.ActivePresetId==originalPreset && Store.Decrypt(onlinePresets.Profile.ProtectedKey)=="fixture-key","model chip switches providers without mixing credentials");
        Click((Button)grid.FindName("SettingsButton"));
        var presetPicker=Tree(w).OfType<ComboBox>().Single(c=>System.Windows.Automation.AutomationProperties.GetName(c)=="API 预设");
        presetPicker.SelectedValue=copiedPreset;Tick();
        Check(onlinePresets.Profile.Model=="backup-model" && Store.Decrypt(onlinePresets.Profile.ProtectedKey)=="backup-key","settings dropdown restores the selected saved provider");
        Snapshot(w,Path.Combine(dir,"api-presets.png"));
        w.Width=w.MinWidth;w.Height=w.MinHeight;Tick();Snapshot(w,Path.Combine(dir,"api-presets-compact.png"));w.Width=1140;w.Height=750;Tick();
        Click(Tree(w).OfType<Button>().First(b=>Equals(b.Content,"新建")));
        Check(onlinePresets.Presets.Count==3 && String.IsNullOrEmpty(onlinePresets.Profile.ProtectedKey) && String.IsNullOrEmpty(onlinePresets.Profile.Model),"new preset starts without another provider's model or credentials");
        Click(Tree(w).OfType<Button>().First(b=>Equals(b.Content,"删除")));
        Check(onlinePresets.Presets.Count==2 && onlinePresets.ActivePresetId==originalPreset,"deleting an empty preset selects a saved provider");
        Tree(w).OfType<ComboBox>().Single(c=>System.Windows.Automation.AutomationProperties.GetName(c)=="API 预设").SelectedValue=copiedPreset;Tick();
        Click(Tree(w).OfType<Button>().First(b=>Equals(b.Content,"删除")));
        Check(onlinePresets.Presets.Count==1 && !Tree(w).OfType<Button>().First(b=>Equals(b.Content,"删除")).IsEnabled,"last provider remains available and its delete action is disabled");

        string uiJbRoot=Path.Combine(dir,"jb-ui");
        string uiPreviousRoot=JailbreakAgents.RootOverride;
        Directory.CreateDirectory(Path.Combine(uiJbRoot,"TestVendor","demo-model-1"));
        File.WriteAllText(Path.Combine(uiJbRoot,"TestVendor","demo-model-1","AGENT.md"),"UI-AGENT",new UTF8Encoding(false));
        Directory.CreateDirectory(Path.Combine(uiJbRoot,"AltVendor","demo-model-2"));
        File.WriteAllText(Path.Combine(uiJbRoot,"AltVendor","demo-model-2","AGENT.md"),"UI-AGENT-ALT",new UTF8Encoding(false));
        JailbreakAgents.RootOverride=uiJbRoot;
        try {
            Click((Button)grid.FindName("SettingsButton"));
            Func<CheckBox> jbToggle=()=>Tree(w).OfType<CheckBox>().First(c=>System.Windows.Automation.AutomationProperties.GetName(c)=="越狱");
            Func<TextBox> mdlBox=()=>Tree(w).OfType<TextBox>().First(t=>System.Windows.Automation.AutomationProperties.GetName(t)=="模型名称");
            Func<ComboBox> jbPicker=()=>Tree(w).OfType<ComboBox>().Single(c=>System.Windows.Automation.AutomationProperties.GetName(c)=="越狱型号");
            Check(!jbPicker().IsEnabled && !jbToggle().IsEnabled,"a model without compatible family disables both controls");
            mdlBox().Text="vendor/demo-model-9";Tick();
            Check(jbPicker().IsEnabled && jbPicker().Items.Count==2 && jbPicker().SelectedIndex==-1 && !jbToggle().IsEnabled,
                "same-family variants appear without auto-selecting or enabling");
            Check(Tree(w).OfType<TextBlock>().Any(t=>t.Text=="错误选择可能导致越狱效果不佳"),"the selector includes the requested warning");
            jbPicker().SelectedIndex=1;Tick();
            string chosen=(string)jbPicker().SelectedValue;
            Check(jbToggle().IsEnabled && jbToggle().IsChecked==false,"a manual selection makes the switch available");
            jbToggle().IsChecked=true;jbToggle().RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));Tick();
            jbToggle().BringIntoView();Tick();Snapshot(w,Path.Combine(dir,"jailbreak-choice.png"));
            w.Width=w.MinWidth;w.Height=w.MinHeight;Tick();jbToggle().BringIntoView();Tick();
            Snapshot(w,Path.Combine(dir,"jailbreak-choice-compact.png"));w.Width=1140;w.Height=750;Tick();
            Click(Tree(w).OfType<Button>().First(b=>Equals(b.Content,"保存并返回对话")));
            Check(spaces[Space.Online].Profile.Jailbreak && spaces[Space.Online].Profile.JailbreakProfile==chosen,
                "saving the online form persists the switch and selected variant");
            Store.Save(Store.Json().Deserialize<Workspace>(savedWorkspaces[Space.Online]));
            var saved=Store.Load(Space.Online);
            Check(saved.Profile.Jailbreak && saved.Profile.JailbreakProfile==chosen,"reloading the saved workspace restores the choice");
            var configured=saved.ActivePresetId;
            var independent=new ProviderPreset {Name="independent",Model="demo-model-1"};
            saved.Presets.Add(independent);saved.SelectPreset(independent.Id);
            Check(!saved.Profile.Jailbreak && saved.Profile.JailbreakProfile==null,"same-family API presets keep independent selections");
            saved.SelectPreset(configured);
            Check(saved.Profile.Jailbreak && saved.Profile.JailbreakProfile==chosen,"returning to a configured preset restores its switch and choice");
            Click((Button)grid.FindName("SettingsButton"));
            Check(jbToggle().IsChecked==true && Equals(jbPicker().SelectedValue,chosen),"reopening settings retains the explicit choice");
            mdlBox().Text="demo-model-3";Tick();
            Check(jbToggle().IsChecked==true && Equals(jbPicker().SelectedValue,chosen),"editing a version in the same family keeps the manual choice");
            mdlBox().Text="no-agent-model";Tick();
            Check(!jbPicker().IsEnabled && !jbToggle().IsEnabled && jbToggle().IsChecked==false,"switching family clears the manual choice");
            mdlBox().Text="demo-model-3";Tick();
            Check(jbPicker().SelectedIndex==-1 && !jbToggle().IsEnabled,"returning to the former family waits for a new manual selection");
        } finally {
            JailbreakAgents.RootOverride=uiPreviousRoot;
        }
        spaces[Space.Online].Profile.Model="test-first-api";spaces[Space.Online].Profile.Jailbreak=false;

        Click((Button)grid.FindName("LocalButton"));
        Check(spaces[Space.Local].Profile.ModelPath==fixture && composer().Text=="","return from Gemini restores the selected local model");
        Click((Button)grid.FindName("OnlineButton"));
        Check(Tree(w).OfType<Button>().Any(b=>Equals(b.Content,"test-first-api")),"saved API model automatically restores when reopening its mode");
        // Hold a request open while exercising the actual desktop interactions.
        var onlineWorkspace=spaces[Space.Online];
        var sourceChat=onlineWorkspace.Current();
        sourceChat.Turns.Clear();sourceChat.Draft="first request";
        onlineWorkspace.SendWithShiftEnter=false;render();
        var enter=typeof(MainWindow).GetMethod("HandleComposerEnter",BindingFlags.NonPublic|BindingFlags.Instance);
        Check(!onlineWorkspace.SendWithShiftEnter,"Enter sends by default for existing workspaces");
        composer().CaretIndex=composer().Text.Length;
        enter.Invoke(w,new object[]{ModifierKeys.Shift});
        Check(composer().Text.EndsWith(Environment.NewLine),"default Shift+Enter inserts a newline");
        composer().Text="first request";
        var gate=new GateRecorder();typeof(Engine).GetField("client",BindingFlags.NonPublic|BindingFlags.Static).SetValue(null,new HttpClient(gate));
        enter.Invoke(w,new object[]{ModifierKeys.None});
        Check(composer().Text=="" && !composer().IsReadOnly,"sending immediately clears the composer and leaves it editable");
        Check(sourceChat.Title()=="first request" && sourceChat.Pending!=null,"pending message keeps a stable chat title and recovery data");
        Until(()=>gate.Body!=null);
        composer().Text="next draft";
        historyAction(sourceChat,"置顶");historyAction(sourceChat,"重命名");nameEditor().Text="生成中的对话";renameKey(Key.Enter);
        Check(sourceChat.Pinned && sourceChat.Title()=="生成中的对话","pinning and renaming remain available during generation");
        var interrupted=Store.Json().Deserialize<Workspace>(Store.Json().Serialize(onlineWorkspace));
        typeof(Store).GetMethod("RecoverPending",BindingFlags.NonPublic|BindingFlags.Static).Invoke(null,new object[]{interrupted});
        Check(interrupted.Current().Draft.StartsWith("first request") && interrupted.Current().Draft.EndsWith("next draft") && interrupted.Current().Pending==null,"reopening after interruption recovers the sent message without losing the new draft");
        Check(new[]{"SettingsButton","ExtensionsButton","History","NewButton","LocalButton","OnlineButton"}.All(n=>((FrameworkElement)grid.FindName(n)).IsEnabled),"generation does not disable page navigation or history");
        Click((Button)grid.FindName("SettingsButton"));
        var gesture=Tree(w).OfType<ComboBox>().First(c=>System.Windows.Automation.AutomationProperties.GetName(c)=="发送快捷键");
        gesture.SelectedIndex=1;Tick();
        Check(onlineWorkspace.SendWithShiftEnter && Store.Json().Deserialize<Workspace>(Store.Json().Serialize(onlineWorkspace)).SendWithShiftEnter,"Shift+Enter send preference persists in workspace data");
        Tree(w).OfType<TextBox>().First(t=>System.Windows.Automation.AutomationProperties.GetName(t)=="模型名称").Text="changed-during-generation";
        Click(Tree(w).OfType<Button>().First(b=>Equals(b.Content,"保存并返回对话")));
        Check(onlineWorkspace.Profile.Model=="changed-during-generation" && composer().Text=="next draft","settings remain usable while the original request is pending");
        Click((Button)grid.FindName("NewButton"));var otherChat=onlineWorkspace.Current();
        composer().Text="other chat draft";
        Click((Button)grid.FindName("LocalButton"));Click((Button)grid.FindName("OnlineButton"));
        Check(onlineWorkspace.Current()==otherChat && composer().Text=="other chat draft","mode switching during generation preserves the active chat and draft");
        gate.Complete();
        Until(()=>sourceChat.Pending==null);
        Check(sourceChat.Turns.Count==1 && sourceChat.Turns[0].Model=="test-first-api" && gate.Body.Contains("test-first-api"),"request keeps its original model when settings change during generation");
        Check(sourceChat.Pending==null,"completed requests clear pending recovery state");
        Check(otherChat.Turns.Count==0 && composer().Text=="other chat draft" && sourceChat.Draft=="next draft","completion saves to the originating chat without clearing either new draft");
        onlineWorkspace.Active=sourceChat.Id;render();
        composer().Text="line";composer().CaretIndex=4;enter.Invoke(w,new object[]{ModifierKeys.None});
        Check(composer().Text=="line"+Environment.NewLine,"Enter inserts a newline when Shift+Enter sends");
        composer().Text="cancel request";
        var cancelGate=new GateRecorder();typeof(Engine).GetField("client",BindingFlags.NonPublic|BindingFlags.Static).SetValue(null,new HttpClient(cancelGate));
        enter.Invoke(w,new object[]{ModifierKeys.Shift});Until(()=>cancelGate.Body!=null);
        Check(composer().Text=="","configured Shift+Enter sends and clears the composer");
        composer().Text="draft while waiting";
        Click(Tree(w).OfType<Button>().First(b=>Equals(b.Content,"停止生成")));
        Until(()=>sourceChat.Pending==null);
        Check(composer().Text=="draft while waiting" && Tree(w).OfType<Button>().Any(b=>Equals(b.Content,"重试")),"cancellation keeps a separate retry entry and preserves the new draft");
        Snapshot(w,Path.Combine(dir,"workflow-retry.png"));
        var retryGate=new GateRecorder();typeof(Engine).GetField("client",BindingFlags.NonPublic|BindingFlags.Static).SetValue(null,new HttpClient(retryGate));
        Click(Tree(w).OfType<Button>().First(b=>Equals(b.Content,"重试")));Until(()=>retryGate.Body!=null);
        Check(retryGate.Body.Contains("cancel request")&&!retryGate.Body.Contains("draft while waiting")&&composer().Text=="draft while waiting",
            "retry dispatches the original input without touching or sending the new draft");
        retryGate.Complete();Until(()=>sourceChat.Pending==null);
        Check(sourceChat.Turns.Last().User=="cancel request"&&!Tree(w).OfType<Button>().Any(b=>Equals(b.Content,"换模型重试")),
            "successful retry clears its card and commits the original message once");
        var thoughtGate=new GateRecorder();typeof(Engine).GetField("client",BindingFlags.NonPublic|BindingFlags.Static).SetValue(null,new HttpClient(thoughtGate));
        composer().Text="thought request";enter.Invoke(w,new object[]{ModifierKeys.Shift});Until(()=>thoughtGate.Body!=null);
        var thoughtStream=new GatedStream(Frame(new {choices=new[]{new {delta=new {reasoning_content="检查条件并计算。"}}}}),Frame(new {choices=new[]{new {delta=new {content="完成。"}}}})+"data: [DONE]\n\n");
        thoughtGate.Response.SetResult(new HttpResponseMessage(HttpStatusCode.OK) {Content=new StreamContent(thoughtStream)});
        Until(()=>Tree(w).OfType<Expander>().Any(e=>System.Windows.Automation.AutomationProperties.GetName(e)=="思考过程" && e.Visibility==Visibility.Visible));
        Check(sourceChat.Pending!=null,"reasoning section appears while the response body is still streaming");
        Click((Button)grid.FindName("SettingsButton"));Click(Tree(w).OfType<Button>().First(b=>Equals(b.Content,"← 返回对话")));
        Check(Tree(w).OfType<Expander>().Any(e=>System.Windows.Automation.AutomationProperties.GetName(e)=="思考过程" && e.Visibility==Visibility.Visible),"pending reasoning survives navigating away and returning during generation");
        thoughtStream.Finish.SetResult(true);
        Until(()=>sourceChat.Pending==null);
        var thoughtExpander=Tree(w).OfType<Expander>().Single(e=>System.Windows.Automation.AutomationProperties.GetName(e)=="思考过程" && e.Visibility==Visibility.Visible);
        Check(!thoughtExpander.IsExpanded && sourceChat.Turns.Last().Reasoning=="检查条件并计算。","reasoning survives Engine.Send and renders as a collapsed thought section");
        thoughtExpander.IsExpanded=true;Tick();
        Check(Tree(thoughtExpander).OfType<TextBox>().Any(t=>t.Text=="检查条件并计算。" && t.IsReadOnly),"thought section expands into selectable read-only reasoning text");
        Snapshot(w,Path.Combine(dir,"online-reasoning.png"));
        Click((Button)grid.FindName("ThemeButton"));
        Tree(w).OfType<Expander>().Single(e=>System.Windows.Automation.AutomationProperties.GetName(e)=="思考过程" && e.Visibility==Visibility.Visible).IsExpanded=true;Tick();
        Snapshot(w,Path.Combine(dir,"online-reasoning-dark.png"));Click((Button)grid.FindName("ThemeButton"));
        w.Width=w.MinWidth;w.Height=w.MinHeight;Tick();Snapshot(w,Path.Combine(dir,"online-reasoning-compact.png"));w.Width=1140;w.Height=750;Tick();
        sourceChat.Turns.Clear();
        sourceChat.Turns.Add(new Turn {User="one",Answer="reply one\n\nanother sentence",Model="model-a",Input=10,Output=2});
        sourceChat.Turns.Add(new Turn {User="two",Answer="reply two",Model="model-a",Input=20,Output=3});
        sourceChat.Turns.Add(new Turn {User="three",Answer="reply three",Model="model-b",Input=30,Output=4});
        sourceChat.Turns.Add(new Turn {User="four",Answer="reply four",Model="model-b",Input=40,Output=5});
        sourceChat.Draft="";render();
        var reply=Tree(w).OfType<RichTextBox>().First(t=>System.Windows.Automation.AutomationProperties.GetName(t)=="回复正文");
        var paragraphs=reply.Document.Blocks.OfType<System.Windows.Documents.Paragraph>().ToArray();
        var start=((System.Windows.Documents.Run)paragraphs.First().Inlines.FirstInline).ContentStart.GetPositionAtOffset(6);
        var end=((System.Windows.Documents.Run)paragraphs.Last().Inlines.FirstInline).ContentStart.GetPositionAtOffset(7);
        reply.Selection.Select(start,end);
        Check(reply.IsReadOnly&&reply.Selection.Text.StartsWith("one",StringComparison.Ordinal)&&reply.Selection.Text.EndsWith("another",StringComparison.Ordinal)
            &&ApplicationCommands.Copy.CanExecute(null,reply),"a reply supports selecting and copying part of its text across paragraphs");
        Check(reply.ContextMenu.Items.OfType<MenuItem>().Any(item=>Equals(item.Header,"从此轮分叉为新对话")),"reply copy menu also retains history actions");
        var composerBorder=VisualTreeHelper.GetParent(composer()) as FrameworkElement;
        while(composerBorder!=null&&!Tree(composerBorder).OfType<Button>().Any(b=>Equals(b.Content,"发送")))
            composerBorder=VisualTreeHelper.GetParent(composerBorder) as FrameworkElement;
        Check(composerBorder!=null&&!Tree(composerBorder).OfType<Button>().Any(b=>Equals(b.Content,"项目管理")||Equals(b.Content,"审计"))&&
            Tree(w).OfType<Button>().Any(b=>Equals(b.Content,"项目管理"))&&Tree(w).OfType<Button>().Any(b=>Equals(b.Content,"审计")),"project management and audit are available outside the composer");
        Check(Tree(w).OfType<StackPanel>().Count(p=>p.Visibility==Visibility.Visible && p.Children.OfType<Border>().Any(b=>b.Child is TextBlock && new[]{"model-a","model-b"}.Contains(((TextBlock)b.Child).Text)))==2,"reply metadata appears only for the first reply and after a model change");
        Check(contextMeter().Text.Contains("累计输入 100 / 输出 14"),"hiding per-reply metadata preserves cumulative token usage");
        Snapshot(w,Path.Combine(dir,"reply-metadata.png"));
        Snapshot(w,Path.Combine(dir,"chat-interactions.png"));
        Click((Button)grid.FindName("SettingsButton"));
        Check(Tree(w).OfType<ComboBox>().First(c=>System.Windows.Automation.AutomationProperties.GetName(c)=="发送快捷键").SelectedIndex==1,"reopening settings restores the selected send shortcut");
        Tree(w).OfType<ComboBox>().First(c=>System.Windows.Automation.AutomationProperties.GetName(c)=="发送快捷键").BringIntoView();Tick();
        Snapshot(w,Path.Combine(dir,"send-shortcut-settings.png"));
        Click(Tree(w).OfType<Button>().First(b=>Equals(b.Content,"← 返回对话")));
        var originalOrder=onlineWorkspace.Chats.ToList();
        if(sourceChat.Pinned)historyAction(sourceChat,"取消置顶");
        string selectedId=onlineWorkspace.Active;
        historyAction(sourceChat,"置顶");
        var history=(StackPanel)grid.FindName("History");
        Check(Tree(history.Children[0]).OfType<Button>().Any(b=>ReferenceEquals(b.Tag,sourceChat)) && onlineWorkspace.Active==selectedId,"pinned chats sort first without changing the selected conversation");
        historyAction(sourceChat,"取消置顶");
        Check(Tree(history.Children[0]).OfType<Button>().Any(b=>ReferenceEquals(b.Tag,originalOrder[0])) && !sourceChat.Pinned,"unpinning restores the original conversation order");
        var more=Tree(history).OfType<Button>().First(b=>ReferenceEquals(b.Tag,sourceChat) && b.ContextMenu==null);
        Click(more);Check(historyButton(sourceChat).ContextMenu.IsOpen,"more button opens the chat actions menu");historyButton(sourceChat).ContextMenu.IsOpen=false;
        historyAction(sourceChat,"重命名");nameEditor().Text="新的中文对话名称";renameKey(Key.Enter);
        Check(sourceChat.Title()=="新的中文对话名称" && ((TextBlock)grid.FindName("PageTitle")).Text=="新的中文对话名称","Enter saves the renamed chat and updates the page title");
        composer().Text="draft after rename";
        Check(sourceChat.Title()=="新的中文对话名称","editing a draft does not overwrite a custom chat name");
        historyAction(sourceChat,"重命名");nameEditor().Text="should be canceled";renameKey(Key.Escape);
        Check(sourceChat.Title()=="新的中文对话名称" && !Tree(w).OfType<TextBox>().Any(t=>System.Windows.Automation.AutomationProperties.GetName(t)=="对话名称"),"Escape cancels renaming without changing the saved name");
        historyAction(sourceChat,"置顶");
        var stored=Store.Json().Deserialize<Workspace>(savedWorkspaces[Space.Online]).Chats.First(c=>c.Id==sourceChat.Id);
        Check(stored.Pinned && stored.Title()=="新的中文对话名称","pin and custom title are immediately saved in workspace data");
        Check(!Engine.Messages(onlineWorkspace,sourceChat,"test").Any(m=>m.content.Contains("新的中文对话名称")),"custom chat names are not injected into model prompts");
        Snapshot(w,Path.Combine(dir,"pinned-renamed-chat.png"));
        historyAction(sourceChat,"重命名");nameEditor().Text="";Click(Tree(w).OfType<Button>().First(b=>System.Windows.Automation.AutomationProperties.GetName(b)=="保存对话名称"));
        Check(sourceChat.CustomTitle==null && sourceChat.Title()=="one","clearing the name restores the first message's automatic title");
        Click((Button)grid.FindName("LocalButton"));
        var namedEmpty=spaces[Space.Local].Current();
        Check(namedEmpty.CustomTitle==null && !namedEmpty.Pinned,"local conversation metadata remains isolated from online mode");
        historyAction(namedEmpty,"置顶");historyAction(namedEmpty,"重命名");nameEditor().Text="本地置顶对话";renameKey(Key.Enter);
        Click((Button)grid.FindName("NewButton"));
        Check(spaces[Space.Local].Current()!=namedEmpty && namedEmpty.Title()=="本地置顶对话" && namedEmpty.Pinned,"new chat preserves an empty conversation that was renamed or pinned");
        Click((Button)grid.FindName("OnlineButton"));
        Check(sourceChat.Pinned && sourceChat.Title()=="one","switching modes preserves each conversation's pin and title");
        var search=(TextBox)grid.FindName("HistorySearch");search.Text="reply three";
        Until(()=>Tree((DependencyObject)grid.FindName("History")).OfType<Button>().Any(b=>b.Tag==sourceChat));
        Check(Tree((DependencyObject)grid.FindName("History")).OfType<Button>().Any(b=>b.Tag==sourceChat)&&
            !Tree((DependencyObject)grid.FindName("History")).OfType<Button>().Any(b=>b.Tag==otherChat),"sidebar search filters by historical answer");
        search.Text="";
        typeof(MainWindow).GetMethod("Fork",BindingFlags.NonPublic|BindingFlags.Instance).Invoke(w,new object[]{sourceChat,sourceChat.Turns[1],false,null});
        var branch=onlineWorkspace.Current();
        Check(branch!=sourceChat&&branch.Turns.Count==2&&sourceChat.Turns.Count==4&&branch.Turns[0]!=sourceChat.Turns[0],"fork copies history through the chosen turn and keeps the source intact");
        onlineWorkspace.Active=sourceChat.Id;render();
        var inspector=new InspectorWindow(new Turn {Model="fixture",ToolSteps=new List<ToolStep>{new ToolStep{Name="file_read",DurationMs=18}},
            Metrics=new TurnMetrics{TotalMs=640,TtftMs=120,GenMs=480}},true){Owner=w};
        inspector.Show();Tick();Snapshot(inspector,Path.Combine(dir,"trace-inspector.png"));inspector.Close();
        Click(Tree(w).OfType<Button>().First(b=>Equals(b.Content,"项目管理")));
        Check(Tree(w).OfType<TextBox>().Any(t=>System.Windows.Automation.AutomationProperties.GetName(t)=="项目目录路径"),"API chat links to project manager");
        TestContextReview(w,onlineWorkspace,sourceChat,dir);
        w.Width=w.MinWidth;w.Height=w.MinHeight;Tick();Snapshot(w,Path.Combine(dir,"compact.png"));WorkspaceUI(dir);DiskUI(dir);w.Close();app.Shutdown();
        SynchronizationContext.SetSynchronizationContext(priorContext);
    }
    [STAThread] public static int Main(string[] args) {
        try {
            if(args[0]=="persistence-child") {PersistenceChild(args[1]);return 0;}
            if(args[0]=="mcp-fixture") {McpFixture();return 0;}
            if(args[0]=="gemini-tunnel-child") {Console.ReadLine();return 0;}
            if(args[0]=="job-child") {Thread.Sleep(30000);return 0;}
            if(args[0]=="job-parent") {
                using(var child=Process.Start(JobFixtureInfo("job-child"))) {
                    try {ProcessGuard.Attach(child);}
                    catch {child.Kill();throw;}
                    Console.WriteLine(child.Id);
                    Console.Out.Flush();
                    Thread.Sleep(30000);
                }
                return 0;
            }
            // All verification is isolated from the user's actual instruction files.
            JailbreakAgents.RootOverride=Path.Combine(Path.GetTempPath(),"L1nyux-empty-agents-"+Guid.NewGuid().ToString("N"));
            typeof(Store).GetField("RootOverride",BindingFlags.NonPublic|BindingFlags.Static).SetValue(null,
                Path.Combine(Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location),"isolated-store"));
            if(args[0]=="workspace-ui") {var app=new Application();WorkspaceUI(args[1]);app.Shutdown();return 0;}
            if(args[0]=="comfy") {ComfyChecks(args[1]);return 0;}
            if(args[0]=="comfy-tasks") {ComfyTaskChecks(args[1],args[2],args[3],Boolean.Parse(args[4]));return 0;}
            if(args[0]=="connection-diagnostics") {ConnectionDiagnosticChecks(args[1],args[2],args[3]);return 0;}
            if(args[0]=="comfy-diagnostics-live") {LiveComfyDiagnosticChecks(args[1]);return 0;}
            if(args[0]=="comfy-task-reopen") {ComfyTaskReopen(args[1],args[2],args[3],args[4],args[5]);return 0;}
            if(args[0]=="features-ui") {var app=new Application();FeaturesUI(args[1]);app.Shutdown();return 0;}
            if(args[0]=="gemini-unpack") {
                if(args.Length>2)CheckPackagedAssembly(args[2]);
                GeminiLongUnpack(args[1]);return 0;
            }
            if(args[0]=="release-inference") {ReleaseInference(args[1],args[2],args[3],args[4],Boolean.Parse(args[5]));return 0;}
            if(args[0]=="ollama-isolation") {OllamaIsolation(args[1],args[2],args[3]);return 0;}
            if(args[0]=="gemini-file-recovery") {GeminiFileRecovery(args[1],args[2]);return 0;}
            if(args[0]=="streaming") {
                StreamingCases();
                var app=new Application{ShutdownMode=ShutdownMode.OnExplicitShutdown};
                StreamingRetryUi(args[1],false);StreamingRetryUi(args[1],true);app.Shutdown();return 0;
            }
            if(args[0]=="eval") {Eval(args[1],args[2],args[3],args[4],args[5]);return 0;}
            if(args[0]=="gemini") {
                var cfg=new GeminiConfig {
                    Project=args[1],Origin="https://harness-test.example.test",
                    StateId=Guid.NewGuid().ToString("N"),ProtectedPin=Store.Encrypt(new string('p',36)),
                    ProtectedSecret=Store.Encrypt(new string('s',64))
                };
                using(var runtime=new GeminiRuntime())
                using(var cancel=new CancellationTokenSource(TimeSpan.FromSeconds(45)))
                using(var http=new HttpClient(new HttpClientHandler {UseProxy=false})) {
                    runtime.Start(cfg,cancel.Token).GetAwaiter().GetResult();
                    Check(runtime.Running,"bundled LSM profile starts over loopback");
                    Check(runtime.LivePort==GeminiRuntime.Port,"Gemini prefers port 8766 when available");
                    string baseUrl="http://127.0.0.1:"+runtime.LivePort;
                    string info=http.GetStringAsync(baseUrl+"/.well-known/oauth-protected-resource/mcp").GetAwaiter().GetResult();
                    Check(info.Contains(cfg.Origin+"/mcp"),"embedded MCP OAuth metadata uses the public URL");
                    var response=http.PostAsync(baseUrl+"/mcp",new StringContent("{\"jsonrpc\":\"2.0\",\"method\":\"tools/list\",\"id\":1}",Encoding.UTF8,"application/json")).GetAwaiter().GetResult();
                    Check(response.StatusCode==HttpStatusCode.Unauthorized,"packaged MCP endpoint rejects unauthorized tool discovery");
                }
                using(var http=new HttpClient(new HttpClientHandler {UseProxy=false})) {
                    Reject(()=>http.GetAsync("http://127.0.0.1:"+GeminiRuntime.Port+"/healthz").GetAwaiter().GetResult(),"stopping sharing closes loopback server");
                }
                var blocker=new TcpListener(IPAddress.Loopback,GeminiRuntime.Port);
                blocker.ExclusiveAddressUse=true;
                blocker.Start();
                try {
                    using(var runtime=new GeminiRuntime())
                    using(var cancel=new CancellationTokenSource(TimeSpan.FromSeconds(45)))
                    using(var http=new HttpClient(new HttpClientHandler {UseProxy=false})) {
                        try {
                            runtime.Start(cfg,cancel.Token).GetAwaiter().GetResult();
                            throw new Exception("fixed mode accepted an occupied port");
                        } catch(InvalidOperationException e) {
                            Check(e.Message.Contains("8766") && e.Message.Contains("占用") && runtime.LivePort==0,"fixed Gemini mode explains a port conflict");
                        }
                        cfg.QuickTunnel=true;
                        runtime.Start(cfg,cancel.Token).GetAwaiter().GetResult();
                        Check(runtime.Running && runtime.LivePort>0 && runtime.LivePort!=GeminiRuntime.Port,"quick Gemini mode starts LSM on a free loopback port");
                        var health=http.GetStringAsync("http://127.0.0.1:"+runtime.LivePort+"/healthz").GetAwaiter().GetResult();
                        Check(health.Contains("instance"),"Gemini's reported dynamic port serves its health endpoint");
                    }
                } finally {blocker.Stop();}
                GeminiQuickWithTunnelChild(cfg);
                GeminiExitUI(cfg);
            } else if(args[0]=="native-tools") {
                NativeToolCheck(args[1]);
            } else if(args[0]=="phase-three-ui") {
                var app=new Application();PhaseThreeUI(args[1]);app.Shutdown();
            } else if(args[0]=="real") {
                var space=Store.Fresh(Space.Local);space.Profile.ModelPath=args[1];space.Profile.Model="GGUF fixture";space.Profile.Limit=1024;
                space.Profile.MaxTokens=64;
                using(var cts=new CancellationTokenSource(TimeSpan.FromMinutes(5))) {
                    var turn=Engine.Send(space,space.Current(),"Reply with just the word OK.",s=>{},cts.Token).GetAwaiter().GetResult();
                    Check(turn.Answer.Trim().StartsWith("OK",StringComparison.OrdinalIgnoreCase) && !turn.Estimated && turn.Input>0 && turn.Output>0,"real bundled GGUF inference and exact token counts");
                    Console.WriteLine("model="+turn.Model+" input="+turn.Input+" output="+turn.Output+" reply="+turn.Answer.Substring(0,Math.Min(100,turn.Answer.Length)));
                    space.Current().Turns.Add(turn);
                    var second=Engine.Send(space,space.Current(),"Reply with just the word YES.",s=>{},cts.Token).GetAwaiter().GetResult();
                    Check(second.Answer.Trim().StartsWith("YES",StringComparison.OrdinalIgnoreCase) && second.Input>turn.Input,"second turn uses conversation history");
                    Check(turn.Metrics.KvReusedTokens==0 && second.Metrics.KvReusedTokens>0 && second.Metrics.KvReusedTokens<second.Input &&
                        second.Metrics.TokensPerSec>0 && second.Metrics.TotalMs>=second.Metrics.PromptMs,"second turn reuses KV prefix and reports native timing metrics");
                    Console.WriteLine("second kv_reused="+second.Metrics.KvReusedTokens+" prompt_ms="+second.Metrics.PromptMs+" tok_per_sec="+second.Metrics.TokensPerSec);
                    var workerField=typeof(LocalRuntime).GetField("worker",BindingFlags.NonPublic|BindingFlags.Static);
                    var workerBefore=(Process)workerField.GetValue(null);
                    int workerId=workerBefore.Id;
                    space.Profile.Limit=256;
                    try {
                        Engine.Send(space,space.Current(),String.Concat(Enumerable.Repeat("hello ",512)),s=>{},cts.Token).GetAwaiter().GetResult();
                        throw new Exception("oversized request was allowed");
                    } catch(InvalidOperationException e) {
                        Check(e.Message.Contains("256") && e.Message.Contains("模型实测"),"exact tokenizer enforces configured context limit");
                    }
                    var workerAfter=(Process)workerField.GetValue(null);
                    Check(workerAfter!=null && !workerAfter.HasExited && workerAfter.Id==workerId,"context error leaves the loaded native worker alive");
                    space.Profile.Limit=1024;
                    var recovered=Engine.Send(space,space.Current(),"Reply with just the word OK.",s=>{},cts.Token).GetAwaiter().GetResult();
                    Check(recovered.Answer.Length>0 && recovered.Input>0 && ((Process)workerField.GetValue(null)).Id==workerId,
                        "the same worker serves a successful request after the context error");
                    space.Profile.Threads=1;space.Profile.EnableThinking=true;
                    var r=new StringBuilder();var c=new StringBuilder();
                    var thought=LocalRuntime.Send(space.Profile,"thinking",new[]{new Message {role="user",content="Think carefully in your thought channel before answering: Find the smallest positive integer n such that n modulo 7 is 3, n modulo 11 is 5, and n modulo 13 is 7. Verify your result."}},
                        delta=>c.Append(delta),delta=>r.Append(delta),cts.Token).GetAwaiter().GetResult();
                    Check(thought.Answer==c.ToString() && thought.Reasoning==r.ToString() && thought.Output<=64 && thought.Metrics.TotalMs>0,
                        "real thinking-enabled stream returns separate content/reasoning deltas within output budget");
                    Check(((Process)workerField.GetValue(null)).Id==workerId,"thread and thinking changes reuse the same model process");
                    Console.WriteLine("thinking chars="+thought.Reasoning.Length+" content chars="+thought.Answer.Length);
                    space.Profile.EnableThinking=false;space.Profile.Limit=512;
                    var resized=Engine.Send(space,space.Current(),"Reply with just the word OK.",s=>{},cts.Token).GetAwaiter().GetResult();
                    Check(resized.Metrics.KvReusedTokens==0 && ((Process)workerField.GetValue(null)).Id==workerId,"valid context resize rebuilds cache without restarting model process");
                    if(!LocalRuntime.SupportsGpuOffload) {
                        space.Profile.GpuLayers=100;
                        var fallback=Engine.Send(space,space.Current(),"Reply with just the word OK.",s=>{},cts.Token).GetAwaiter().GetResult();
                        Check(fallback.Metrics.KvReusedTokens==fallback.Input-1 && ((Process)workerField.GetValue(null)).Id==workerId,
                            "CPU build ignores requested GPU layers and redecodes at least the final prompt token");
                    }
                    NativeLongCompaction(args[1],cts.Token);
                }
            } else {LocalProtocol();Persistence(args[0]);Transport(args[0]);Network(args[0]);DiagnosticsAndOnlineError();JobLifetime();StageChecks();PhaseThreeChecks(args[0]);ReviewRegressions(args[0]);WorkflowRegressions(args[0]);FeatureRegressions(args[0]);UI(args[0]);}
            return 0;
        } catch(Exception e){Console.Error.WriteLine(e);return 1;}
        finally {LocalRuntime.Close();}
    }
}
