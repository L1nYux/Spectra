using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace L1nyux {
internal sealed class ComfySubmission {
    public string Id {get;set;} public string Url {get;set;} public string PromptId {get;set;}
    public string Source {get;set;} public string ProjectId {get;set;} public string ProjectName {get;set;}
    public string ProjectPath {get;set;} public string ProjectIdentity {get;set;}
    public string ChatId {get;set;} public string CreatedUtc {get;set;}
    public string State {get;set;} public string Error {get;set;}
}
internal sealed class ComfyTaskOutput {
    public string Filename {get;set;} public string Subfolder {get;set;}
    public string Label {get{return String.IsNullOrEmpty(Subfolder)?Filename:Subfolder+"/"+Filename;}}
}
internal sealed class ComfyObservation {
    public string PromptId {get;set;} public string State {get;set;} public string Detail {get;set;}
    public DateTime CheckedUtc {get;set;} public List<ComfyTaskOutput> Outputs {get;set;}
    public DateTime? CancelRequestedUtc {get;set;} public DateTime? LastRunningUtc {get;set;}
}
internal sealed class ComfyCancellation {
    public string Url {get;set;} public string PromptId {get;set;} public string RequestedUtc {get;set;}
}
internal sealed class ComfyQueueEntry {
    public string PromptId {get;set;} public string State {get;set;}
}
internal sealed class ComfySnapshot {
    public Dictionary<string,ComfyObservation> Jobs {get;set;}
    public Dictionary<string,string> Matches {get;set;}
    public List<ComfyQueueEntry> Queue {get;set;} public List<string> History {get;set;}
}
internal sealed class ComfyTaskItem {
    internal ComfySubmission[] Submissions;
    internal ComfyObservation Status;
    internal string Id {get{return Submissions[0].Id;}}
    internal string Url {get{return Submissions[0].Url;}}
    internal string Key {get{return Url+"\n"+(Status.PromptId??"\n"+Id);}}
    internal bool Active {get{return !ComfyTaskStore.Terminal(Status.State);}}
    internal DateTime PollAfter {get{return Status.CheckedUtc.AddSeconds(Status.State=="disconnected"||Status.State=="unknown"||
        Status.State=="confirmation"||Status.State=="cancel_requested"?24:6);}}
}
internal static class ComfyTaskStore {
    static readonly Regex IdPattern=new Regex(@"\A[0-9a-f]{32}\z");
    static readonly object gate=new object();
    static string Root {get{return Path.Combine(Path.GetDirectoryName(Store.DirectoryFor(Space.Local)),"comfy-tasks");}}
    internal static string Submissions {get{return Path.Combine(Root,"submissions");}}
    internal static string Cancellations {get{return Path.Combine(Root,"cancellations");}}
    static string SnapshotPath(string id) {return Path.Combine(Root,"status",id+".json");}
    internal static bool Terminal(string state) {return state=="completed"||state=="failed"||state=="canceled";}

    internal static string ProjectIdentity(string path) {
        try {return WorkspaceToolProvider.DirectoryIdentity(GeminiRuntime.ValidateProject(path));}
        catch(ArgumentException) {return null;}
        catch(IOException) {return null;}
        catch(UnauthorizedAccessException) {return null;}
        catch(InvalidOperationException) {return null;}
    }

    internal static List<ComfyTaskItem> Read() {
        Store.CheckStoragePath(Submissions);
        var rows=new List<ComfyTaskItem>();
        if(!Directory.Exists(Submissions))return rows;
        foreach(string path in Directory.EnumerateFiles(Submissions,"*.json")) {
            string id=Path.GetFileNameWithoutExtension(path);
            if(!IdPattern.IsMatch(id))continue;
            var record=ReadRecord<ComfySubmission>(path);
            if(record==null||record.Id!=id||!(record.Source=="Local"||record.Source=="API"||record.Source=="Gemini"))continue;
            try {record.Url=ComfyConfig.ValidateUrl(record.Url);}
            catch(ArgumentException) {continue;}
            var status=ReadRecord<ComfyObservation>(SnapshotPath(id)) ?? new ComfyObservation {State=record.State,Detail=record.Error};
            if(!String.IsNullOrEmpty(record.PromptId)&&status.PromptId!=record.PromptId) {
                status=new ComfyObservation {State="submitted",PromptId=record.PromptId,Detail=record.Error};
            } else if(record.State=="failed") {
                status=new ComfyObservation {State="failed",Detail=record.Error};
            }
            rows.Add(new ComfyTaskItem {Submissions=new[]{record},Status=status});
        }
        return rows.GroupBy(row=>row.Key,StringComparer.Ordinal).Select(group=>{
            var first=group.First();
            return new ComfyTaskItem {
                Submissions=group.SelectMany(row=>row.Submissions).OrderBy(row=>row.CreatedUtc,StringComparer.Ordinal).ThenBy(row=>row.Id).ToArray(),
                Status=MergeStatus(group.Select(row=>row.Status),ReadCancellation(first.Url,first.Status.PromptId))
            };
        }).OrderByDescending(row=>row.Submissions[0].CreatedUtc,StringComparer.Ordinal).ToList();
    }

    static DateTime? ReadCancellation(string url,string promptId) {
        if(String.IsNullOrEmpty(promptId))return null;
        string key;
        using(var sha=SHA256.Create())key=BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(url+"\n"+promptId))).Replace("-","").ToLowerInvariant();
        var record=ReadRecord<ComfyCancellation>(Path.Combine(Cancellations,key+".json"));
        DateTimeOffset requested;
        return record!=null&&record.Url==url&&record.PromptId==promptId&&DateTimeOffset.TryParse(record.RequestedUtc,
            CultureInfo.InvariantCulture,DateTimeStyles.AssumeUniversal,out requested)?requested.UtcDateTime:(DateTime?)null;
    }

    static ComfyObservation MergeStatus(IEnumerable<ComfyObservation> observations,DateTime? receipt) {
        var states=observations.ToArray();
        var newest=states.OrderByDescending(state=>Terminal(state.State)).ThenByDescending(state=>state.CheckedUtc).First();
        // Keep the evidence across transient observations and across duplicate submissions of the same task.
        var cancel=states.Select(state=>state.CancelRequestedUtc??(state.State=="cancel_requested"?state.CheckedUtc:(DateTime?)null))
            .Concat(new[]{receipt}).Max();
        var running=states.Select(state=>state.State=="running"?state.CheckedUtc:state.LastRunningUtc).Max();
        if(Terminal(newest.State)||!cancel.HasValue||(running.HasValue&&running.Value>cancel.Value)) {
            return new ComfyObservation {PromptId=newest.PromptId,State=newest.State,Detail=newest.Detail,Outputs=newest.Outputs,
                CheckedUtc=newest.CheckedUtc,CancelRequestedUtc=cancel,LastRunningUtc=running};
        }
        return new ComfyObservation {PromptId=newest.PromptId,State="cancel_requested",
            Detail="ComfyUI 已接收取消请求。可刷新状态核对历史记录。",
            CheckedUtc=newest.CheckedUtc>cancel.Value?newest.CheckedUtc:cancel.Value,CancelRequestedUtc=cancel,LastRunningUtc=running};
    }

    static T ReadRecord<T>(string path) where T:class {
        try {
            Store.CheckStoragePath(path);
            using(var stream=new FileStream(Store.FileIoPath(path),FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete)) {
                Store.CheckStorageHandle(stream);
                if(stream.Length>128*1024)throw new InvalidDataException("ComfyUI 任务记录过大。");
                using(var reader=new StreamReader(stream,Encoding.UTF8))return Store.Json().Deserialize<T>(reader.ReadToEnd());
            }
        } catch(FileNotFoundException) {return null;}
        catch(DirectoryNotFoundException) {return null;}
        catch(InvalidDataException error) {Diagnostics.Log("comfy.tasks","warn",error.Message);return null;}
        catch(ArgumentException error) {Diagnostics.Log("comfy.tasks","warn",error.Message);return null;}
        catch(InvalidOperationException error) {Diagnostics.Log("comfy.tasks","warn",error.Message);return null;}
        catch(IOException error) {Diagnostics.Log("comfy.tasks","warn",error.Message);return null;}
        catch(UnauthorizedAccessException error) {Diagnostics.Log("comfy.tasks","warn",error.Message);return null;}
    }

    internal const int QueryBatchSize=8;
    internal static Task<ComfySnapshot> Query(string url,ComfyTaskItem[] tasks,bool browse,CancellationToken token) {
        var provider=new ComfyToolProvider(new ComfyConfig{Url=url});
        return provider.TaskQueryAsync<ComfySnapshot>("task_snapshot",new {
            ids=tasks.Where(task=>task.Status.PromptId!=null).Select(task=>task.Status.PromptId).ToArray(),
            markers=tasks.Where(task=>task.Status.PromptId==null).Select(task=>task.Id).ToArray(),browse
        },token);
    }

    internal static async Task<ComfySnapshot> Refresh(string url,ComfyTaskItem[] tasks,bool browse,CancellationToken token) {
        var checkedUtc=DateTime.UtcNow;
        ComfySnapshot response;
        try {
            response=await Query(url,tasks,browse,token).ConfigureAwait(false);
        } catch(ComfyConnectionException error) {
            foreach(var task in tasks)Save(task,new ComfyObservation {PromptId=task.Status.PromptId,
                State=task.Status.PromptId==null?"confirmation":"disconnected",Detail=error.Message,CheckedUtc=checkedUtc});
            throw;
        } catch(InvalidDataException error) {
            foreach(var task in tasks)Save(task,new ComfyObservation {PromptId=task.Status.PromptId,
                State=task.Status.PromptId==null?"confirmation":"unknown",Detail=error.Message,CheckedUtc=checkedUtc});
            throw;
        }
        foreach(var task in tasks) {
            string promptId=task.Status.PromptId;
            if(promptId==null)response.Matches.TryGetValue(task.Id,out promptId);
            ComfyObservation state;
            if(promptId==null||!response.Jobs.TryGetValue(promptId,out state))state=new ComfyObservation {State=promptId==null?"confirmation":"unknown",Detail=task.Status.Detail};
            state.PromptId=promptId;state.CheckedUtc=checkedUtc;
            Save(task,state);
        }
        return response;
    }

    static void Save(ComfyTaskItem task,ComfyObservation observation) {
        lock(gate) {
            string path=SnapshotPath(task.Id);
            var current=ReadRecord<ComfyObservation>(path);
            if(current!=null&&(current.CheckedUtc>observation.CheckedUtc||Terminal(current.State)))return;
            var states=new[]{observation,current,task.Status}.Where(state=>state!=null&&state.PromptId==observation.PromptId);
            var status=MergeStatus(states,ReadCancellation(task.Url,observation.PromptId));
            Store.WriteFile(path,Store.Json().Serialize(status));
        }
    }
}
}
