using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using L1nyux;

internal static partial class Verify {
    sealed class StreamingHandler : HttpMessageHandler {
        internal int Calls;
        internal string LastBody;
        internal Func<int,CancellationToken,Task<HttpResponseMessage>> Respond;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token) {
            LastBody=await request.Content.ReadAsStringAsync().ConfigureAwait(false);
            return await Respond(Interlocked.Increment(ref Calls),token).ConfigureAwait(false);
        }
    }

    // Deliberately ignores read cancellation. Disposing the HTTP body releases a pending read.
    sealed class StreamingBody : Stream {
        readonly string[] chunks;
        readonly int delay;
        readonly string heartbeat;
        readonly bool eof;
        readonly TaskCompletionSource<int> stop=new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly ManualResetEventSlim Waiting=new ManualResetEventSlim();
        internal int Heartbeats;
        internal bool Released {get{return stop.Task.IsCompleted;}}
        int next;
        MemoryStream current;
        internal StreamingBody(string[] chunks,int delay=0,string heartbeat=null,bool eof=false) {
            this.chunks=chunks;this.delay=delay;this.heartbeat=heartbeat;this.eof=eof;
        }
        public override bool CanRead {get{return true;}}
        public override bool CanSeek {get{return false;}}
        public override bool CanWrite {get{return false;}}
        public override long Length {get{throw new NotSupportedException();}}
        public override long Position {get{throw new NotSupportedException();}set{throw new NotSupportedException();}}
        public override int Read(byte[] data,int offset,int count){throw new NotSupportedException();}
        public override long Seek(long offset,SeekOrigin origin){throw new NotSupportedException();}
        public override void Flush(){throw new NotSupportedException();}
        public override void SetLength(long length){throw new NotSupportedException();}
        public override void Write(byte[] data,int offset,int count){throw new NotSupportedException();}
        public override async Task<int> ReadAsync(byte[] data,int offset,int count,CancellationToken token) {
            if(current==null||current.Position==current.Length) {
                string chunk;
                if(next<chunks.Length)chunk=chunks[next];
                else if(heartbeat!=null){chunk=heartbeat;Interlocked.Increment(ref Heartbeats);}
                else if(eof)return 0;
                else {Waiting.Set();return await stop.Task.ConfigureAwait(false);}
                if(next++>0&&delay>0)await Task.Delay(delay).ConfigureAwait(false);
                if(Released)return 0;
                current=new MemoryStream(Encoding.UTF8.GetBytes(chunk));
            }
            return current.Read(data,offset,count);
        }
        protected override void Dispose(bool disposing) {if(disposing)stop.TrySetResult(0);base.Dispose(disposing);}
    }

    static Task<HttpResponseMessage> StreamingResponse(Stream body) {
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new StreamContent(body)});
    }

    static IModelTransport TimedTransport(bool anthropic,HttpClient client,int headers=220,int first=450,int idle=350) {
        var type=typeof(Engine).Assembly.GetType("L1nyux.OnlineTimeouts",true);
        const BindingFlags constructor=BindingFlags.Instance|BindingFlags.NonPublic;
        var limits=Activator.CreateInstance(type,constructor,null,new object[]{TimeSpan.FromMilliseconds(headers),TimeSpan.FromMilliseconds(first),TimeSpan.FromMilliseconds(idle)},null);
        return (IModelTransport)Activator.CreateInstance(anthropic?typeof(AnthropicTransport):typeof(OpenAiCompatTransport),constructor,null,
            new object[]{new ProviderPreset{Endpoint="https://stream.invalid/v1",Model="stream-fixture"},client,limits},null);
    }

    static void StreamingFailure(Task<TransportResult> request,string failure) {
        var winner=Task.WhenAny(request,Task.Delay(5000)).GetAwaiter().GetResult();
        if(winner!=request)throw new TimeoutException("stream fixture did not complete: "+failure);
        try {request.GetAwaiter().GetResult();}
        catch(OperationCanceledException){if(failure=="CallerCancelled")return;throw;}
        catch(IOException error) {
            var property=error.GetType().GetProperty("Failure",BindingFlags.Instance|BindingFlags.NonPublic);
            if(property!=null&&property.GetValue(error,null).ToString()==failure)return;
            throw;
        }
        throw new Exception("expected stream failure: "+failure);
    }

    static string StreamSetup(bool anthropic) {
        return anthropic?Frame(new {type="message_start",message=new {usage=new {input_tokens=17,cache_creation_input_tokens=3,cache_read_input_tokens=5,output_tokens=0}}})+
            Frame(new {type="content_block_start",index=0,content_block=new {type="text",text=""}}):Frame(new {choices=new[]{new {delta=new {role="assistant"}}}});
    }
    static string StreamText(bool anthropic,string text,int index=0) {
        return anthropic?Frame(new {type="content_block_delta",index=index,delta=new {type="text_delta",text=text}}):
            Frame(new {choices=new[]{new {delta=new {content=text}}}});
    }
    static string StreamEnd(bool anthropic) {
        return anthropic?Frame(new {type="content_block_stop",index=0})+Frame(new {type="message_delta",delta=new {stop_reason="end_turn"},usage=new {output_tokens=7}})+
            Frame(new {type="message_stop"}):Frame(new {choices=new int[0],usage=new {prompt_tokens=25,completion_tokens=7,prompt_tokens_details=new {cached_tokens=5}}})+"data: [DONE]\n\n";
    }
    static string[] StreamTool(bool anthropic,string name,string arguments) {
        int split=arguments.Length/2;
        string start=arguments.Substring(0,split),end=arguments.Substring(split);
        if(anthropic)return new[]{StreamSetup(true)+StreamText(true,"before tool ")+Frame(new {type="content_block_stop",index=0})+
            Frame(new {type="content_block_start",index=1,content_block=new {type="tool_use",id="call_stream",name=name,input=new {}}})+
            Frame(new {type="content_block_delta",index=1,delta=new {type="input_json_delta",partial_json=start}}),
            Frame(new {type="content_block_delta",index=1,delta=new {type="input_json_delta",partial_json=end}})+
            Frame(new {type="content_block_stop",index=1})+Frame(new {type="message_delta",delta=new {stop_reason="tool_use"},usage=new {output_tokens=7}})+
            Frame(new {type="message_stop"})};
        return new[]{StreamText(false,"before tool ")+Frame(new {choices=new[]{new {delta=new {tool_calls=new[]{new {index=0,id="call_stream",function=new {name=name,arguments=start}}}}}}}),
            Frame(new {choices=new[]{new {delta=new {tool_calls=new[]{new {index=0,function=new {arguments=end}}}},finish_reason="tool_calls"}}})+StreamEnd(false)};
    }

    static void StreamingCases() {
        foreach(bool anthropic in new[]{false,true}) {
            string name=anthropic?"Anthropic":"OpenAI compatible";
            string heartbeat=anthropic?"event: ping\n"+Frame(new {type="ping"}):": keepalive\r\n\r\n"+Frame(new {choices=new int[0]});
            var input=new ChatRequest{Messages=new[]{new Message{role="user",content="fixture"}}};
            var lateHeaders=new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            var handler=new StreamingHandler{Respond=(n,ct)=>lateHeaders.Task};
            using(var client=new HttpClient(handler)) {
                StreamingFailure(TimedTransport(anthropic,client).StreamAsync(input,null,CancellationToken.None),"ResponseHeadersTimeout");
                var lateBody=new StreamingBody(new string[0]);lateHeaders.SetResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new StreamContent(lateBody)});
                Check(handler.Calls==1&&SpinWait.SpinUntil(()=>lateBody.Released,3000),name+" header timeout releases the request and disposes late responses");
            }
            var waitingHeaders=new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            handler=new StreamingHandler{Respond=(n,ct)=>waitingHeaders.Task};
            using(var client=new HttpClient(handler))using(var cancel=new CancellationTokenSource()) {
                var request=TimedTransport(anthropic,client,headers:4000).StreamAsync(input,null,cancel.Token);
                if(!SpinWait.SpinUntil(()=>handler.Calls==1,3000))throw new TimeoutException("fixture never waited for headers");
                cancel.Cancel();StreamingFailure(request,"CallerCancelled");waitingHeaders.SetCanceled();
                Check(handler.Calls==1,name+" manual cancellation while waiting for headers sends no retry");
            }
            handler=new StreamingHandler{Respond=(n,ct)=>Task.FromException<HttpResponseMessage>(new HttpRequestException("fixture reset"))};
            using(var client=new HttpClient(handler)) {
                StreamingFailure(TimedTransport(anthropic,client,headers:3000).StreamAsync(input,null,CancellationToken.None),"ConnectionFailed");
                Check(handler.Calls==3,name+" connection errors keep bounded transient retries and report connection failure");
            }
            handler=new StreamingHandler{Respond=(n,ct)=>n==1?Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)):
                StreamingResponse(new StreamingBody(new[]{StreamSetup(anthropic)+StreamText(anthropic,"ok")+StreamEnd(anthropic)}))};
            using(var client=new HttpClient(handler)) {
                var reply=TimedTransport(anthropic,client).StreamAsync(input,null,CancellationToken.None).GetAwaiter().GetResult();
                Check(handler.Calls==2&&reply.Answer=="ok"&&reply.Metrics.TotalMs>=220,name+" retry backoff does not consume the next attempt's header deadline");
            }
            var heartbeats=new StreamingBody(new[]{StreamSetup(anthropic)},35,heartbeat);
            handler=new StreamingHandler{Respond=(n,ct)=>StreamingResponse(heartbeats)};
            using(var client=new HttpClient(handler)) {
                StreamingFailure(TimedTransport(anthropic,client).StreamAsync(input,null,CancellationToken.None),"FirstEventTimeout");
                Check(heartbeats.Heartbeats>=2&&heartbeats.Released&&handler.Calls==1,name+" setup frames and continuing heartbeats do not satisfy the first-event deadline");
            }
            var stalled=new StreamingBody(new[]{StreamSetup(anthropic)+StreamText(anthropic,"partial")},35,heartbeat);
            handler=new StreamingHandler{Respond=(n,ct)=>StreamingResponse(stalled)};
            var events=new List<StreamEvent>();
            using(var client=new HttpClient(handler)) {
                StreamingFailure(TimedTransport(anthropic,client).StreamAsync(input,events.Add,CancellationToken.None),"IdleTimeout");
                Check(events.Any(e=>e.Kind==StreamEventKind.ContentDelta&&e.Text=="partial")&&events.All(e=>e.Kind!=StreamEventKind.Done)&&
                    stalled.Heartbeats>=2&&stalled.Released&&handler.Calls==1,name+" mid-stream timeout retains delivered content and never replays the response");
            }
            var chunks=new[]{StreamSetup(anthropic)}.Concat(Enumerable.Repeat(StreamText(anthropic,"slow "),6)).Concat(new[]{StreamEnd(anthropic)}).ToArray();
            var slow=new StreamingBody(chunks,110);
            handler=new StreamingHandler{Respond=(n,ct)=>StreamingResponse(slow)};
            using(var client=new HttpClient(handler)) {
                var reply=TimedTransport(anthropic,client).StreamAsync(input,null,CancellationToken.None).GetAwaiter().GetResult();
                Check(reply.Answer==String.Concat(Enumerable.Repeat("slow ",6))&&reply.Metrics.TotalMs>=650&&reply.Metrics.TtftMs>0&&
                    reply.Usage.PromptTokens==25&&reply.Usage.CompletionTokens==7&&reply.Usage.CachedTokens==5&&!reply.Usage.Estimated,
                    name+" slow progressing stream exceeds each body interval and preserves exact usage");
            }
            var blocked=new StreamingBody(new[]{StreamSetup(anthropic)+StreamText(anthropic,"before cancel")});
            handler=new StreamingHandler{Respond=(n,ct)=>StreamingResponse(blocked)};
            using(var client=new HttpClient(handler))using(var cancel=new CancellationTokenSource()) {
                events.Clear();
                var request=TimedTransport(anthropic,client,idle:4000).StreamAsync(input,events.Add,cancel.Token);
                Check(blocked.Waiting.Wait(3000),name+" fixture reached a blocked body read");
                var clock=Stopwatch.StartNew();cancel.Cancel();
                StreamingFailure(request,"CallerCancelled");
                Check(clock.ElapsedMilliseconds<2000&&blocked.Released&&handler.Calls==1&&events.Any(e=>e.Text=="before cancel"),
                    name+" caller cancellation releases a non-cooperative read and retains delivered content");
            }
            var tool=StreamTool(anthropic,"fixture_tool","{\"path\":\"fixture.txt\"}");
            handler=new StreamingHandler{Respond=(n,ct)=>StreamingResponse(new StreamingBody(n==1?new[]{tool[0]}:tool,eof:true))};
            using(var client=new HttpClient(handler)) {
                events.Clear();
                var transport=TimedTransport(anthropic,client);
                StreamingFailure(transport.StreamAsync(input,events.Add,CancellationToken.None),"StreamInterrupted");
                Check(handler.Calls==1&&events.Any(e=>e.Kind==StreamEventKind.ToolCallDelta)&&events.All(e=>e.Kind!=StreamEventKind.Done),
                    name+" premature EOF surfaces interruption without finalizing a partial tool call");
                events.Clear();
                var reply=transport.StreamAsync(input,events.Add,CancellationToken.None).GetAwaiter().GetResult();
                Check(reply.ToolCalls.Count==1&&reply.ToolCalls[0].Id=="call_stream"&&reply.ToolCalls[0].Name=="fixture_tool"&&
                    reply.ToolCalls[0].ArgumentsJson=="{\"path\":\"fixture.txt\"}"&&reply.Usage.PromptTokens==25&&reply.Usage.CompletionTokens==7&&
                    events.Last().Kind==StreamEventKind.Done,name+" completed tool arguments, final event and usage survive streaming");
            }
        }
    }

    static void StreamingRetryUi(string dir,bool anthropic) {
        string name=anthropic?"Anthropic":"OpenAI compatible";
        string fixture=Path.Combine(dir,anthropic?"anthropic":"openai");
        var rootField=typeof(Store).GetField("RootOverride",BindingFlags.NonPublic|BindingFlags.Static);
        var clientField=typeof(Engine).GetField("client",BindingFlags.NonPublic|BindingFlags.Static);
        object previousRoot=rootField.GetValue(null),previousClient=clientField.GetValue(null);
        var previousContext=SynchronizationContext.Current;
        MainWindow window=null;
        RunCoordinator coordinator=null;
        var followup=new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        string[] tool=StreamTool(anthropic,"file_write","{\"path\":\"effect.txt\",\"content\":\"fixture output\",\"revision\":\"new\"}");
        var handler=new StreamingHandler{Respond=(n,ct)=>{
            if(n==1)return StreamingResponse(new StreamingBody(tool));
            if(n==2)return followup.Task;
            if(n==3)return StreamingResponse(new StreamingBody(new string[0],eof:true));
            return StreamingResponse(new StreamingBody(new[]{StreamSetup(anthropic)+StreamText(anthropic,"retried")+StreamEnd(anthropic)}));
        }};
        using(var http=new HttpClient(handler))try {
            rootField.SetValue(null,Path.Combine(fixture,"store"));clientField.SetValue(null,http);
            var workspace=Store.Fresh(Space.Online);
            workspace.Profile.Model="stream-ui-fixture";workspace.Profile.Endpoint="https://stream.invalid/v1";
            if(anthropic)workspace.ActivePreset().Protocol="anthropic";
            var project=workspace.Projects.Add("stream project",Directory.CreateDirectory(Path.Combine(fixture,"project")).FullName);
            var source=workspace.Current();source.ProjectId=project.Id;source.Draft="streaming request";
            string metadata=Path.Combine(Store.DirectoryFor(Space.Online),"chats",source.Id+".meta.json");
            string effect=Path.Combine(project.Path,"effect.txt");
            Store.Save(workspace);
            window=new MainWindow(Store.Load,Store.Save,Space.Online);window.Show();Tick();
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(window.Dispatcher));
            const BindingFlags instance=BindingFlags.NonPublic|BindingFlags.Instance;
            coordinator=(RunCoordinator)typeof(MainWindow).GetField("runs",instance).GetValue(window);
            var send=typeof(MainWindow).GetMethod("SendChat",instance);
            send.Invoke(window,null);
            Func<Window> approval=()=>window.OwnedWindows.Cast<Window>().FirstOrDefault(dialog=>dialog.Title=="操作审批");
            Until(()=>approval()!=null);
            Check(!File.Exists(effect)&&File.ReadAllText(metadata).Contains("\"ToolEffectsPossible\":false"),name+" write fixture waits for explicit approval without marking tool effects");
            Click(Tree(approval()).OfType<Button>().Single(button=>Equals(button.Content,"允许一次")));
            Until(()=>handler.Calls==2);
            Check(File.ReadAllText(effect)=="fixture output"&&File.ReadAllText(metadata).Contains("\"ToolEffectsPossible\":true"),
                name+" approved tool effect is recorded in pending recovery before the follow-up request");
            Check(handler.LastBody.Contains(anthropic?"tool_result":"tool_call_id"),name+" follow-up sends tool results in the provider protocol");
            var composer=(TextBox)typeof(MainWindow).GetField("composer",instance).GetValue(window);
            composer.Text="separate next draft";
            string thought=anthropic?Frame(new {type="content_block_stop",index=0})+
                Frame(new {type="content_block_start",index=1,content_block=new {type="thinking",thinking="partial thought"}}):
                Frame(new {choices=new[]{new {delta=new {reasoning_content="partial thought"}}}});
            var partial=new StreamingBody(new[]{StreamSetup(anthropic)+StreamText(anthropic,"partial after tool")+thought},eof:!anthropic);
            followup.SetResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new StreamContent(partial)});
            if(anthropic) {
                Until(()=>partial.Waiting.IsSet);
                Click(Tree(window).OfType<Button>().First(button=>Equals(button.Content,"停止生成")));
            }
            Until(()=>!coordinator.HasActiveRuns);
            var reloaded=Store.Load(Space.Online).Current();
            var retryList=(System.Collections.IList)typeof(Chat).GetProperty("Retries",instance).GetValue(reloaded,null);
            var recoveredInput=(Turn)retryList[0].GetType().GetProperty("Input").GetValue(retryList[0],null);
            Check(reloaded.Turns.Count==0&&reloaded.Pending==null&&reloaded.Draft=="separate next draft"&&
                recoveredInput.Answer.Contains("partial after tool")&&recoveredInput.Reasoning=="partial thought"&&
                File.ReadAllText(metadata).Contains(anthropic?"已手动停止生成":"回复流提前断开"),name+" interrupted UI run saves the partial reply, failure and next draft across reload");
            var reply=Tree(window).OfType<Expander>().Single(expander=>Equals(expander.Header,"已收到的回复"));
            var reason=Tree(window).OfType<Expander>().Single(expander=>Equals(expander.Header,"已收到的思考内容"));
            Check(((TextBox)reply.Content).Text.Contains("before tool")&&((TextBox)reply.Content).Text.Contains("partial after tool")&&
                ((TextBox)reason.Content).Text=="partial thought"&&Tree(window).OfType<TextBlock>().Any(x=>x.Text.Contains("可能已修改文件"))&&handler.Calls==2,
                name+" retry card shows the saved reply, reasoning and side-effect warning without a new request");
            Click(Tree(window).OfType<Button>().Single(button=>Equals(button.Content,"重试")));
            Until(()=>!coordinator.HasActiveRuns);
            Check(handler.Calls==3&&handler.LastBody.Contains("streaming request")&&!handler.LastBody.Contains("partial after tool")&&
                Tree(window).OfType<Expander>().Any(expander=>Equals(expander.Header,"已收到的回复"))&&File.ReadAllText(metadata).Contains("\"ToolEffectsPossible\":true"),
                name+" unsuccessful explicit retry preserves previous text and effect warning and sends the original input alone");
            Click(Tree(window).OfType<Button>().Single(button=>Equals(button.Content,"重试")));
            Until(()=>!coordinator.HasActiveRuns);
            reloaded=Store.Load(Space.Online).Current();
            Check(handler.Calls==4&&reloaded.Turns.Single().Answer=="retried"&&reloaded.Draft=="separate next draft"&&
                !Tree(window).OfType<Button>().Any(button=>Equals(button.Content,"重试")),name+" successful explicit retry saves one complete turn and clears the card");
        } finally {
            if(window!=null) {
                if(coordinator!=null&&coordinator.HasActiveRuns) {
                    coordinator.StopAll();followup.TrySetCanceled();Until(()=>!coordinator.HasActiveRuns);
                }
                window.Close();
            }
            rootField.SetValue(null,previousRoot);clientField.SetValue(null,previousClient);
            SynchronizationContext.SetSynchronizationContext(previousContext);
        }
    }
}
