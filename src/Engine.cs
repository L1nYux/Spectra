using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Map=System.Collections.Generic.Dictionary<string,object>;

namespace L1nyux {
public sealed class Message {
    internal List<ProjectAttachment> Media;
    internal bool Historical;
    internal object[] ProviderBlocks;
    internal string ReasoningContent,ToolName;
    internal bool ToolError;
    public string role { get; set; }
    public string content { get; set; }
    public string tool_call_id {get;set;}
    public object tool_calls {get;set;}
}
public static class Engine {
    static readonly HttpClient client=new HttpClient(new HttpClientHandler {
        UseProxy=true,AllowAutoRedirect=false,UseCookies=false,UseDefaultCredentials=false
    }) { Timeout=Timeout.InfiniteTimeSpan };
    static readonly HttpClient directClient=new HttpClient(new HttpClientHandler {
        UseProxy=false,AllowAutoRedirect=false,UseCookies=false,UseDefaultCredentials=false
    }) { Timeout=Timeout.InfiniteTimeSpan };
    internal static HttpClient ClientFor(bool useSystemProxy) {return useSystemProxy?client:directClient;}
    public static Uri OnlineAddress(string endpoint,string path) {
        Uri uri;
        if(!Uri.TryCreate(endpoint.TrimEnd('/')+"/",UriKind.Absolute,out uri) || uri.Scheme!="https" || uri.UserInfo!="" || uri.Query!="" || uri.Fragment!="")
            throw new ArgumentException("请填写 HTTPS API 基础地址，例如 https://api.deepseek.com/v1。");
        return new Uri(uri,path);
    }
    public static List<Message> Messages(Workspace w,Chat chat,string draft) {
        ContextBreakdown unused;return ContextManager.Build(w,chat,draft,out unused);
    }
    public static int Tokens(string s) {
        if(String.IsNullOrEmpty(s)) return 0;
        int ascii=0,other=0;
        foreach(char c in s) { if(c<128) ascii++; else other++; }
        return (ascii+3)/4+other;
    }
    public static int Context(List<Message> messages) {
        return messages.Count==0 ? 0 : 3+messages.Sum(m=>4+Tokens(m.content));
    }
    static string Str(Map map,string key) { object v; return map!=null && map.TryGetValue(key,out v) && v!=null ? Convert.ToString(v,CultureInfo.InvariantCulture) : ""; }
    static Map Obj(Map map,string key) { object v; return map!=null && map.TryGetValue(key,out v) ? v as Map : null; }
    static IEnumerable<Map> Items(Map map,string key) {
        object v; var values=map.TryGetValue(key,out v) ? v as IEnumerable : null;
        return values==null ? Enumerable.Empty<Map>() : values.Cast<object>().OfType<Map>();
    }
    internal static Task<string> OnlineError(HttpContent content,string key,CancellationToken token) {
        return OnlineError(content,token,String.IsNullOrEmpty(key)?new string[0]:new[]{key});
    }
    internal static async Task<string> OnlineError(HttpContent content,CancellationToken token,params string[] knownSecrets) {
        if(content==null) return "";
        var bytes=new byte[4096];
        int count=0;
        try {
            using(var stream=await OnlineStreamDeadline.WaitAsync(content.ReadAsStreamAsync(),token,late=>late.Dispose()).ConfigureAwait(false)) {
                while(count<bytes.Length) {
                    token.ThrowIfCancellationRequested();
                    int read=await OnlineStreamDeadline.WaitAsync(stream.ReadAsync(bytes,count,bytes.Length-count,token),token).ConfigureAwait(false);
                    if(read==0) break;
                    count+=read;
                }
            }
            var body=Store.Json().Deserialize<Map>(Encoding.UTF8.GetString(bytes,0,count).TrimStart('\uFEFF'));
            object message;
            var error=Obj(body,"error");
            return error!=null && error.TryGetValue("message",out message) ? Diagnostics.SafeText(message as string,knownSecrets).Trim() : "";
        } catch(ArgumentException) {return "";}
        catch(InvalidOperationException) {token.ThrowIfCancellationRequested();return "";}
        catch(IOException) {token.ThrowIfCancellationRequested();return "";}
        catch(HttpRequestException) {token.ThrowIfCancellationRequested();return "";}
    }

