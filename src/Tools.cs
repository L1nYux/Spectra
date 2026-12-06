using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
namespace L1nyux {
public sealed class ToolSpec {
    public string Name {get;set;} public string Description {get;set;} public string ParametersSchemaJson {get;set;}
    public bool IsWrite {get;set;} public string Source {get;set;}
}
public sealed class ToolCallRequest {
    public string CallId {get;set;} public string Name {get;set;} public string ArgumentsJson {get;set;}
    internal bool FromHook {get;set;}
}
public sealed class ToolCallResult {
    public string CallId {get;set;} public string Name {get;set;} public string Content {get;set;}
    public bool IsError {get;set;} public long DurationMs {get;set;} public List<string> ModifiedPaths {get;set;}
    public ToolCallResult(){ModifiedPaths=new List<string>();Content="";}
}
public sealed class ToolContext {
    public Project Project {get;set;} public Space Mode {get;set;} public string ChatId {get;set;} public string TurnId {get;set;}
    public Workspace Workspace {get;set;} public PermissionMode Permission {get;set;}
    public Func<ApprovalRequest,CancellationToken,Task<ApprovalDecision>> ApprovalGate {get;set;}
    public CheckpointManager Checkpoints {get;set;}
    public HookRunner Hooks {get;set;}
    public RequestTrace Trace {get;set;}
    public string ProtectedModelKey {get;set;}
    public List<string> Warnings {get;set;}
    internal Func<CancellationToken,Task> BeforeWriteTool {get;set;}
    public ToolContext(){Permission=PermissionMode.AskBeforeWrite;Warnings=new List<string>();}
}
public interface IToolProvider {
    IEnumerable<ToolSpec> ListTools();
    Task<ToolCallResult> ExecuteAsync(ToolCallRequest request,ToolContext context,CancellationToken token);
}
public sealed class ToolRegistry {
    sealed class Entry {public IToolProvider Provider;public ToolSpec Spec;public string Original;}
    readonly Dictionary<string,Entry> entries=new Dictionary<string,Entry>(StringComparer.Ordinal);
    public void Add(IToolProvider provider) {
        var added=new Dictionary<string,Entry>(StringComparer.Ordinal);
        foreach(var original in provider.ListTools()) {
            string name=original.Source=="builtin"?original.Name:original.Source+"__"+original.Name;
            if(!System.Text.RegularExpressions.Regex.IsMatch(name??"",@"^[a-zA-Z0-9_-]{1,64}$"))throw new InvalidOperationException("工具名称不符合模型协议："+name);
            if(entries.ContainsKey(name)||added.ContainsKey(name))throw new InvalidOperationException("工具名称重复："+name);
            var spec=new ToolSpec {Name=name,Description=original.Description,ParametersSchemaJson=original.ParametersSchemaJson,IsWrite=original.IsWrite,Source=original.Source};
            added.Add(name,new Entry {Provider=provider,Spec=spec,Original=original.Name});
        }
        foreach(var pair in added)entries.Add(pair.Key,pair.Value);
    }
    public IEnumerable<ToolSpec> ListTools(){return entries.Values.Select(e=>e.Spec).OrderBy(s=>s.Name).ToArray();}
    public string ToOpenAiToolsPayload(){return Store.Json().Serialize(ListTools().Select(s=>new {type="function",function=new {name=s.Name,description=s.Description,parameters=Store.Json().DeserializeObject(s.ParametersSchemaJson)}}).ToArray());}
    public async Task<ToolCallResult> ExecuteAsync(ToolCallRequest request,ToolContext context,CancellationToken token) {
        var watch=Stopwatch.StartNew();ToolCallResult result=null;bool denied=false;
        try {
            token.ThrowIfCancellationRequested();Entry entry;
            if(!entries.TryGetValue(request.Name,out entry))throw new InvalidOperationException("未知工具："+request.Name);
            if(context.Hooks!=null) {
                var check=context.Hooks.Run(HookEvent.PreToolUse,request.Name,request.ArgumentsJson);
                if(check.Blocked){denied=true;throw new InvalidOperationException(check.Text);}
            }
            if(entry.Spec.IsWrite) {
                if(context.Permission==PermissionMode.ReadOnly){denied=true;throw new InvalidOperationException("ReadOnly 权限禁止写入和命令执行。");}
                var approval=ApprovalRequest.Create(request,context,entry.Spec);
                var decision=await Approvals.DecideAsync(approval,context,token).ConfigureAwait(false);
                if(!decision.Approved){denied=true;throw new InvalidOperationException("操作被拒绝："+decision.Reason);}
                token.ThrowIfCancellationRequested();
                if(context.BeforeWriteTool!=null)await context.BeforeWriteTool(token).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            result=await entry.Provider.ExecuteAsync(new ToolCallRequest {CallId=request.CallId,Name=entry.Original,ArgumentsJson=request.ArgumentsJson},context,token).ConfigureAwait(false);
            result.CallId=request.CallId;result.Name=request.Name;
            if(context.Hooks!=null) {
                var check=context.Hooks.Run(HookEvent.PostToolUse,request.Name,result.Content);
                result.Content=check.Text;result.IsError|=check.Blocked;
                if(!request.FromHook&&!check.Blocked&&context.Project!=null) {
                    foreach(var hook in context.Hooks.Checks(HookEvent.PostToolUse,request.Name)) {
                        var output=await ExecuteAsync(hook,context,token).ConfigureAwait(false);
                        result.Content+="\n\nHook 检查 "+(output.IsError?"失败":"通过")+":\n"+output.Content;
                        result.IsError|=output.IsError;
                    }
                }
            }
            return result;
        } catch(OperationCanceledException){throw;}
        catch(Exception e){result=new ToolCallResult {CallId=request.CallId,Name=request.Name,IsError=true,Content=Diagnostics.SafeText(e.Message)};return result;}
        finally {
            if(result!=null){result.DurationMs=watch.ElapsedMilliseconds;AuditLog.Append(context,request,result,denied);}
        }
    }
}
public sealed class McpServerConfig {
    public string Id {get;set;} public string Name {get;set;} public string Transport {get;set;}
    public string Command {get;set;} public string[] Args {get;set;} public string Url {get;set;}
    public string ProtectedHeaders {get;set;}
    public bool Enabled {get;set;} public bool AllowWrite {get;set;}
    public McpServerConfig(){Id=Guid.NewGuid().ToString("N");Name="mcp";Transport="stdio";Args=new string[0];}
}
}
