using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using L1nyux;

internal static partial class Verify {
    const BindingFlags diagnosticMembers=BindingFlags.Static|BindingFlags.Instance|BindingFlags.NonPublic;
    static Type DiagnosticType(string name) {return typeof(Engine).Assembly.GetType("L1nyux."+name,true);}

    static object DiagnosticReport(int size) {
        var labels=Enumerable.Repeat("fixture",size).ToArray();
        return Activator.CreateInstance(DiagnosticType("ConnectionDiagnosticReport"),diagnosticMembers,null,
            new object[]{"fixture",labels,labels,null},null);
    }
    static void DiagnosticRun(object report,string name,CancellationToken token,params object[] args) {
        var target=DiagnosticType("ConnectionDiagnostics").GetMethod(name,diagnosticMembers);
        Func<Task> probe=()=> (Task)target.Invoke(null,args);
        ((Task)report.GetType().GetMethod("Run",diagnosticMembers).Invoke(report,new object[]{probe,token})).GetAwaiter().GetResult();
    }
    static string[] DiagnosticStates(object report) {
        return ((Array)report.GetType().GetMethod("Snapshot",diagnosticMembers).Invoke(report,null)).Cast<object>()
            .Select(step=>step.GetType().GetField("State",diagnosticMembers).GetValue(step).ToString()).ToArray();
    }
    static string DiagnosticCopy(object report) {return (string)report.GetType().GetMethod("CopyText",diagnosticMembers).Invoke(report,null);}

