using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
namespace L1nyux {
public sealed class CheckpointFile {
    public string Path {get;set;} public string Backup {get;set;} public string BeforeHash {get;set;} public string AfterHash {get;set;} public bool WasNew {get;set;}
    public bool? Applied {get;set;}
}
public sealed class CheckpointConflictException : IOException {
    public CheckpointConflictException(string path):base("文件已被其他操作修改："+path){}
}
public sealed class CheckpointManager {
    readonly ToolContext ctx;readonly string directory;readonly List<CheckpointFile> files=new List<CheckpointFile>();bool emitted;
    public string Id {get;private set;}
    public bool HasChanges {get{return files.Count>0;}}
    public CheckpointManager(ToolContext context) {
        ctx=context;Id=context.TurnId??Guid.NewGuid().ToString("N");
        Guid parsed;if(!Guid.TryParseExact(Id,"N",out parsed)||!Guid.TryParseExact(ctx.ChatId,"N",out parsed))throw new ArgumentException("Checkpoint 标识无效。");
        directory=Path.Combine(Store.DirectoryFor(ctx.Mode),"checkpoints",ctx.ChatId,Id);
    }
    internal CheckpointManager(Project project,string approvedDirectory) {
        directory=LocalRuntime.ValidateLocalPath(approvedDirectory);Id=Path.GetFileName(directory);
        Guid parsed;if(!Guid.TryParseExact(Id,"N",out parsed))throw new IOException("Checkpoint 标识无效。");
        ctx=new ToolContext{Project=project};
    }
    public void CaptureBeforeWrite(string relative) {
        if(files.Any(f=>String.Equals(f.Path,relative,StringComparison.OrdinalIgnoreCase)))return;
        string path=WorkspaceToolProvider.Resolve(ctx.Project,relative,true);bool exists=File.Exists(path);
        byte[] data=exists?WorkspaceToolProvider.Bytes(path):new byte[0];
        Directory.CreateDirectory(directory);string backup=files.Count+".bin";
        WorkspaceToolProvider.AtomicBytes(Path.Combine(directory,backup),data);
        files.Add(new CheckpointFile {Path=relative,Backup=backup,BeforeHash=WorkspaceToolProvider.Hash(data),WasNew=!exists,Applied=false});Save();
        if(!emitted&&ctx.Workspace!=null){Store.AppendChatEvent(ctx.Workspace,ctx.ChatId,new ChatEvent {Type="checkpoint",Id=Guid.NewGuid().ToString("N"),TimestampUtc=DateTime.UtcNow.ToString("o"),Payload=new Dictionary<string,object>{{"checkpoint_id",Id},{"turn_id",ctx.TurnId},{"project_id",ctx.Project.Id}}});emitted=true;}
    }
    void Save(){Store.WriteFile(Path.Combine(directory,"manifest.json"),Store.Json().Serialize(new {checkpoint_id=Id,project_id=ctx.Project.Id,created_at=DateTime.UtcNow.ToString("o"),files=files}));}
    static Dictionary<string,object> ReadManifest(string directory) {
        string path=Path.Combine(directory,"manifest.json");
        Store.CheckStoragePath(path);
        return Store.Json().Deserialize<Dictionary<string,object>>(File.ReadAllText(path));
    }
    internal static CheckpointManager Find(Workspace w,Chat chat,string id) {
        Guid parsed;
        if(!Guid.TryParseExact(chat.Id,"N",out parsed)||!Guid.TryParseExact(id,"N",out parsed))return null;
        string directory=Path.Combine(Store.DirectoryFor(w.Mode),"checkpoints",chat.Id,id);
        if(!File.Exists(Path.Combine(directory,"manifest.json")))return null;
        try {
            var manifest=ReadManifest(directory);
            object projectId;
            if(manifest==null||!manifest.TryGetValue("project_id",out projectId))return null;
            var project=w.Projects.Find(Convert.ToString(projectId));
            if(project==null)return null;
            var checkpoint=new CheckpointManager(project,directory);
            checkpoint.Load(manifest);
            return checkpoint;
        } catch(IOException){return null;}catch(UnauthorizedAccessException){return null;}
        catch(ArgumentException){return null;}catch(InvalidDataException){return null;}
        catch(InvalidOperationException){return null;}catch(KeyNotFoundException){return null;}
    }
    internal static IEnumerable<CheckpointManager> Interrupted(Workspace w,Chat chat) {
        Guid parsed;
        if(!Guid.TryParseExact(chat.Id,"N",out parsed))yield break;
        string root=Path.Combine(Store.DirectoryFor(w.Mode),"checkpoints",chat.Id);
        if(!Directory.Exists(root))yield break;
        string[] candidates;
        try {Store.CheckStoragePath(root);candidates=Directory.GetDirectories(root);}
        catch(IOException){yield break;}catch(UnauthorizedAccessException){yield break;}catch(InvalidDataException){yield break;}
        string pending=chat.Pending==null?null:chat.Pending.Id;
        var completed=new HashSet<string>(chat.Turns.Select(t=>t.Id),StringComparer.OrdinalIgnoreCase);
        foreach(string directory in candidates.OrderByDescending(Directory.GetLastWriteTimeUtc)) {
            string id=Path.GetFileName(directory);
            if(String.Equals(id,pending,StringComparison.OrdinalIgnoreCase)||completed.Contains(id)||File.Exists(Path.Combine(directory,"resolved.txt")))continue;
            var checkpoint=Find(w,chat,id);
            if(checkpoint!=null) {
                checkpoint.files.RemoveAll(checkpoint.IsUnchangedCapture);
                if(checkpoint.HasChanges)yield return checkpoint;
            }
        }
    }
    bool IsUnchangedCapture(CheckpointFile file) {
        if(file.Applied!=false)return false;
        try {
            string path=WorkspaceToolProvider.Resolve(ctx.Project,file.Path,true);
            return File.Exists(path)?!file.WasNew&&WorkspaceToolProvider.Hash(WorkspaceToolProvider.Bytes(path))==file.BeforeHash:file.WasNew;
        } catch(IOException){return false;}catch(InvalidOperationException){return false;}
        catch(UnauthorizedAccessException){return false;}catch(ArgumentException){return false;}
    }
    internal void ResolveInterrupted(){Store.WriteFile(Path.Combine(directory,"resolved.txt"),"resolved");}
    public void Load() {
        Load(ReadManifest(directory));
    }
    void Load(Dictionary<string,object> manifest) {
        if(manifest==null||!manifest.ContainsKey("files")||!manifest.ContainsKey("project_id"))throw new InvalidDataException("Checkpoint 清单无效。");
        if(Convert.ToString(manifest["project_id"])!=ctx.Project.Id)throw new IOException("Checkpoint 项目不匹配。");
        var entries=Store.Json().Deserialize<List<CheckpointFile>>(Store.Json().Serialize(manifest["files"]));
        if(entries==null||entries.Any(f=>f==null||String.IsNullOrEmpty(f.Backup)||Path.GetFileName(f.Backup)!=f.Backup))throw new IOException("备份路径无效。");
        files.Clear();files.AddRange(entries);
    }
    public void Seal(IEnumerable<string> modified) {
        var changed=new HashSet<string>(modified,StringComparer.OrdinalIgnoreCase);
        foreach(var file in files.Where(f=>changed.Contains(f.Path))) {
            string path=WorkspaceToolProvider.Resolve(ctx.Project,file.Path,true);
            file.AfterHash=File.Exists(path)?WorkspaceToolProvider.Hash(WorkspaceToolProvider.Bytes(path)):null;
            file.Applied=true;
        }
        Save();
    }
    public string GetTurnDiff() {
        return String.Join("\n",files.Select(f=>{
            string path=WorkspaceToolProvider.Resolve(ctx.Project,f.Path,true);return f.Path+"\n"+UnifiedDiff.Compute(Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(directory,f.Backup))),File.Exists(path)?Encoding.UTF8.GetString(WorkspaceToolProvider.Bytes(path)):"");
        }));
    }
    public Task RestoreAsync(bool force,CancellationToken token) {
        return Task.Run(()=>{lock(WorkspaceToolProvider.MutationGate) {
            var targets=files.Select(f=>new {File=f,Path=WorkspaceToolProvider.Resolve(ctx.Project,f.Path,true),Data=File.ReadAllBytes(Path.Combine(directory,f.Backup))}).ToArray();
            foreach(var t in targets) {
                token.ThrowIfCancellationRequested();if(WorkspaceToolProvider.Hash(t.Data)!=t.File.BeforeHash)throw new IOException("Checkpoint 备份校验失败。");
                string current=File.Exists(t.Path)?WorkspaceToolProvider.Hash(WorkspaceToolProvider.Bytes(t.Path)):null;
                if(!force&&current!=t.File.AfterHash)throw new CheckpointConflictException(t.File.Path);
            }
            // Validate the entire set before restoring the first file.
            foreach(var t in targets){WorkspaceToolProvider.Resolve(ctx.Project,t.File.Path,true);if(t.File.WasNew){if(File.Exists(t.Path))File.Delete(t.Path);}else{Directory.CreateDirectory(Path.GetDirectoryName(t.Path));WorkspaceToolProvider.AtomicBytes(t.Path,t.Data);}}
        }},token);
    }
}
}
