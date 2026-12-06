using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
namespace L1nyux {
public sealed class ChatRun {
    public Workspace Workspace {get;set;}
    public Chat Chat {get;set;}
    public string Draft,Model,Answer="正在等待模型响应…",Reasoning="";
    public List<ProjectAttachment> Attachments;
    public readonly List<ToolStep> Steps=new List<ToolStep>();
    public CancellationTokenSource Cancellation {get;internal set;}
    public bool Queued {get;internal set;}
    internal bool StopRequested {get;private set;}
    internal bool Comparison,UsesLocal;
    internal string State,Outcome,Approval;
    internal DateTimeOffset Started=DateTimeOffset.Now,Finished;
    internal System.Windows.Window ApprovalWindow;
    internal void RequestStop(){StopRequested=true;Cancellation.Cancel();}
    internal string CancellationMessage {get{return StopRequested?"已手动停止生成。":"已达到单轮生成总时限。";}}
}
public sealed class RunCoordinator {
    readonly Dictionary<string,ChatRun> runs=new Dictionary<string,ChatRun>(StringComparer.Ordinal);
    readonly List<ChatRun> recent=new List<ChatRun>();
    readonly SemaphoreSlim local=new SemaphoreSlim(1,1);
    static string Key(Space mode,string id){return mode+":"+id;}
    public ChatRun Find(Space mode,string id){ChatRun run;runs.TryGetValue(Key(mode,id),out run);return run;}
    public bool HasActiveRuns {get{return runs.Count>0;}}
    public bool HasLocalRuns {get{return runs.Values.Any(r=>r.UsesLocal||r.Workspace.Mode==Space.Local);}}
    internal IEnumerable<ChatRun> Tasks {get{return runs.Values.OrderByDescending(run=>run.Started).Concat(recent).ToArray();}}
    public void Add(ChatRun run) {
        run.Cancellation=new CancellationTokenSource(TimeSpan.FromMinutes(15));
        runs.Add(Key(run.Workspace.Mode,run.Chat.Id),run);
    }
    public void Remove(ChatRun run) {
        runs.Remove(Key(run.Workspace.Mode,run.Chat.Id));run.Cancellation.Dispose();
    }
    internal void Finish(ChatRun run,string state,string outcome) {
        Remove(run);run.Finished=DateTimeOffset.Now;run.State=state;run.Outcome=outcome;
        run.Approval=null;run.ApprovalWindow=null;
        run.Answer=null;run.Reasoning=null;run.Attachments=null;run.Draft=null;run.Steps.Clear();
        recent.Insert(0,run);if(recent.Count>50)recent.RemoveAt(recent.Count-1);
    }
    public void StopAll(){foreach(var run in runs.Values.ToArray())run.RequestStop();}
    public async Task<T> RunAsync<T>(ChatRun run,Func<Task<T>> execute,Action entered) {
        return await RunModeAsync(run.Workspace.Mode,run,execute,entered);
    }
    internal async Task<T> RunModeAsync<T>(Space mode,ChatRun run,Func<Task<T>> execute,Action entered) {
        if(mode==Space.Online)return await execute();
        bool immediate=local.Wait(0);
        run.Queued=!immediate;
        if(!immediate)await local.WaitAsync(run.Cancellation.Token);
        try {run.Queued=false;entered();return await execute();}finally{local.Release();}
    }
}
}
