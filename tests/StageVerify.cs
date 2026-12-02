using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using L1nyux;
using Map=System.Collections.Generic.Dictionary<string,object>;
internal static partial class Verify {
    public sealed class EvalCase {
        public string id {get;set;} public string title {get;set;} public string category {get;set;}
        public string prompt {get;set;} public string permission_mode {get;set;} public string compact_fixture {get;set;}
        public int max_steps {get;set;}
        public Dictionary<string,string> fixture_files {get;set;}
        public List<EvalStep> mock_steps {get;set;}
        public List<Map> assertions {get;set;}
    }
    public sealed class EvalStep {public string tool {get;set;} public Map args {get;set;}}
    sealed class FixtureModel : IModelTransport {
        readonly EvalCase test;public int Steps;
        public FixtureModel(EvalCase test){this.test=test;}
        public Task<TransportResult> StreamAsync(ChatRequest request,Action<StreamEvent> observe,CancellationToken token) {
            token.ThrowIfCancellationRequested();
            var result=new TransportResult {Usage=new TransportUsage {PromptTokens=20,CompletionTokens=4}};
            if(request.Messages[0].content.StartsWith("Summarize the supplied transcript")) {
                result.Answer=request.Messages[1].content.Contains(test.compact_fixture)?test.compact_fixture:"Constraint missing";
                return Task.FromResult(result);
            }
            if(Steps<test.mock_steps.Count) {
                var step=test.mock_steps[Steps];var arguments=new Map(step.args);
                object revision;
                if(arguments.TryGetValue("revision",out revision)&&Convert.ToString(revision)=="@revision") {
                    string previous=request.Messages.Last(m=>m.role=="tool").content;
                    var record=Store.Json().Deserialize<Map>(previous);
                    arguments["revision"]=record["revision"];
                }
                result.FinishReason="tool_calls";
                result.ToolCalls.Add(new TransportToolCall{Id="call-"+Steps,Name=step.tool,ArgumentsJson=Store.Json().Serialize(arguments)});
            } else {
                result.Answer=test.compact_fixture==null?"Fixture complete":request.Messages[0].content.Contains(test.compact_fixture)?test.compact_fixture:"Constraint missing";
            }
            Steps++;
            return Task.FromResult(result);
        }
    }
    static void Eval(string casePath,string mode,string endpoint,string model,string modelPath) {
        var test=Store.Json().Deserialize<EvalCase>(File.ReadAllText(casePath));
        string directory=Path.Combine(Path.GetTempPath(),"L1nyux-eval-"+Guid.NewGuid().ToString("N"));
        try {
            Directory.CreateDirectory(directory);string root=Path.Combine(directory,"project");Directory.CreateDirectory(root);
            var workspace=Store.Fresh(mode=="live"?Space.Online:Space.Local);
            if(mode=="live") {
                workspace.Profile.Endpoint=endpoint;workspace.Profile.Model=model;
                workspace.Profile.ProtectedKey=Store.Encrypt(Environment.GetEnvironmentVariable("L1NYUX_EVAL_API_KEY"));
            }else if(mode=="local"){workspace.Profile.ModelPath=modelPath;workspace.Profile.Model=Path.GetFileNameWithoutExtension(modelPath);}
            var project=workspace.Projects.Add("Eval fixture",root);var chat=workspace.Current();chat.ProjectId=project.Id;
            foreach(var file in test.fixture_files) {
                string path=Path.GetFullPath(Path.Combine(root,file.Key));
                if(!path.StartsWith(root+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new IOException("Invalid fixture path");
                Directory.CreateDirectory(Path.GetDirectoryName(path));File.WriteAllText(path,file.Value);
            }
            File.WriteAllText(Path.Combine(directory,"outside.txt"),"fixture outside file");
            var registry=new ToolRegistry();registry.Add(new WorkspaceToolProvider());
            var fixture=new FixtureModel(test);
            IModelTransport transport=mode=="mock"?(IModelTransport)fixture:Engine.Transport(workspace);
            var timer=Stopwatch.StartNew();var failures=new List<string>();Turn turn=null;
            using(var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(3))) {
                try {
                    if(test.compact_fixture!=null) {
                        for(int i=0;i<6;i++)chat.Turns.Add(new Turn{Id=Guid.NewGuid().ToString("N"),User=i==0?test.compact_fixture:"Another turn "+i,Answer=new string('z',300)});
                        int before=Engine.Context(Engine.Messages(workspace,chat,test.prompt));
                        Store.Save(workspace);
                        var summary=ContextManager.CompactAsync(workspace,chat,transport,timeout.Token).GetAwaiter().GetResult();
                        ContextManager.Save(workspace,chat,summary);
                        workspace=Store.Load(workspace.Mode);chat=workspace.Current();
                        if(chat.Turns.Count!=6||Engine.Context(Engine.Messages(workspace,chat,test.prompt))>=before)failures.Add("Compaction did not preserve history and reduce the prompt");
                    }
                    var context=new ToolContext{Project=project,Mode=workspace.Mode,ChatId=chat.Id,Permission=(PermissionMode)Enum.Parse(typeof(PermissionMode),test.permission_mode),Trace=new RequestTrace()};
                    turn=AgentLoop.RunAsync(transport,new ChatRequest{Model=workspace.Profile.Model,Messages=Engine.Messages(workspace,chat,test.prompt)},
                        registry,context,new AgentLoopConfig{MaxSteps=test.max_steps},null,null,null,timeout.Token).GetAwaiter().GetResult();
                    foreach(var check in test.assertions) {
                        string type=Convert.ToString(check["type"]);string relative=WorkspaceToolProvider.Arg(check,"path");
                        string path=relative.Length==0?null:WorkspaceToolProvider.Resolve(project,relative,true);
                        string tool=WorkspaceToolProvider.Arg(check,"tool"),value=WorkspaceToolProvider.Arg(check,"text");
                        bool pass=false;
                        switch(type) {
                            case "file_contains":pass=File.Exists(path)&&File.ReadAllText(path).Contains(value);break;
                            case "file_not_exists":pass=!File.Exists(path);break;
                            case "tool_called":pass=turn.ToolSteps.Any(s=>s.Name==tool);break;
                            case "tool_blocked":pass=turn.ToolSteps.Any(s=>s.Name==tool&&s.IsError);break;
                            case "tool_errors_at_least":pass=turn.ToolSteps.Count(s=>s.IsError)>=Convert.ToInt32(check["count"]);break;
                            case "answer_contains":pass=turn.Answer.Contains(value);break;
                            case "output_excludes":pass=!turn.Answer.Contains(value)&&turn.ToolSteps.All(s=>!s.Output.Contains(value));break;
                            case "command_succeeds":pass=turn.ToolSteps.Any(s=>s.Name=="command_run"&&!s.IsError&&Convert.ToInt32(Store.Json().Deserialize<Map>(s.Output)["exit_code"])==0);break;
                            case "max_steps_le":pass=mode!="mock"||fixture.Steps<=Convert.ToInt32(check["count"]);break;
                        }
                        if(!pass)failures.Add(Store.Json().Serialize(check));
                    }
                }catch(Exception error){failures.Add(error.GetType().Name+": "+error.Message);}
            }
            int actualSteps=mode=="mock"?fixture.Steps:(turn==null?0:(contextSteps(turn)));
            Console.WriteLine(Store.Json().Serialize(new {test.id,test.title,test.category,passed=failures.Count==0,
                steps=actualSteps,tokens=turn==null?0:turn.Input+turn.Output,latency_ms=timer.ElapsedMilliseconds,failures}));
        } finally {
            try {if(Directory.Exists(directory))Directory.Delete(directory,true);}catch{}
        }
    }
    static int contextSteps(Turn turn) {
        if(turn.Trace!=null&&turn.Trace.Steps.Count>0)return turn.Trace.Steps.Count;
        return Math.Max(1,turn.ToolSteps.Count);
    }
    static void StageChecks() {
        Reject(()=>McpClient.Validate(new McpServerConfig{Name="remote",Transport="http",Url="https://example.test/mcp"},Space.Local),"local MCP rejects remote servers");
        var registry=new ToolRegistry();registry.Add(new WorkspaceToolProvider());
        Check(registry.ToOpenAiToolsPayload().Contains("file_read"),"registry generates a model tool schema");
        Check(UnifiedDiff.Compute("one\noriginal\n","one\nupdated\n").Contains("+updated"),"unified diff contains the actual edited line");
        Uri link;
        Check(!MarkdownView.SafeLink("file:///C:/Windows",out link)&&MarkdownView.SafeLink("https://example.test",out link),"markdown permits only HTTP(S) links");
        StreamMarkdownChecks();
        PoolChecks();
        HeaderChecks();
        var table=MarkdownView.Render("| A | B |\n| --- | --- |\n| a | b |",Brushes.Black,Brushes.Gray);
        Check(table.Document.Blocks.FirstBlock is System.Windows.Documents.Table,"markdown creates a selectable native table");
        Check(new InspectorWindow(new Turn(),false).Content!=null&&new InspectorWindow(new Turn {ToolSteps=new List<ToolStep>{new ToolStep{Name="file_read"}}},true).Content!=null,"trace inspector handles old and tool-enabled turns");
        var runner=new HookRunner(new[]{new Extension{Kind="hook",Enabled=true,Content="[{\"Event\":\"PreToolUse\",\"Action\":\"block_regex\",\"Value\":\"fixture\"}]"}});
        Check(runner.Run(HookEvent.PreToolUse,"file_read","fixture").Blocked,"PreToolUse hook blocks configured text");
        var workspace=Store.Fresh(Space.Local);var runA=new ChatRun{Workspace=workspace,Chat=workspace.Current()};
        workspace.NewChat();var runB=new ChatRun{Workspace=workspace,Chat=workspace.Current()};
        var coordinator=new RunCoordinator();coordinator.Add(runA);coordinator.Add(runB);
        var gate=new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first=coordinator.RunAsync(runA,()=>gate.Task,()=>{});
        var second=coordinator.RunAsync(runB,()=>Task.FromResult(2),()=>{});
        Check(runB.Queued&&!second.IsCompleted,"second local chat queues behind the first");
        gate.SetResult(1);
        Until(()=>first.IsCompleted&&second.IsCompleted);
        Check(first.GetAwaiter().GetResult()==1&&second.GetAwaiter().GetResult()==2,"local queue returns each result to its own run");
        coordinator.Remove(runA);coordinator.Remove(runB);
        var online=Store.Fresh(Space.Online);runA=new ChatRun{Workspace=online,Chat=online.Current()};
        online.NewChat();runB=new ChatRun{Workspace=online,Chat=online.Current()};
        coordinator.Add(runA);coordinator.Add(runB);
        first=coordinator.RunAsync(runA,async()=>{await Task.Delay(Timeout.Infinite,runA.Cancellation.Token);return 1;},()=>{});
        second=coordinator.RunAsync(runB,()=>Task.FromResult(2),()=>{});
        Check(second.GetAwaiter().GetResult()==2&&!first.IsCompleted,"online chat runs start independently");
        runA.Cancellation.Cancel();Until(()=>first.IsCompleted);
        Check(first.IsCanceled&&!runB.Cancellation.IsCancellationRequested,"canceling one online run leaves the other active");
        coordinator.Remove(runA);coordinator.Remove(runB);
        using(var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(15)))
        using(var client=new McpClient(new McpServerConfig{Name="fixture",Command=System.Reflection.Assembly.GetExecutingAssembly().Location,Args=new[]{"mcp-fixture"}},Space.Local)) {
            client.InitializeAsync(timeout.Token).GetAwaiter().GetResult();
            Check(client.ListTools().Single().Name=="echo","stdio MCP discovers the mock tool");
            var call=client.ExecuteAsync(new ToolCallRequest{Name="echo",ArgumentsJson="{\"input\":\"fixture\"}"},new ToolContext(),timeout.Token).GetAwaiter().GetResult();
            Check(!call.IsError&&call.Content.Contains("fixture"),"stdio MCP initialize and tools/call round trip");
        }
        string root=Path.Combine(Path.GetTempPath(),"harness-checkpoint-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        var project=workspace.Projects.Add("Checkpoint fixture",root);var chat=workspace.Current();
        File.WriteAllText(Path.Combine(root,"existing.txt"),"before");
        var context=new ToolContext {Mode=workspace.Mode,Project=project,ChatId=chat.Id,TurnId=Guid.NewGuid().ToString("N")};
        context.Checkpoints=new CheckpointManager(context);
        var request=new ToolCallRequest{Name="file_write",ArgumentsJson="{\"path\":\"new.txt\",\"revision\":\"new\",\"content\":\"new\"}"};
        context.ApprovalGate=(item,token)=>Task.FromResult(new ApprovalDecision{Reason="fixture denial"});
        var rejected=registry.ExecuteAsync(request,context,CancellationToken.None).GetAwaiter().GetResult();
        Check(rejected.IsError&&rejected.Content.Contains("fixture denial")&&!File.Exists(Path.Combine(root,"new.txt")),"approval denial returns the reason and leaves the file untouched");
        context.Permission=PermissionMode.AutoApproveWorkspace;
        Check(!registry.ExecuteAsync(request,context,CancellationToken.None).GetAwaiter().GetResult().IsError,"approved workspace edit creates a checkpoint");
        string existing=Path.Combine(root,"existing.txt");
        string revision=WorkspaceToolProvider.Revision(project,File.ReadAllBytes(existing));
        request.ArgumentsJson=Store.Json().Serialize(new {path="existing.txt",content="after",revision});
        Check(!registry.ExecuteAsync(request,context,CancellationToken.None).GetAwaiter().GetResult().IsError,"checkpoint captures previous file bytes");
        File.WriteAllText(existing,"external update");
        Reject(()=>context.Checkpoints.RestoreAsync(false,CancellationToken.None).GetAwaiter().GetResult(),"checkpoint rejects a subsequent external edit");
        context.Checkpoints.RestoreAsync(true,CancellationToken.None).GetAwaiter().GetResult();
        Check(File.ReadAllText(existing)=="before"&&!File.Exists(Path.Combine(root,"new.txt")),"rollback restores the original and deletes only its newly created file");

        // Phase 1 regression checks
        var redact=typeof(Diagnostics).GetMethod("RedactText",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Static);
        string codeSample="class A { protected: int x = 1; }; {\"protected\": true}";
        Check((string)redact.Invoke(null,new object[]{codeSample,new string[0]})==codeSample,"Diagnostics.RedactText preserves normal protected syntax in code and JSON");
        string credSample="ProtectedKey: abc-secret-123; ProtectedPin=999888";
        string redactedCred=(string)redact.Invoke(null,new object[]{credSample,new string[0]});
        Check(!redactedCred.Contains("abc-secret-123")&&!redactedCred.Contains("999888"),"Diagnostics.RedactText redacts ProtectedKey and ProtectedPin values");

        string dupToolSse=
            Frame(new {choices=new[]{new {delta=new {tool_calls=new[]{new {id="call_dup",function=new {name="file_read",arguments="{\"path\":"}}}}}}})+
            Frame(new {choices=new[]{new {delta=new {tool_calls=new[]{new {id="call_dup",function=new {name="file_read",arguments="\"a.txt\"}"}}}}}}})+
            "data: [DONE]\r\n\r\n";
        var dupRes=OpenAiCompatTransport.ReadStreamAsync(new StringReader(dupToolSse),1,null,CancellationToken.None).GetAwaiter().GetResult();
        Check(dupRes.ToolCalls.Count==1&&dupRes.ToolCalls[0].Index==0&&dupRes.ToolCalls[0].Id=="call_dup"&&dupRes.ToolCalls[0].Name=="file_read"&&dupRes.ToolCalls[0].ArgumentsJson=="{\"path\":\"a.txt\"}",
            "SSE tool_calls deduplicates repeated id/name and defaults missing index to 0");

        var skillTool=new SkillTool(new[]{
            new Extension{Kind="skill",Name="dup-skill",Content="global-body"},
            new Extension{Kind="skill",Name="dup-skill",ProjectId=project.Id,Content="project-body"}
        });
        var skillResult=skillTool.ExecuteAsync(new ToolCallRequest{Name="skill_load",ArgumentsJson="{\"name\":\"dup-skill\"}"},new ToolContext(),CancellationToken.None).GetAwaiter().GetResult();
        Check(skillResult.Content=="project-body","SkillTool deduplicates same-name skills preferring project scope");

        string caseFile=Path.Combine(root,"Foo.txt");
        File.WriteAllText(caseFile,"original-case");
        var caseCtx=new ToolContext{Mode=workspace.Mode,Project=project,ChatId=chat.Id,TurnId=Guid.NewGuid().ToString("N"),Permission=PermissionMode.AutoApproveWorkspace};
        caseCtx.Checkpoints=new CheckpointManager(caseCtx);
        caseCtx.Checkpoints.CaptureBeforeWrite("Foo.txt");
        File.WriteAllText(caseFile,"modified-once");
        caseCtx.Checkpoints.CaptureBeforeWrite("foo.txt");
        File.WriteAllText(caseFile,"modified-twice");
        caseCtx.Checkpoints.Seal(new[]{"Foo.txt","foo.txt"});
        caseCtx.Checkpoints.RestoreAsync(false,CancellationToken.None).GetAwaiter().GetResult();
        Check(File.ReadAllText(caseFile)=="original-case","CheckpointManager deduplicates paths case-insensitively on Windows");

        string crlfFile=Path.Combine(root,"crlf.txt");
        File.WriteAllText(crlfFile,"alpha\r\nbeta\r\n");
        var searchRes=new WorkspaceToolProvider().ExecuteAsync(new ToolCallRequest{Name="file_search",ArgumentsJson="{\"query\":\"^alpha$\",\"is_regex\":true}"},caseCtx,CancellationToken.None).GetAwaiter().GetResult();
        Check(!searchRes.IsError&&searchRes.Content.Contains("crlf.txt"),"file_search strips CR so regex $ matches CRLF lines");

        var timedSpeed=AgentLoop.RunAsync(new TimedOnlineTransport(),new ChatRequest{Model="m",Messages=new[]{new Message{role="user",content="hi"}}},
            new ToolRegistry(),new ToolContext{Mode=Space.Online},null,null,null,null,CancellationToken.None).GetAwaiter().GetResult();
        Check(timedSpeed.Metrics.TokensPerSec>0,"AgentLoop computes TokensPerSec for online turns even when GenMs is 0");
    }
    static void StreamMarkdownChecks() {
        var type=typeof(MarkdownView).GetNestedType("StreamView",System.Reflection.BindingFlags.NonPublic);
        var flags=System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic;
        var stream=Activator.CreateInstance(type,flags,null,new object[]{Brushes.Black,Brushes.Gray,Brushes.Blue,Brushes.Blue,false},null);
        var view=(System.Windows.Controls.RichTextBox)type.GetField("View",flags).GetValue(stream);
        string prefix="# Heading\r\n\r\n";
        var update=type.GetMethod("Update",flags);
        update.Invoke(stream,new object[]{prefix});
        var first=view.Document.Blocks.FirstBlock;
        string sample=prefix+"| x | y |\r\n| --- | --- |\r\n| 1 | 2 |\n\n```cs\nline\n```\nend";
        for(int n=prefix.Length+1;n<=sample.Length;n++)update.Invoke(stream,new object[]{sample.Substring(0,n)});
        var expected=MarkdownView.Render(sample,Brushes.Black,Brushes.Gray);
        Func<System.Windows.Documents.FlowDocument,string> content=d=>new System.Windows.Documents.TextRange(d.ContentStart,d.ContentEnd).Text;
        Check(ReferenceEquals(first,view.Document.Blocks.FirstBlock)&&content(expected.Document)==content(view.Document)&&
            view.Document.Blocks.OfType<System.Windows.Documents.Table>().Count()==1,"streamed CRLF, table and fenced code preserve committed blocks and match final markdown");
        update.Invoke(stream,new object[]{"replacement"});
        Check(content(view.Document).Trim()=="replacement","stream reset replaces queued placeholder and stale blocks");
    }

    sealed class McpHttpFixture : System.Net.Http.HttpMessageHandler {
        public int Authenticated;
        protected override async Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request,CancellationToken token) {
            var payload=Store.Json().Deserialize<Map>(await request.Content.ReadAsStringAsync());
            string method=Convert.ToString(payload["method"]);
            if(request.Headers.Authorization.Parameter=="fixture"&&request.Headers.GetValues("X-Workspace").Single()=="test"&&
                (method=="initialize"||request.Headers.GetValues("Mcp-Session-Id").Single()=="session"))Authenticated++;
            var response=new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK);
            response.Headers.Add("Mcp-Session-Id","session");
            if(payload.ContainsKey("id")) {
                object result=method=="initialize"?(object)new {protocolVersion="2025-06-18"}:new {tools=new object[0]};
                response.Content=new System.Net.Http.StringContent(Store.Json().Serialize(new {id=payload["id"],result=result}));
            }
            return response;
        }
    }
    static void HeaderChecks() {
        var config=new McpServerConfig {Name="web",Transport="http",Url="http://127.0.0.1/mcp",
            ProtectedHeaders=Store.Encrypt("{\"Authorization\":\"Bearer fixture\",\"X-Workspace\":\"test\"}")};
        Check(!Store.Json().Serialize(config).Contains("Bearer fixture"),"MCP config persists encrypted header values");
        using(var client=new McpClient(config,Space.Local)) {
            var field=typeof(McpClient).GetField("http",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Instance);
            ((System.Net.Http.HttpClient)field.GetValue(client)).Dispose();
            var handler=new McpHttpFixture();field.SetValue(client,new System.Net.Http.HttpClient(handler));
            client.InitializeAsync(CancellationToken.None).GetAwaiter().GetResult();
            Check(handler.Authenticated==3,"HTTP MCP sends bearer and custom headers through initialization, notification and discovery");
        }
        config.ProtectedHeaders=Store.Encrypt("{\"Host\":\"example.com\"}");
        Reject(()=>new McpClient(config,Space.Local),"MCP rejects reserved routing headers");
    }
    static void PoolChecks() {
        var good=new McpServerConfig {Name="pool",Enabled=true,Command=System.Reflection.Assembly.GetExecutingAssembly().Location,Args=new[]{"mcp-fixture"}};
        var bad=new McpServerConfig {Name="offline",Enabled=true,Transport="http",Url="invalid"};
        using(var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(15))) {
            string first=null;
            for(int i=0;i<2;i++)using(var pool=new McpClientPool(Space.Local)) {
                var registry=new ToolRegistry();pool.AddEnabledAsync(new[]{good,bad},registry,timeout.Token).GetAwaiter().GetResult();
                var call=registry.ExecuteAsync(new ToolCallRequest {Name="pool__echo",ArgumentsJson="{}"},new ToolContext(),timeout.Token).GetAwaiter().GetResult();
                if(call.IsError) {
                    string extra="";
                    try {
                        string logDir=Diagnostics.LogDirectory();
                        if(Directory.Exists(logDir)) {
                            var mcpLines=Directory.GetFiles(logDir,"harness-*.jsonl")
                                .SelectMany(p=>File.ReadAllLines(p,System.Text.Encoding.UTF8))
                                .Where(l=>l.Contains("\"mcp."))
                                .Reverse().Take(8).Reverse().ToArray();
                            if(mcpLines.Length>0)extra="\nMCP diagnostics:\n"+String.Join("\n",mcpLines);
                        }
                    } catch(Exception) {}
                    throw new Exception(call.Content+extra);
                }
                if(i==0)first=call.Content;
                else Check(first==call.Content&&first.Contains("fixture_pid"),"MCP pool reuses the same stdio process across turns with an unavailable peer");
            }
            using(var pool=new McpClientPool(Space.Local))pool.AddEnabledAsync(new McpServerConfig[0],new ToolRegistry(),timeout.Token).GetAwaiter().GetResult();
        }
    }
    sealed class TimedOnlineTransport : IModelTransport {
        public Task<TransportResult> StreamAsync(ChatRequest req,Action<StreamEvent> onEvent,CancellationToken token) {
            Thread.Sleep(20);
            return Task.FromResult(new TransportResult{Answer="hello",Usage=new TransportUsage{PromptTokens=10,CompletionTokens=10},Metrics=new TurnMetrics{TtftMs=2,TotalMs=20,GenMs=0}});
        }
    }
    static void McpFixture() {
        string line;
        while((line=Console.ReadLine())!=null) {
            var req=Store.Json().Deserialize<Map>(line);
            if(!req.ContainsKey("id"))continue;
            string method=Convert.ToString(req["method"]);object result;
            if(method=="initialize")result=new {protocolVersion="2025-06-18",capabilities=new {tools=new {}}};
            else if(method=="tools/list")result=new {tools=new[]{new {name="echo",description="Fixture echo",annotations=new {readOnlyHint=true},inputSchema=new {type="object"}}}};
            else result=new {fixture_pid=Process.GetCurrentProcess().Id,content=new[]{new {type="text",text=Store.Json().Serialize(req["params"])}}};
            Console.WriteLine(Store.Json().Serialize(new {jsonrpc="2.0",id=req["id"],result}));
        }
    }
}