    sealed class DiagnosticHandler : HttpMessageHandler {
        internal Func<HttpRequestMessage,CancellationToken,Task<HttpResponseMessage>> Reply;
        internal int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token) {
            Interlocked.Increment(ref Calls);
            return Reply(request,token);
        }
    }
    static Task<HttpResponseMessage> DiagnosticResponse(HttpStatusCode code,string text) {
        return Task.FromResult(new HttpResponseMessage(code){Content=new StringContent(text)});
    }

    static void ApiDiagnosticChecks() {
        const string key="fixture-key-wild-secret",custom="custom-header-wild-secret",body="raw-project-text-wild-secret";
        var preset=new ProviderPreset{Endpoint="https://diagnostics-fixture.invalid/private-route",Model="fixture",UseSystemProxy=true,
            ProtectedKey=Store.Encrypt(key),ProtectedHeaders=Store.Encrypt("X-Fixture-Access: "+custom)};
        var limits=Activator.CreateInstance(DiagnosticType("OnlineTimeouts"),diagnosticMembers,null,
            new object[]{TimeSpan.FromMilliseconds(300),TimeSpan.FromMilliseconds(300),TimeSpan.FromMilliseconds(300)},null);
        var handler=new DiagnosticHandler();
        using(var client=new HttpClient(handler)) {
            Func<bool,CancellationToken,object> run=(stream,token)=>{
                var result=DiagnosticReport(7);DiagnosticRun(result,"Api",token,preset,stream,result,token,client,limits);return result;
            };
            handler.Reply=(request,token)=>{
                if(request.Method!=HttpMethod.Get||!request.RequestUri.AbsolutePath.EndsWith("/models")||
                    request.Headers.Authorization.Parameter!=key||request.Headers.GetValues("X-Fixture-Access").Single()!=custom)
                    throw new InvalidOperationException("model probe did not reuse normal credentials and route");
                return DiagnosticResponse(HttpStatusCode.OK,"{\"data\":[{\"id\":\"fixture\"}]}");
            };
            var report=run(false,CancellationToken.None);
            Check(DiagnosticStates(report).SequenceEqual(new[]{"Passed","Passed","Passed","Passed","Passed","Passed","Unverified"})&&handler.Calls==1,
                "API default checks configured credentials by read-only model discovery and leaves streaming unverified");

            handler.Reply=(request,token)=>DiagnosticResponse(HttpStatusCode.Unauthorized,key+custom+body);
            report=run(false,CancellationToken.None);
            string copy=DiagnosticCopy(report);
            Check(DiagnosticStates(report)[4]=="Failed"&&copy.Contains("401")&&!new[]{key,custom,body,"X-Fixture-Access","private-route"}.Any(copy.Contains),
                "API 401 is assigned to authentication and exports no secrets, custom header, response body or endpoint");

            handler.Reply=(request,token)=>DiagnosticResponse(HttpStatusCode.ProxyAuthenticationRequired,body);
            report=run(false,CancellationToken.None);
            Check(DiagnosticStates(report)[1]=="Failed"&&DiagnosticStates(report)[2]=="Unverified","API HTTP 407 is assigned to proxy authentication");
            foreach(var network in new[]{WebExceptionStatus.NameResolutionFailure,WebExceptionStatus.TrustFailure}) {
                handler.Reply=(request,token)=>Task.FromException<HttpResponseMessage>(new HttpRequestException(body,new WebException(body,network)));
                report=run(false,CancellationToken.None);
                Check(DiagnosticStates(report)[2]=="Failed"&&DiagnosticCopy(report).Contains(network==WebExceptionStatus.TrustFailure?"TLS 握手":"DNS 无法"),
                    "API routes a typed network failure to DNS/TLS: "+network);
            }
            handler.Reply=(request,token)=>DiagnosticResponse(HttpStatusCode.NotFound,body);
            report=run(false,CancellationToken.None);
            Check(DiagnosticStates(report)[3]=="Failed"&&DiagnosticStates(report)[4]=="Pending","API wrong interface path is an HTTP failure");
            string endpoint=preset.Endpoint;preset.Endpoint="http://wrong.invalid";
            int calls=handler.Calls;report=run(false,CancellationToken.None);preset.Endpoint=endpoint;
            Check(DiagnosticStates(report)[0]=="Failed"&&handler.Calls==calls,"API rejects an invalid address before network activity");

            handler.Reply=(request,token)=>DiagnosticResponse(HttpStatusCode.OK,"{\"data\":[]}");
            report=run(false,CancellationToken.None);
            Check(DiagnosticStates(report)[5]=="Unverified"&&DiagnosticStates(report)[3]=="Passed","API model missing from a valid list is reported as partial evidence");

            foreach(bool anthropic in new[]{false,true}) {
                preset.Protocol=anthropic?"anthropic":"openai";
                handler.Reply=(request,token)=>DiagnosticResponse(HttpStatusCode.OK,StreamSetup(anthropic)+StreamText(anthropic,"ok")+StreamEnd(anthropic));
                report=run(true,CancellationToken.None);
                Check(DiagnosticStates(report).All(state=>state=="Passed"),"opt-in stream probe validates the normal "+preset.Protocol+" parser");
            }
            preset.Protocol="openai";
            var stalled=new StreamingBody(new[]{StreamSetup(false)});
            handler.Reply=(request,token)=>StreamingResponse(stalled);
            report=run(true,CancellationToken.None);
            Check(DiagnosticStates(report)[3]=="Passed"&&DiagnosticStates(report)[6]=="Failed"&&DiagnosticCopy(report).Contains("首个有效")&&stalled.Released,
                "API first-event timeout preserves HTTP evidence and closes the stalled response");

            var reading=new StreamingBody(new[]{StreamText(false,"partial")});
            handler.Reply=(request,token)=>StreamingResponse(reading);
            report=run(true,CancellationToken.None);
            Check(DiagnosticStates(report)[5]=="Passed"&&DiagnosticStates(report)[6]=="Failed"&&DiagnosticCopy(report).Contains("后续流事件"),
                "API idle timeout preserves the verified model event");

            using(var cancel=new CancellationTokenSource()) {
                var pending=new TaskCompletionSource<HttpResponseMessage>();
                handler.Reply=(request,token)=>{cancel.Cancel();return pending.Task;};
                calls=handler.Calls;report=run(false,cancel.Token);pending.TrySetCanceled();
                Check(DiagnosticStates(report).Contains("Cancelled")&&handler.Calls==calls+1,"API cancellation is distinct from timeout and sends no retry");
            }
        }
    }

    static void GeminiDiagnosticChecks(string directory) {
        string project=Path.Combine(directory,"gemini-project");Directory.CreateDirectory(project);
        const string origin="https://diagnostics-gemini.invalid";
        var cfg=new GeminiConfig{Project=project,Origin=origin,QuickTunnel=true};
        GeminiRuntime.Save(cfg,new GeminiConfig());
        string pin=Store.Decrypt(cfg.ProtectedPin),secret=Store.Decrypt(cfg.ProtectedSecret);
        using(var runtime=new GeminiRuntime())
        using(var cancel=new CancellationTokenSource(TimeSpan.FromSeconds(45)))
        using(var direct=new HttpClient(new HttpClientHandler {UseProxy=false,AllowAutoRedirect=false})) {
            runtime.Start(cfg,cancel.Token).GetAwaiter().GetResult();
            var target=typeof(GeminiRuntime).GetMethod("DiagnosticTarget",diagnosticMembers).Invoke(runtime,null);
            var handler=new DiagnosticHandler{Reply=(request,token)=>DiagnosticResponse(HttpStatusCode.OK,"{\"instance\":\"different\"}")};
            using(var edge=new HttpClient(handler)) {
                var report=DiagnosticReport(4);
                DiagnosticRun(report,"Gemini",cancel.Token,target,report,cancel.Token,direct,edge);
                Check(DiagnosticStates(report).SequenceEqual(new[]{"Passed","Failed","Passed","Unverified"})&&handler.Calls==1,
                    "packaged Gemini sees the local instance and real local OAuth/MCP challenge while rejecting wrong tunnel instance");

                handler.Reply=async(request,token)=>{
                    using(var forwarded=new HttpRequestMessage(request.Method,"http://127.0.0.1:"+runtime.LivePort+request.RequestUri.PathAndQuery)) {
                        if(request.Method==HttpMethod.Post)forwarded.Content=new StringContent(await request.Content.ReadAsStringAsync());
                        return await direct.SendAsync(forwarded,token).ConfigureAwait(false);
                    }
                };
                report=DiagnosticReport(4);
                DiagnosticRun(report,"Gemini",cancel.Token,target,report,cancel.Token,direct,edge);
                var copy=DiagnosticCopy(report);
                Check(DiagnosticStates(report).SequenceEqual(new[]{"Passed","Passed","Passed","Unverified"})&&runtime.Running&&
                    !new[]{pin,secret,origin,project}.Any(copy.Contains),
                    "injected HTTPS route corroborates bridge identity and OAuth/MCP without claiming account validation or exporting credentials");

                var forward=handler.Reply;
                handler.Reply=(request,token)=>request.Method==HttpMethod.Post?DiagnosticResponse(HttpStatusCode.OK,"{}"):forward(request,token);
                report=DiagnosticReport(4);
                DiagnosticRun(report,"Gemini",cancel.Token,target,report,cancel.Token,direct,edge);
                Check(DiagnosticStates(report).SequenceEqual(new[]{"Passed","Passed","Failed","Unverified"}),
                    "Gemini health and metadata alone cannot pass the OAuth/MCP challenge stage");
            }
        }
    }

    static void ConnectionDiagnosticChecks(string directory,string model,string comfyUrl) {
        ApiDiagnosticChecks();
        GeminiDiagnosticChecks(directory);
        var project=new Project{Id="diag-project",Name="private-project-name-fixture",Path=Path.Combine(directory,"project")};
        Directory.CreateDirectory(project.Path);
        var local=Store.Fresh(Space.Local);local.Profile.ModelPath=model;local.Projects.Items.Add(project);
        var context=new ToolContext{Mode=Space.Local,Project=project,ChatId=local.Current().Id,
            ApprovalGate=(request,token)=>Task.FromResult(new ApprovalDecision{Approved=true})};
        new ComfyConfig{Url=comfyUrl}.Save();
        string prompt=ComfyTestId(ComfyTestCall(comfyUrl,context,"comfyui_control",ComfyTestGraph("fixture-running")));
        string canceled=ComfyTestId(ComfyTestCall(comfyUrl,context,"comfyui_control",ComfyTestGraph("fixture-cancel-history")));
        Check(!ComfyTestCall(comfyUrl,context,"comfyui_control",Store.Json().Serialize(new {action="cancel",prompt_id=canceled})).IsError,
            "fixture publishes an explicit cancellation in ComfyUI history");
        var prompts=new[]{prompt,canceled};
        var before=prompts.Select(id=>ComfyStoredState(comfyUrl,id)).ToArray();
        Check(before.All(state=>state!=null),"diagnostic fixtures have persisted task states before probing");
        var report=DiagnosticReport(4);
        DiagnosticRun(report,"Comfy",CancellationToken.None,new Func<string>(()=>comfyUrl),report,CancellationToken.None);
        Check(before.SequenceEqual(prompts.Select(id=>ComfyStoredState(comfyUrl,id))),
            "ComfyUI diagnostics leave the persisted task states unchanged");
        string evidence=DiagnosticCopy(report);
        if(DiagnosticStates(report).Any(state=>state!="Passed")||!evidence.Contains("取消 1"))
            throw new InvalidOperationException("ComfyUI did not diagnose the running and canceled tasks.\n"+evidence);
        Check(true,"ComfyUI diagnoses the running task and confirms the canceled task from history");
        report=DiagnosticReport(4);
        DiagnosticRun(report,"Comfy",CancellationToken.None,new Func<string>(()=>"http://remote.invalid:8188"),report,CancellationToken.None);
        Check(DiagnosticStates(report).SequenceEqual(new[]{"Failed","Pending","Pending","Pending"}),"ComfyUI rejects a wrong address before contacting a service");

        var listener=new TcpListener(IPAddress.Loopback,0);listener.Start();
        try {
            var response=Task.Run(async()=>{
                using(var peer=await listener.AcceptTcpClientAsync().ConfigureAwait(false))
                using(var stream=peer.GetStream()) {
                    var buffer=new byte[4096];await stream.ReadAsync(buffer,0,buffer.Length).ConfigureAwait(false);
                    var bytes=System.Text.Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\n{}");
                    await stream.WriteAsync(bytes,0,bytes.Length).ConfigureAwait(false);
                }
            });
            string wrong="http://127.0.0.1:"+((IPEndPoint)listener.LocalEndpoint).Port;
            report=DiagnosticReport(4);
            DiagnosticRun(report,"Comfy",CancellationToken.None,new Func<string>(()=>wrong),report,CancellationToken.None);
            Check(response.Wait(3000)&&DiagnosticStates(report).SequenceEqual(new[]{"Passed","Passed","Failed","Pending"}),
                "a reachable non-ComfyUI HTTP service fails the interface stage only");
        } finally {listener.Stop();}
        DiagnosticWindow(directory,local,comfyUrl,prompt);
    }

    static void LiveComfyDiagnosticChecks(string file) {
        var record=Store.Json().Deserialize<System.Collections.Generic.Dictionary<string,object>>(File.ReadAllText(file));
        string url=ComfyConfig.ValidateUrl((string)record["Url"]);
        string id=Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(ComfyTaskPath());
        File.WriteAllText(Path.Combine(ComfyTaskPath(),id+".json"),Store.Json().Serialize(new {
            Id=id,Url=url,PromptId=(string)record["PromptId"],Source="Local",State="submitted"
        }));
        var report=DiagnosticReport(4);
        DiagnosticRun(report,"Comfy",CancellationToken.None,new Func<string>(()=>url),report,CancellationToken.None);
        var states=DiagnosticStates(report);
        Check(states.Take(3).All(state=>state=="Passed"),"new packaged EXE diagnoses the real ComfyUI address, reachability and system information");
        Console.WriteLine(DiagnosticCopy(report));
        Check(states[3]=="Passed","real ComfyUI returns the registered task in its original queue or history");
        Check(!Directory.Exists(Path.Combine(Path.GetDirectoryName(ComfyTaskPath()),"status")),"live diagnosis does not write a task status snapshot");
    }

    static void DiagnosticWindow(string directory,Workspace local,string comfyUrl,string prompt) {
        var app=new Application{ShutdownMode=ShutdownMode.OnExplicitShutdown};
        var window=new MainWindow(mode=>local,_=>{});
        var prior=SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(window.Dispatcher));
        try {
            window.Show();Tick();
            Click(Tree(window).OfType<Button>().Single(b=>Equals(b.Content,"诊断")));
            var dialog=window.OwnedWindows.Cast<Window>().Single(w=>w.Title=="连接诊断");
            var tabs=(TabControl)dialog.Content;
            Func<string,Button> button=text=>Tree(dialog).OfType<Button>().First(b=>Equals(b.Content,text));
            Func<string,bool> shown=text=>Tree(dialog).OfType<TextBlock>().Any(t=>t.Text.Contains(text));
            Action run=()=>Click(button(Tree(dialog).OfType<Button>().Any(b=>Equals(b.Content,"重新诊断"))?"重新诊断":"运行诊断"));
            run();
            ComfyWait(()=>shown("全部通过"),"WPF local diagnosis verifies model metadata, packaged runtime, process and protocol");
            Check(shown(local.Profile.ModelPath),"model path is visible in the local report");
            Snapshot(dialog,Path.Combine(directory,"diagnostics-local.png"));
            var export=DiagnosticReport(4);
            typeof(LocalRuntime).GetMethod("Diagnose",diagnosticMembers).Invoke(null,new object[]{local.Profile.ModelPath,export,CancellationToken.None});
            Check(!DiagnosticCopy(export).Contains(local.Profile.ModelPath),"local diagnostic export omits the visible model path");
            Click(button("复制脱敏结果"));
            if(shown("已复制脱敏结果")) {
                string clipboard=Clipboard.GetText();
                Check(clipboard.Contains("协议握手")&&!clipboard.Contains(local.Profile.ModelPath),"WPF clipboard contains the sanitized diagnostic text");
            } else {
                Check(shown("剪贴板暂不可用"),"WPF gives feedback when the clipboard is unavailable");
                Console.WriteLine("BLOCKED system clipboard readback is unavailable in this session");
            }
            local.Profile.ModelPath=Path.Combine(directory,"missing-model.gguf");
            run();
            ComfyWait(()=>shown("部分通过")&&shown("无法读取所选 GGUF"),"local retry rereads settings and retains independent engine results");

            tabs.SelectedIndex=3;Tick();
            var stalled=new TcpListener(IPAddress.Loopback,0);stalled.Start();
            try {
                var accepted=stalled.AcceptTcpClientAsync();
                new ComfyConfig{Url="http://127.0.0.1:"+((IPEndPoint)stalled.LocalEndpoint).Port}.Save();
                run();
                ComfyWait(()=>accepted.IsCompleted,"WPF ComfyUI diagnostic reaches the stalled fixture");
                using(var peer=accepted.GetAwaiter().GetResult()) {
                    Click(button("打开任务查询"));
                    ComfyWait(()=>ComfyStoredState(comfyUrl,prompt)=="running","open task center keeps querying the original active task during diagnostics");
                    Check(button("取消").IsEnabled,"WPF dispatcher responds while the connection probe is pending");
                    Click(button("取消"));
                    ComfyWait(()=>shown("已取消，保留"),"WPF cancellation leaves completed diagnostic stages visible");
                    Check(ComfyStoredState(comfyUrl,prompt)=="running","cancelling diagnostics does not cancel the original ComfyUI task");
                }
            } finally {stalled.Stop();}
            new ComfyConfig{Url=comfyUrl}.Save();
            run();
            ComfyWait(()=>shown("全部通过")&&shown("找到 2 条")&&shown("取消 1"),"WPF can retry canceled diagnostics and report confirmed task cancellation");
            dialog.Width=dialog.MinWidth;dialog.Height=dialog.MinHeight;Tick();
            Snapshot(dialog,Path.Combine(directory,"diagnostics-comfy-compact.png"));
            dialog.Close();Tick();
        } finally {window.Close();app.Shutdown();SynchronizationContext.SetSynchronizationContext(prior);}
    }
}
