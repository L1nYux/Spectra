using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
namespace L1nyux {
public enum PermissionMode { ReadOnly, AskBeforeWrite, AutoApproveWorkspace }
public sealed class ApprovalDecision {public bool Approved {get;set;} public string Reason {get;set;} public bool AllowSession {get;set;}}
public sealed class ApprovalRequest {
    public string Id {get;set;} public string Tool {get;set;} public string Summary {get;set;} public string Detail {get;set;}
    public string Diff {get;set;} public bool WorkspaceEdit {get;set;}
    public static ApprovalRequest Create(ToolCallRequest call,ToolContext ctx,ToolSpec spec) {
        if(spec.Source=="builtin"&&call.Name=="comfyui_control")ComfyToolProvider.PrepareApproval(call,ctx);
        var request=new ApprovalRequest {Id=Guid.NewGuid().ToString("N"),Tool=call.Name,Summary=call.Name,Detail=call.ArgumentsJson,Diff=""};
        if(spec.Source=="builtin"&&call.Name=="comfyui_control"&&WorkspaceToolProvider.Arg(WorkspaceToolProvider.Arguments(call),"action")=="interrupt") {
            request.Summary="ComfyUI · 全局中断";
            request.Detail="停止当前连接上正在执行的任务，包括其他客户端提交的任务。";
        }
        if(spec.Source=="builtin"&&call.Name=="command_run") {
            var args=WorkspaceToolProvider.Arguments(call);
            args["executable"]=Commands.ResolveExecutable(WorkspaceToolProvider.Arg(args,"executable"));
            args["cwd"]=GeminiRuntime.ValidateProject(ctx.Project.Path);
            call.ArgumentsJson=Store.Json().Serialize(args);request.Detail=call.ArgumentsJson;
        }
        if(spec.Source=="builtin" && new[]{"file_write","file_edit","file_delete","file_move"}.Contains(call.Name)) {
            var a=WorkspaceToolProvider.Arguments(call);string path=WorkspaceToolProvider.Arg(a,"path");
            string full=WorkspaceToolProvider.Resolve(ctx.Project,path,true),old=File.Exists(full)?Encoding.UTF8.GetString(WorkspaceToolProvider.Bytes(full)).TrimStart('\uFEFF'):"";
            string next=WorkspaceToolProvider.Arg(a,"content");
            if(call.Name=="file_edit") {string find=WorkspaceToolProvider.Arg(a,"old_text");if(find.Length==0||old.IndexOf(find,StringComparison.Ordinal)<0||old.IndexOf(find,StringComparison.Ordinal)!=old.LastIndexOf(find,StringComparison.Ordinal))throw new IOException("old_text 必须唯一匹配。");next=old.Replace(find,WorkspaceToolProvider.Arg(a,"new_text"));}
            request.Diff=call.Name=="file_move"?"--- "+path+"\n+++ "+WorkspaceToolProvider.Arg(a,"destination"):UnifiedDiff.Compute(old,next);
            request.Summary=call.Name+" · "+path;request.WorkspaceEdit=call.Name=="file_write"||call.Name=="file_edit";
        }
        return request;
    }
}
public static class Approvals {
    public static Task<ApprovalDecision> DecideAsync(ApprovalRequest request,ToolContext context,CancellationToken token) {
        token.ThrowIfCancellationRequested();
        if(context.Permission==PermissionMode.ReadOnly)return Task.FromResult(new ApprovalDecision {Reason="ReadOnly 权限禁止写入和命令执行。"});
        if(context.Permission==PermissionMode.AutoApproveWorkspace&&request.WorkspaceEdit)return Task.FromResult(new ApprovalDecision {Approved=true});
        if(context.ApprovalGate==null)return Task.FromResult(new ApprovalDecision {Reason="需要用户审批，当前没有审批界面。"});
        return context.ApprovalGate(request,token);
    }
}
public static class UnifiedDiff {
    public static string Compute(string oldText,string newText) {
        if(oldText==newText)return "";
        var a=Lines(oldText);var b=Lines(newText);
        // Bound quadratic memory; large files use a full replacement hunk.
        var lines=new List<string>();
        if((long)a.Length*b.Length<=2000000) {
            var lengths=new int[a.Length+1,b.Length+1];
            for(int i=a.Length-1;i>=0;i--)for(int j=b.Length-1;j>=0;j--)lengths[i,j]=a[i]==b[j]?lengths[i+1,j+1]+1:Math.Max(lengths[i+1,j],lengths[i,j+1]);
            int x=0,y=0;while(x<a.Length||y<b.Length) {
                if(x<a.Length&&y<b.Length&&a[x]==b[y]){lines.Add(" "+a[x]);x++;y++;}
                else if(y<b.Length&&(x==a.Length||lengths[x,y+1]>=lengths[x+1,y]))lines.Add("+"+b[y++]);
                else lines.Add("-"+a[x++]);
            }
        } else {lines.AddRange(a.Select(s=>"-"+s));lines.AddRange(b.Select(s=>"+"+s));}
        var ranges=new List<int[]>();for(int i=0;i<lines.Count;i++)if(lines[i][0]!=' ') {
            int start=Math.Max(0,i-3),end=Math.Min(lines.Count,i+4);
            if(ranges.Count>0&&ranges[ranges.Count-1][1]>=start)ranges[ranges.Count-1][1]=end;else ranges.Add(new[]{start,end});
        }
        var result=new StringBuilder("--- before\n+++ after\n");
        foreach(var range in ranges) {
            int oldStart=1+lines.Take(range[0]).Count(s=>s[0]!='+'),newStart=1+lines.Take(range[0]).Count(s=>s[0]!='-');
            var part=lines.Skip(range[0]).Take(range[1]-range[0]).ToArray();
            result.AppendFormat("@@ -{0},{1} +{2},{3} @@\n",oldStart,part.Count(s=>s[0]!='+'),newStart,part.Count(s=>s[0]!='-'));
            foreach(var line in part)result.AppendLine(line);
        }
        return result.ToString();
    }
    static string[] Lines(string text) {
        if(String.IsNullOrEmpty(text))return new string[0];
        string normalized=text.Replace("\r\n","\n");
        if(normalized.EndsWith("\n",StringComparison.Ordinal))normalized=normalized.Substring(0,normalized.Length-1);
        return normalized.Split('\n');
    }
}
public static class AuditLog {
    static readonly object gate=new object();
    public static string PathFor(Space mode){return Path.Combine(Store.DirectoryFor(mode),"audit.jsonl");}
    public static void Append(ToolContext ctx,ToolCallRequest request,ToolCallResult result,bool denied=false) {
        try {var record=new {ts=DateTime.UtcNow.ToString("o"),chat_id=ctx.ChatId,turn_id=ctx.TurnId,tool=request.Name,project_id=ctx.Project==null?null:ctx.Project.Id,
            project_name=ctx.Project==null?null:ctx.Project.Name,path=result.ModifiedPaths,status=denied?"denied":result.IsError?"error":"ok",summary=Diagnostics.SafeText(result.IsError?result.Content:request.Name),duration_ms=result.DurationMs};
            lock(gate){
                string path=PathFor(ctx.Mode);Store.CheckStoragePath(path);
                Directory.CreateDirectory(Store.DirectoryFor(ctx.Mode));
                if(File.Exists(path)&&new FileInfo(path).Length>=1024*1024) {
                    string prior=path+".1";Store.CheckStoragePath(prior);
                    if(File.Exists(prior))File.Replace(path,prior,null);else File.Move(path,prior);
                }
                using(var f=new FileStream(path,FileMode.Append,FileAccess.Write,FileShare.Read)) {
                    Store.CheckStorageHandle(f);
                    using(var writer=new StreamWriter(f,new UTF8Encoding(false))) {
                        writer.WriteLine(Store.Json().Serialize(record));writer.Flush();f.Flush(true);
                    }
                }
            }
        }catch(Exception e){Diagnostics.Log("audit","error",e.Message);}
    }
}
}
