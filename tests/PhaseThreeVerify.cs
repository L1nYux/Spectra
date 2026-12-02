using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using L1nyux;
using Map=System.Collections.Generic.Dictionary<string,object>;

internal static partial class Verify {
    const BindingFlags PhasePrivate=BindingFlags.NonPublic|BindingFlags.Instance;
    const BindingFlags PhaseStatic=BindingFlags.NonPublic|BindingFlags.Static;

    sealed class ColorTool : IToolProvider {
        public IEnumerable<ToolSpec> ListTools() {
            yield return new ToolSpec{Source="builtin",Name="lookup_color",Description="Returns the color of the requested fixture",
                ParametersSchemaJson="{\"type\":\"object\",\"properties\":{\"name\":{\"type\":\"string\"}},\"required\":[\"name\"],\"additionalProperties\":false}"};
        }
        public Task<ToolCallResult> ExecuteAsync(ToolCallRequest call,ToolContext context,CancellationToken token) {
            return Task.FromResult(new ToolCallResult{Content=Equals(Store.Json().Deserialize<Map>(call.ArgumentsJson)["name"],"sample")?"indigo":"amber"});
        }
    }
    static Turn ColorAgent(IModelTransport model,Space mode,Action<string> progress,CancellationToken token) {
        var registry=new ToolRegistry();registry.Add(new ColorTool());
        var messages=new[]{new Message{role="system",content="Use the provided lookup_color tool when the user asks for a fixture color. After receiving its result, answer using only the color."},
            new Message{role="user",content="Use lookup_color for the fixture sample. Do not guess."}};
        return AgentLoop.RunAsync(model,new ChatRequest{Messages=messages},registry,new ToolContext{Mode=mode,Permission=PermissionMode.ReadOnly},
            new AgentLoopConfig{MaxSteps=3},null,progress,null,token).GetAwaiter().GetResult();
    }
    static void NativeToolCheck(string path) {
        var profile=new Profile{Model="GGUF tool fixture",ModelPath=path,Limit=2048,MaxTokens=128,Temperature=0.1,Threads=4};
        var received=new List<string>();
        using(var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(3))) {
            var turn=ColorAgent(new LocalModelTransport(profile),Space.Local,received.Add,timeout.Token);
            Check(turn.ToolSteps.Count==1&&turn.ToolSteps[0].Name=="lookup_color"&&!turn.ToolSteps[0].IsError&&
                turn.Answer.IndexOf("indigo",StringComparison.OrdinalIgnoreCase)>=0&&received.Any(s=>s.Contains("indigo")),
                "bundled native tool call is dispatched and its result is replayed before the final streaming answer");
        }
    }
    sealed class ProviderFixture : HttpMessageHandler {
        internal readonly List<Map> Bodies=new List<Map>();
        internal readonly List<string> Paths=new List<string>();
        internal readonly Queue<string> Replies=new Queue<string>();
        internal readonly Queue<HttpStatusCode> Statuses=new Queue<HttpStatusCode>();
        internal readonly List<string> Authentication=new List<string>();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token) {
            string protocol=request.Headers.Contains("anthropic-version")?request.Headers.GetValues("anthropic-version").Single():"openai";
            string credential=request.Headers.Authorization==null?request.Headers.GetValues("x-api-key").Single():request.Headers.Authorization.Parameter;
            Authentication.Add(protocol+"/"+credential+"/"+request.Headers.GetValues("X-Route").Single());
            Paths.Add(request.RequestUri.PathAndQuery);
            if(request.Content!=null)Bodies.Add(Store.Json().Deserialize<Map>(await request.Content.ReadAsStringAsync()));
            var status=Statuses.Count>0?Statuses.Dequeue():HttpStatusCode.OK;
            return new HttpResponseMessage(status){Content=new StringContent(Replies.Dequeue(),Encoding.UTF8)};
        }
    }
    sealed class RevisedTransport : IModelTransport {
        public Task<TransportResult> StreamAsync(ChatRequest req,Action<StreamEvent> onEvent,CancellationToken token) {
            if(onEvent!=null)onEvent(new StreamEvent{Kind=StreamEventKind.ContentDelta,Text="streamed "});
            return Task.FromResult(new TransportResult{Answer="final revised",Usage=new TransportUsage{PromptTokens=5,CompletionTokens=3}});
        }
    }
    static void PhaseThreeChecks(string directory) {
        var calls=new List<TransportToolCall>();var type=typeof(LocalRuntime).Assembly.GetType("L1nyux.LocalResponse",true);
        var parser=Activator.CreateInstance(type,PhasePrivate,null,new object[]{new Profile{Limit=1024},"",null,null,(Action<TransportToolCall>)calls.Add},null);
        LocalFrame(parser,'P',"36");LocalFrame(parser,'T',"partial");LocalFrame(parser,'t',"正确正文");
        foreach(string value in new[]{"甲","乙"})LocalFrame(parser,'C',Store.Json().Serialize(new {name="lookup_color",arguments=Store.Json().Serialize(new {name=value})}));
        Check(LocalFrame(parser,'D',"12").Answer=="正确正文"&&calls.Count==2&&calls[0].Id!=calls[1].Id&&calls[1].ArgumentsJson.Contains("乙"),
            "local frames preserve parser revisions and multiple complete UTF-8 tool calls");

        var preset=new ProviderPreset{Endpoint="https://api.example.test/v1",Model="fixture",ProtectedKey=Store.Encrypt("test-key"),
            ProtectedHeaders=Store.Encrypt("X-Route: team-fixture"),UseMaxCompletionTokens=true,OmitTemperature=true,ReasoningEffort="high"};
        using(var handler=new ProviderFixture())using(var client=new HttpClient(handler)) {
            handler.Replies.Enqueue(Frame(new {choices=new[]{new {delta=new {content="OK"}}}})+"data: [DONE]\n\n");
            new OpenAiCompatTransport(preset,client).StreamAsync(new ChatRequest{Messages=new[]{new Message{role="user",content="test"}}},null,CancellationToken.None).GetAwaiter().GetResult();
            var wire=handler.Bodies.Single();
            Check(handler.Paths.Single()=="/v1/chat/completions"&&handler.Authentication.Single()=="openai/test-key/team-fixture"&&
                wire.ContainsKey("max_completion_tokens")&&Equals(wire["reasoning_effort"],"high")&&!wire.ContainsKey("max_tokens")&&!wire.ContainsKey("temperature"),
                "OpenAI reasoning preset sends configured budget, effort and encrypted-header values");

            preset.Protocol="anthropic";preset.AnthropicThinking="enabled";preset.ThinkingBudget=1024;preset.CachePrompt=true;
            string start=Frame(new {type="message_start",message=new {usage=new {input_tokens=20,cache_creation_input_tokens=10,cache_read_input_tokens=100,output_tokens=0}}});
            handler.Replies.Enqueue(start+
                Frame(new {type="content_block_start",index=0,content_block=new {type="thinking",thinking="",signature=""}})+
                Frame(new {type="content_block_delta",index=0,delta=new {type="thinking_delta",thinking="summary"}})+
                Frame(new {type="content_block_delta",index=0,delta=new {type="signature_delta",signature="fixture-signature"}})+
                Frame(new {type="content_block_stop",index=0})+
                Frame(new {type="content_block_start",index=1,content_block=new {type="tool_use",id="toolu_fixture",name="lookup_color",input=new Map()}})+
                Frame(new {type="content_block_delta",index=1,delta=new {type="input_json_delta",partial_json="{\"name\":"}})+
                Frame(new {type="content_block_delta",index=1,delta=new {type="input_json_delta",partial_json="\"sample\"}"}})+
                Frame(new {type="content_block_stop",index=1})+
                Frame(new {type="message_delta",delta=new {stop_reason="tool_use"},usage=new {output_tokens=23}})+Frame(new {type="message_stop"}));
            handler.Replies.Enqueue(start+Frame(new {type="content_block_start",index=0,content_block=new {type="text",text=""}})+
                Frame(new {type="content_block_delta",index=0,delta=new {type="text_delta",text="indigo"}})+Frame(new {type="content_block_stop",index=0})+
                Frame(new {type="message_delta",delta=new {stop_reason="end_turn"},usage=new {output_tokens=3}})+Frame(new {type="message_stop"}));
            var turn=ColorAgent(new AnthropicTransport(preset,client),Space.Online,null,CancellationToken.None);
            var request=handler.Bodies[1];string replay=Store.Json().Serialize(handler.Bodies[2]["messages"]);
            Check(handler.Paths.Skip(1).All(p=>p=="/v1/messages")&&handler.Authentication.Skip(1).All(p=>p=="2023-06-01/test-key/team-fixture")&&
                request.ContainsKey("thinking")&&!request.ContainsKey("temperature")&&Store.Json().Serialize(request["system"]).Contains("cache_control")&&
                Store.Json().Serialize(request["tools"]).Contains("input_schema"),"Anthropic sends native messages, thinking, tool schemas and a stable cache breakpoint");
            Check(turn.Answer=="indigo"&&turn.Reasoning=="summary"&&turn.Input==260&&turn.CachedInput==200&&turn.Output==26&&
                turn.ToolSteps.Single().Id=="toolu_fixture"&&replay.Contains("fixture-signature")&&replay.Contains("tool_result")&&replay.Contains("indigo"),
                "Anthropic replays signed thinking and tool results intact and sums cache usage");
            handler.Replies.Enqueue("{\"data\":[{\"id\":\"model-a\"}],\"has_more\":true,\"last_id\":\"model-a\"}");
            handler.Replies.Enqueue("{\"data\":[{\"id\":\"model-b\"}],\"has_more\":false}");
            var discover=typeof(Engine).Assembly.GetType("L1nyux.OnlineProviders",true).GetMethod("Models",PhaseStatic);
            var models=((Task<string[]>)discover.Invoke(null,new object[]{preset,CancellationToken.None,client})).GetAwaiter().GetResult();
            Check(models.SequenceEqual(new[]{"model-a","model-b"})&&handler.Paths.Last()=="/v1/models?after_id=model-a","model discovery follows Anthropic pagination");

            preset.Protocol="openai";
            handler.Statuses.Enqueue(HttpStatusCode.BadRequest);
            handler.Replies.Enqueue("{\"error\":{\"message\":\"rejected secret team-fixture value\"}}");
            string errorDetail="";
            try {
                new OpenAiCompatTransport(preset,client).StreamAsync(new ChatRequest{Messages=new[]{new Message{role="user",content="test"}}},null,CancellationToken.None).GetAwaiter().GetResult();
                throw new Exception("expected HTTP 400 error");
            } catch(InvalidOperationException e){errorDetail=e.Message;}
            Check(errorDetail.Contains("HTTP 400")&&errorDetail.Contains("rejected secret")&&!errorDetail.Contains("team-fixture"),
                "HTTP error with custom headers surfaces redacted server error details");

            preset.Protocol="anthropic";
            handler.Replies.Enqueue(Frame(new {type="error",error=new {message="bad anthropic request"}}));
            string claudeErr="";
            try {
                new AnthropicTransport(preset,client).StreamAsync(new ChatRequest{Messages=new[]{new Message{role="user",content="test"}}},null,CancellationToken.None).GetAwaiter().GetResult();
                throw new Exception("expected Anthropic SSE error");
            } catch(InvalidOperationException e){claudeErr=e.Message;}
            Check(claudeErr.Contains("bad anthropic request"),"Anthropic SSE error surfaces server message");
        }
        var emptyArgMsg=new Message{role="assistant",content="",tool_calls=new[]{new {id="call_empty",type="function",function=new {name="lookup_color",arguments=""}}}};
        var replayBody=Store.Json().Serialize(typeof(AnthropicTransport).GetMethod("BuildRequest",PhasePrivate).Invoke(new AnthropicTransport(preset),new object[]{new ChatRequest{Messages=new[]{new Message{role="user",content="hi"},emptyArgMsg}}}));
        Check(replayBody.Contains("\"input\":{}"),"Anthropic replay serializes empty tool arguments as an empty object");

        var updates=new List<string>();
        var revisedTurn=AgentLoop.RunAsync(new RevisedTransport(),new ChatRequest{Model="m",Messages=new[]{new Message{role="user",content="hi"}}},
            new ToolRegistry(),new ToolContext{Mode=Space.Local},null,null,updates.Add,null,CancellationToken.None).GetAwaiter().GetResult();
        Check(revisedTurn.Answer=="final revised"&&updates.LastOrDefault()=="final revised","AgentLoop pushes revised final content to progress callback");
        var source=Store.Fresh(Space.Online);source.Presets[0]=preset;source.SelectPreset(preset.Id);
        var oldTurn=new Turn{User="Review the clip",Answer="Reviewed"};
        oldTurn.Attachments.Add(new ProjectAttachment{RelativePath="clip.mp4",LocalFileId="history-media",MediaHash=new string('a',64),MediaBytes=16});
        source.Current().Turns.Add(oldTurn);
        var historicalRequest=new ChatRequest{Messages=Engine.Messages(source,source.Current(),"Continue the discussion")};
        var anthropic=new AnthropicTransport(preset);
        string historical=Store.Json().Serialize(typeof(AnthropicTransport).GetMethod("BuildRequest",PhasePrivate).Invoke(anthropic,new object[]{historicalRequest}));
        Check(historical.Contains("历史附件未随 Anthropic 请求发送")&&historical.Contains("clip.mp4"),"switching providers preserves conversations with historical attachments the new provider cannot send");
        var snapshot=(Workspace)typeof(Engine).GetMethod("RequestSnapshot",PhaseStatic).Invoke(null,new object[]{source,source.Current()});
        preset.Protocol="openai";
        Check(Engine.Transport(snapshot) is AnthropicTransport&&Engine.Transport(source) is OpenAiCompatTransport,"in-flight generation retains its provider protocol");
        preset.Endpoint="https://different.example.test/v1";
        Check(String.IsNullOrEmpty(preset.ProtectedHeaders)&&String.IsNullOrEmpty(preset.ProtectedKey),"changing API endpoint invalidates both forms of credentials");
        StorageChecks(directory);
    }

    static void StorageChecks(string directory) {
        var root=typeof(Store).GetField("RootOverride",PhaseStatic);object old=root.GetValue(null);root.SetValue(null,Path.Combine(directory,"phase-three-storage"));
        try {
            var offline=Store.Load(Space.Local);var online=Store.Load(Space.Online);
            var live=online.Current();var used=new ProjectAttachment{RelativePath="used.png"};var dead=new ProjectAttachment{RelativePath="deleted.png"};
            var saveMedia=typeof(Store).GetMethod("SaveMedia",PhaseStatic,null,new[]{typeof(byte[]),typeof(ProjectAttachment)},null);
            saveMedia.Invoke(null,new object[]{new byte[]{1,2,3},used});live.Attachments.Add(used);
            saveMedia.Invoke(null,new object[]{new byte[]{4,5},dead});
            online.NewChat();var removed=online.Current();removed.Attachments.Add(dead);
            Store.AppendTurn(online,removed,new Turn{User="deleted",Answer="fixture"});Store.Save(online);
            online.Chats.Remove(removed);online.Active=live.Id;Store.Save(online);
            string basePath=Store.DirectoryFor(Space.Online),history=Path.Combine(basePath,"chats",removed.Id+".events.jsonl"),media=Path.Combine(basePath,"media");
            var manage=typeof(Store).GetMethod("ManageStorage",PhaseStatic);
            manage.Invoke(null,new object[]{true,CancellationToken.None});
            Check(File.Exists(history)&&File.Exists(Path.Combine(media,dead.MediaHash)),"storage cleanup protects files referenced by the recovery index");
            Store.Save(online);
            string trace=Path.Combine(basePath,"traces",removed.Id,"trace.json"),checkpoint=Path.Combine(basePath,"checkpoints",removed.Id,"check","manifest.json");
            using(var assembly=typeof(Store).Assembly.GetManifestResourceStream("l1nyux-local.exe"))using(var sha=SHA256.Create()) {
                string current=BitConverter.ToString(sha.ComputeHash(assembly)).Replace("-","").ToLowerInvariant();
                string runtime=Path.Combine(Store.DirectoryFor(offline.Mode),"runtime");
                string active=Path.Combine(runtime,current,"l1nyux-local.exe"),prior=Path.Combine(runtime,new string('a',64),"l1nyux-local.exe");
                foreach(string file in new[]{trace,checkpoint,active,prior}){Directory.CreateDirectory(Path.GetDirectoryName(file));File.WriteAllText(file,"fixture");}
                manage.Invoke(null,new object[]{false,CancellationToken.None});
                Check(File.Exists(history)&&File.Exists(prior),"storage preview preserves reclaimable files before confirmation");
                manage.Invoke(null,new object[]{true,CancellationToken.None});
                Check(!File.Exists(history)&&!File.Exists(trace)&&!File.Exists(checkpoint)&&!File.Exists(prior)&&File.Exists(active)&&
                    !File.Exists(Path.Combine(media,dead.MediaHash))&&File.Exists(Path.Combine(media,used.MediaHash)),
                    "cleanup removes orphaned history, checkpoints, traces, media and old runtimes while preserving referenced files");
            }
            var tracedTurn=new Turn{Id="trace-sidecar-missing",User="q",Answer="a",Trace=new RequestTrace{Context=new ContextBreakdown{Draft=5}}};
            Store.AppendTurn(online,live,tracedTurn);
            File.Delete(Path.Combine(basePath,"traces",live.Id,"trace-sidecar-missing.json"));
            online.NewChat();Store.SaveWorkspaceMeta(online);
            var lazyLoaded=Store.Load(Space.Online);
            var unloadedOther=lazyLoaded.Chats.First(c=>c.Id!=live.Id);
            int lazyCount=(int)typeof(Chat).GetProperty("TurnCount",PhasePrivate).GetValue(unloadedOther,null);
            Check(lazyCount==0&&typeof(Chat).GetField("Index",PhasePrivate).GetValue(unloadedOther)!=null,
                "reading TurnCount preserves lazy Index without hydrating chat");
            var hydratedLive=lazyLoaded.Chats.Single(c=>c.Id==live.Id);
            Check(hydratedLive.Turns.Last().Trace==null,"missing trace sidecar returns null instead of throwing");

            var storedTurn=new Turn{Id="trace-idempotent",User="q2",Answer="a2",TimestampUtc="2026-12-01T00:00:00Z",
                Trace=new RequestTrace{Context=new ContextBreakdown{Draft=7},Requests=new List<string>{"req1"}}};
            Store.AppendTurn(online,live,storedTurn);
            var retryPayload=new Map {
                {"TurnId","trace-idempotent"},{"User","q2"},{"Answer","a2"},{"Reasoning",""},
                {"Attachments",new List<ProjectAttachment>()},{"Input",0L},{"Output",0L},{"CachedInput",0L},
                {"Estimated",false},{"Model",null},{"TimestampUtc",storedTurn.TimestampUtc},
                {"ToolSteps",new List<ToolStep>()},{"Metrics",new TurnMetrics()},
                {"Trace",new Map{{"Steps",new List<TurnMetrics>()},{"Requests",new[]{"req1"}},{"Context",new Map{{"Draft",7},{"History",0}}}}}
            };
            Store.AppendChatEvent(online,live.Id,new ChatEvent{Type="turn_complete",Id="trace-idempotent",TimestampUtc=storedTurn.TimestampUtc,Payload=retryPayload});
            Check(Store.LoadChatEvents(Space.Online,live.Id).Count(e=>e.Id=="trace-idempotent")==1,
                "idempotent retry of TraceStored event succeeds despite reordered Trace keys");

            live.Draft="follow up";live.Pending=new Turn{Id="",User="unsent with empty id"};
            Store.SaveChatDraft(online,live);
            var afterCrash=Store.Load(Space.Online).Chats.Single(c=>c.Id==live.Id);
            Check(afterCrash.Pending==null&&afterCrash.Draft.Contains("unsent with empty id")&&afterCrash.Draft.Contains("follow up"),
                "EnsureLoaded preserves pending draft when Pending.Id is empty");
        } finally{root.SetValue(null,old);}
    }

    static void PhaseThreeUI(string directory) {
        var root=typeof(Store).GetField("RootOverride",PhaseStatic);object previous=root.GetValue(null);root.SetValue(null,Path.Combine(directory,"ui-data"));
        var priorContext=SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        var online=Store.Load(Space.Online);online.Profile.Model="claude-fixture";online.ActivePreset().Protocol="anthropic";
        online.Current().CustomTitle="第三阶段界面测试";Store.Save(online);
        var window=new MainWindow(Store.Load,Store.Save,Space.Online,null,true){Width=795,Height=555,ShowInTaskbar=false};
        window.Show();Tick();
        try {
            Exception failure=null;
            window.Dispatcher.BeginInvoke(new Action(()=>{
                var dialog=window.OwnedWindows.Cast<Window>().Single();
                try {
                    dialog.UpdateLayout();Snapshot(dialog,Path.Combine(directory,"command-palette.png"));
                    var search=Tree(dialog).OfType<TextBox>().Single();search.Text="存储";
                    var list=Tree(dialog).OfType<ListBox>().Single();
                    Check(list.Items.Count==1&&list.SelectedItem!=null,"global palette filters and selects the storage command");
                    search.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice,PresentationSource.FromVisual(search),0,Key.Enter){RoutedEvent=Keyboard.PreviewKeyDownEvent});
                } catch(Exception error){failure=error;dialog.Close();}
            }),DispatcherPriority.ApplicationIdle);
            typeof(MainWindow).GetMethod("OpenCommandPalette",PhasePrivate).Invoke(window,null);
            if(failure!=null)throw new InvalidOperationException(failure.GetType().Name+": "+failure.Message);
            for(int i=0;i<100&&!Tree(window).OfType<TextBlock>().Any(t=>t.Text=="磁盘占用");i++){Thread.Sleep(30);Tick();}
            Check(Tree(window).OfType<TextBlock>().Any(t=>t.Text=="磁盘占用"),"Enter opens the real storage panel with asynchronous usage results");
            Check(((TextBlock)((Grid)window.Content).FindName("PageTitle")).Text=="存储与缓存","storage has its own navigation title");
            Snapshot(window,Path.Combine(directory,"storage.png"));
            typeof(MainWindow).GetMethod("Navigate",PhasePrivate).Invoke(window,new object[]{"settings"});Tick();
            Check(Tree(window).OfType<ComboBox>().Any(c=>Equals(c.SelectedItem,"Anthropic Messages")),"settings restores the saved Anthropic protocol");
            Snapshot(window,Path.Combine(directory,"provider-settings.png"));
            var capabilities=Tree(window).OfType<Expander>().Single(control=>System.Windows.Automation.AutomationProperties.GetName(control)=="模型能力");
            capabilities.IsExpanded=true;capabilities.BringIntoView();Tick();
            var image=Tree(capabilities).OfType<ComboBox>().Single(c=>System.Windows.Automation.AutomationProperties.GetName(c)=="模型能力 · 图片");
            var audio=Tree(capabilities).OfType<ComboBox>().Single(c=>System.Windows.Automation.AutomationProperties.GetName(c)=="模型能力 · 音频");
            Check(!audio.IsEnabled&&Equals(audio.SelectedItem,"不支持"),"model settings distinguish an interface limit from an editable declaration");
            image.SelectedIndex=2;Tick();Snapshot(window,Path.Combine(directory,"workflow-capabilities.png"));
            Click(Tree(window).OfType<Button>().First(b=>Equals(b.Content,"保存并返回对话")));
            Check(Store.Load(Space.Online).ActivePreset().Capabilities["image"]=="no","capability changes save through the desktop settings form");
        } finally{window.Close();root.SetValue(null,previous);SynchronizationContext.SetSynchronizationContext(priorContext);}
    }
}