    static List<ProjectAttachment> CopyAttachments(List<ProjectAttachment> files) {
        return (files??new List<ProjectAttachment>()).Select(a=>new ProjectAttachment {
            ProjectId=a.ProjectId,LocalFileId=a.LocalFileId,RelativePath=a.RelativePath,Content=a.Content,MediaHash=a.MediaHash,MediaBytes=a.MediaBytes}).ToList();
    }
    internal static Turn CopyTurn(Turn t) {
        if(t==null)return null;
        return new Turn {Id=t.Id,User=t.User,Answer=t.Answer,Reasoning=t.Reasoning,Input=t.Input,Output=t.Output,
            CachedInput=t.CachedInput,Estimated=t.Estimated,Model=t.Model,TimestampUtc=t.TimestampUtc,
            Attachments=CopyAttachments(t.Attachments),
            ToolSteps=(t.ToolSteps??new List<ToolStep>()).Select(s=>new ToolStep {Id=s.Id,Name=s.Name,
                ArgumentsJson=s.ArgumentsJson,Output=s.Output,IsError=s.IsError,DurationMs=s.DurationMs}).ToList(),
            Metrics=t.Metrics==null?new TurnMetrics():new TurnMetrics {TtftMs=t.Metrics.TtftMs,TotalMs=t.Metrics.TotalMs,
                TokensPerSec=t.Metrics.TokensPerSec,KvReusedTokens=t.Metrics.KvReusedTokens,PromptMs=t.Metrics.PromptMs,GenMs=t.Metrics.GenMs}};
    }
    internal static Workspace RequestSnapshot(Workspace source,Chat chat) {
        return RequestSnapshotForPreset(source,chat,null);
    }
    internal static Workspace RequestSnapshotForPreset(Workspace source,Chat chat,ProviderPreset alternative) {
        source.SyncPresets();
        var p=source.Profile;
        var copy=new Chat {Mode=chat.Mode,Id=chat.Id,ProjectId=chat.ProjectId,Draft=chat.Draft,Compaction=chat.Compaction,
            Attachments=CopyAttachments(chat.Attachments),Turns=chat.Turns.Select(turn=>ReplyVersions.ContextTurn(chat,turn)).ToList(),
            Options=chat.Options==null?new Dictionary<string,object>():Store.Json().Deserialize<Dictionary<string,object>>(Store.Json().Serialize(chat.Options))};
        copy.NextRequestExclusions.UnionWith(chat.NextRequestExclusions);
        var snapshot=new Workspace {Mode=source.Mode,Active=copy.Id,Chats=new List<Chat>{copy},
            Profile=new Profile {Model=p.Model,ModelPath=p.ModelPath,ModelDirectory=p.ModelDirectory,Endpoint=p.Endpoint,
                ProtectedKey=p.ProtectedKey,Limit=p.Limit,Jailbreak=p.Jailbreak,JailbreakProfile=p.JailbreakProfile,SendStreamOptions=p.SendStreamOptions,UseSystemProxy=p.UseSystemProxy,
                MaxTokens=p.MaxTokens,Temperature=p.Temperature,TopP=p.TopP,TopK=p.TopK,RepeatPenalty=p.RepeatPenalty,
                Threads=p.Threads,GpuLayers=p.GpuLayers,EnableThinking=p.EnableThinking,Stop=p.Stop==null?null:(string[])p.Stop.Clone()},
            Extensions=source.Extensions.Where(e=>e.Enabled).Select(e=>new Extension {Kind=e.Kind,Name=e.Name,Description=e.Description,LoadMode=e.LoadMode,ProjectId=e.ProjectId,
                Content=e.Content,Enabled=true,Transforms=e.Transforms==null?null:(string[])e.Transforms.Clone()}).ToList()};
        ProjectTemplates.ApplyLocalProfile(source,chat,snapshot.Profile);
        var preset=alternative??ProjectTemplates.TemplatePreset(source,chat)??source.ActivePreset();
        if(preset!=null) {
            snapshot.Presets.Add(Store.Json().Deserialize<ProviderPreset>(Store.Json().Serialize(preset)));
            snapshot.ActivePresetId=preset.Id;
            snapshot.SyncPresets();
        }
        ProjectTemplates.ClearModel(copy);
        snapshot.McpServers=Store.Json().Deserialize<List<McpServerConfig>>(Store.Json().Serialize(source.McpServers));
        var project=source.Projects.Find(chat.ProjectId);
        if(project!=null) {
            snapshot.Projects.Selected=project.Id;
            snapshot.Projects.Items.Add(new Project {Id=project.Id,Name=project.Name,Path=project.Path});
        }
        return snapshot;
    }
    public static Task<Turn> Send(Workspace w,Chat chat,string draft,Action<string> progress,CancellationToken token) {
        return Send(w,chat,draft,progress,null,token);
    }
    // Both callbacks in this overload receive accumulated text, preserving the legacy content contract.
    public static async Task<Turn> Send(Workspace w,Chat chat,string draft,Action<string> progress,Action<string> reasoningProgress,CancellationToken token) {
        return await Send(w,chat,draft,progress,reasoningProgress,null,null,token).ConfigureAwait(false);
    }
    public static async Task<Turn> Send(Workspace w,Chat chat,string draft,Action<string> progress,Action<string> reasoningProgress,ToolContext tools,IAgentObserver observer,CancellationToken token) {
        if(chat.Mode!=w.Mode || !w.Chats.Contains(chat))throw new InvalidOperationException("对话与当前模式不匹配。");
        w=RequestSnapshot(w,chat);chat=w.Current();
        var p=w.Profile;
        var hooks=RequestHooks(w,chat);
        var preSend=hooks.Run(HookEvent.PreSend,null,draft);
        if(preSend.Blocked)throw new InvalidOperationException(preSend.Text);
        var attachments=ContextManager.DraftFiles(w,chat).ToList();
        string conflict=ModelCapabilities.Conflict(w.Mode,w.ActivePreset(),attachments,preSend.Text);
        if(conflict!=null)throw new InvalidOperationException(conflict);
        if(String.IsNullOrWhiteSpace(preSend.Text)&&attachments.Count==0)throw new InvalidOperationException("请输入消息，或保留至少一个本轮附件。");
        ContextBreakdown breakdown=null;
        var messages=await Task.Run(()=>ContextManager.Build(w,chat,preSend.Text,out breakdown),token).ConfigureAwait(false);
        var trace=new RequestTrace {Context=breakdown};
        if(tools!=null&&ContextManager.ToolsAllowed(w,chat)) {
            tools.Hooks=hooks;
            tools.Trace=trace;tools.ProtectedModelKey=p.ProtectedKey;
            var registry=new ToolRegistry();
            try {var comfy=ComfyConfig.Load();if(comfy.Enabled(w.Mode))registry.Add(new ComfyToolProvider(comfy));}
            catch(Exception error){tools.Warnings.Add("ComfyUI："+error.Message);}
            registry.Add(new SkillTool(ContextManager.OnDemand(w,chat)));
            tools.Project=w.Projects.Find(chat.ProjectId);
            if(tools.Project!=null)registry.Add(new WorkspaceToolProvider());
            using(var pool=new McpClientPool(w.Mode)) {
                await pool.AddEnabledAsync(w.McpServers,registry,tools.Warnings,false,token).ConfigureAwait(false);
                if(registry.ListTools().Any()) {
                    var agentRequest=new ChatRequest{Messages=messages,Model=p.Model,Stop=p.Stop};
                    var resultTurn=await AgentLoop.RunAsync(Transport(w),agentRequest,registry,tools,null,observer,progress,reasoningProgress,token).ConfigureAwait(false);
                    resultTurn.Answer=hooks.Run(HookEvent.OnTurnComplete,null,resultTurn.Answer).Text;
                    if(tools.Project!=null)foreach(var check in hooks.Checks(HookEvent.OnTurnComplete,null)) {
                        var verification=await registry.ExecuteAsync(check,tools,token).ConfigureAwait(false);
                        resultTurn.ToolSteps.Add(new ToolStep{Id=check.CallId,Name=check.Name,ArgumentsJson=check.ArgumentsJson,
                            Output=verification.Content,IsError=verification.IsError,DurationMs=verification.DurationMs});
                    }
                    resultTurn.User=draft;
                    resultTurn.Trace=trace;
                    resultTurn.Attachments=attachments;
                    return resultTurn;
                }
            }
        }
        trace.Capture(new ChatRequest{Messages=messages},w.Mode==Space.Online?p.ProtectedKey:null);
        if(w.Mode==Space.Local) {
            var content=new StringBuilder();var thought=new StringBuilder();
            var localTurn=await LocalRuntime.Send(p,draft,messages.ToArray(),delta=>{content.Append(delta);if(progress!=null)progress(content.ToString());},
                delta=>{thought.Append(delta);if(reasoningProgress!=null)reasoningProgress(thought.ToString());},token).ConfigureAwait(false);
            localTurn.Answer=hooks.Run(HookEvent.OnTurnComplete,null,localTurn.Answer).Text;
            localTurn.Trace=trace;
            localTurn.Attachments=attachments;
            return localTurn;
        }
        var answer=new StringBuilder();var reasoning=new StringBuilder();
        var result=await Transport(w).StreamAsync(new ChatRequest {Messages=messages,MaxTokens=p.MaxTokens,Temperature=p.Temperature,Stop=p.Stop},
            e=>{if(e.Kind==StreamEventKind.ContentDelta) {answer.Append(e.Text);if(progress!=null)progress(answer.ToString());}
                else if(e.Kind==StreamEventKind.ReasoningDelta) {reasoning.Append(e.Text);if(reasoningProgress!=null)reasoningProgress(reasoning.ToString());}},token).ConfigureAwait(false);
        var turn=ResultTurn(result,p.Model,draft);
        turn.Answer=hooks.Run(HookEvent.OnTurnComplete,null,turn.Answer).Text;
        turn.Trace=trace;
        turn.Attachments=attachments;
        return turn;
    }
    internal static HookRunner RequestHooks(Workspace w,Chat chat) {
        return new HookRunner(w.Extensions.Where(e=>String.IsNullOrEmpty(e.ProjectId)||e.ProjectId==chat.ProjectId));
    }
    public static IModelTransport Transport(Workspace workspace) {
        var p=workspace.Profile;
        if(workspace.Mode==Space.Local)return new LocalModelTransport(p);
        var preset=workspace.ActivePreset();
        if(preset!=null && preset.Protocol=="anthropic")return new AnthropicTransport(preset);
        return new OpenAiCompatTransport(preset??new ProviderPreset {Endpoint=p.Endpoint,Model=p.Model,ProtectedKey=p.ProtectedKey,
            MaxTokens=p.MaxTokens,Temperature=p.Temperature,SendStreamOptions=p.SendStreamOptions,UseSystemProxy=p.UseSystemProxy});
    }
    static Turn ResultTurn(TransportResult result,string model,string draft) {
        if(result.Answer.Length==0 && result.Reasoning.Length==0 && result.ToolCalls.Count==0)
            throw new InvalidOperationException("模型未返回可显示的正文。请检查模型设置或上下文上限。");
        return new Turn {User=draft,Model=model,Answer=result.Answer,Reasoning=result.Reasoning,
            Input=result.Usage.PromptTokens,Output=result.Usage.CompletionTokens,CachedInput=result.Usage.CachedTokens,
            Estimated=result.Usage.Estimated,Metrics=result.Metrics};
    }
    public static async Task<Turn> ReadStream(TextReader reader,string model,string draft,int context,Action<string> progress,CancellationToken token) {
        var text=new StringBuilder();
        var result=await OpenAiCompatTransport.ReadStreamAsync(reader,context,e=>{
            if(e.Kind==StreamEventKind.ContentDelta) {text.Append(e.Text);if(progress!=null)progress(text.ToString());}
        },token).ConfigureAwait(false);
        return ResultTurn(result,model,draft);
    }
}
}
