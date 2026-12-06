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
    Func<Project> registeredProject;
    string projectRoot, rootIdentity, tool;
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
    internal static Dictionary<string,object> ReadRecord(string directory,string name) {
        string path=Path.Combine(directory,name);
        Store.CheckStoragePath(path);
        using(var stream=File.Open(Store.FileIoPath(path),FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete)) {
            Store.CheckStorageHandle(stream);
            using(var reader=new StreamReader(stream))return Store.Json().Deserialize<Dictionary<string,object>>(reader.ReadToEnd());
        }
    }
    static Dictionary<string,object> ReadManifest(string directory) {return ReadRecord(directory,"manifest.json");}
    internal static CheckpointManager OpenGemini(string directory,Func<string,Project> findProject) {
        var manifest=ReadManifest(directory);
        string id=WorkspaceToolProvider.Arg(manifest,"project_id");
        var project=findProject(id);
        if(project==null)throw new IOException("此改动关联的工程已移除。");
        var checkpoint=new CheckpointManager(project,directory);
        checkpoint.registeredProject=()=>findProject(id);
        checkpoint.Load(manifest);
        return checkpoint;
    }
    internal static GeminiRecovery OpenGeminiRecovery(string directory,Func<string,Project> findProject) {
        var operation=ReadRecord(directory,"operation.json");
        var outcome=ReadRecord(directory,"outcome.json");
        if(operation==null||outcome==null)throw new InvalidDataException("Gemini 恢复冲突记录无效。");
        string projectId=WorkspaceToolProvider.Arg(operation,"project_id");
        var checkpoint=new CheckpointManager(new Project{Id=projectId},directory);
        if(String.IsNullOrEmpty(projectId)||WorkspaceToolProvider.Arg(outcome,"id")!=checkpoint.Id||
            WorkspaceToolProvider.Arg(outcome,"status")!="conflict")
            throw new InvalidDataException("Gemini 恢复冲突记录无效。");
        checkpoint.registeredProject=()=>findProject(projectId);
        checkpoint.Load(operation);
        if(checkpoint.rootIdentity==null||checkpoint.files.Where((file,index)=>file.Backup!=index+".bin").Any())
            throw new InvalidDataException("Gemini 恢复备份路径无效。");
        return new GeminiRecovery(checkpoint);
    }
    internal sealed class GeminiRecovery {
        readonly CheckpointManager checkpoint;
        readonly CheckpointFile backup;
        internal GeminiRecovery(CheckpointManager checkpoint) {
            this.checkpoint=checkpoint;
            // A move records both paths, but only the source had a file before the move.
            backup=checkpoint.files.SingleOrDefault(file=>!file.WasNew);
        }
        internal bool HasBackup {get{return backup!=null;}}
        internal string BackupName {
            get {
                string name=Path.GetFileName(backup.Path);
                return WorkspaceToolProvider.Visible(name)?name:"gemini-backup-"+checkpoint.Id+".txt";
            }
        }
        internal string GetDiff() {
            var project=checkpoint.VerifiedProject();
            var sections=checkpoint.files.Select(file=>{
                byte[] before=checkpoint.ReadVerifiedBackup(file);
                string path=WorkspaceToolProvider.Resolve(project,file.Path,true);
                byte[] current;
                try {current=WorkspaceToolProvider.Bytes(path);}
                catch(FileNotFoundException) {current=null;}
                catch(DirectoryNotFoundException) {current=null;}
                string diff=UnifiedDiff.Compute(Encoding.UTF8.GetString(before).TrimStart('\uFEFF'),
                    current==null?"":Encoding.UTF8.GetString(current).TrimStart('\uFEFF'));
                return file.Path+"\n"+(file.WasNew?"变更前不存在":"变更前备份")+" → "+
                    (current==null?"当前文件不存在":"当前文件")+"\n"+
                    (diff.Length==0?"没有可显示的文本差异。":diff);
            }).ToArray();
            checkpoint.VerifiedProject();
            return String.Join("\n\n",sections);
        }
        internal void Export(string path) {
            if(!HasBackup)throw new InvalidOperationException("此操作没有变更前的文件可导出。");
            if(File.Exists(path))throw new IOException("目标文件已存在，请选用新文件名。");
            WorkspaceToolProvider.AtomicBytes(path,checkpoint.ReadVerifiedBackup(backup),true);
        }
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
        if(entries==null||entries.Any(f=>f==null||String.IsNullOrEmpty(f.Path)||String.IsNullOrEmpty(f.Backup)||Path.GetFileName(f.Backup)!=f.Backup))throw new IOException("备份路径无效。");
        string version=WorkspaceToolProvider.Arg(manifest,"schema_version");
        if(!String.IsNullOrEmpty(version)) {
            projectRoot=WorkspaceToolProvider.Arg(manifest,"project_root");
            rootIdentity=WorkspaceToolProvider.Arg(manifest,"root_identity");
            tool=WorkspaceToolProvider.Arg(manifest,"tool");
            if(version!="2" || String.IsNullOrEmpty(projectRoot) || String.IsNullOrEmpty(rootIdentity) ||
                WorkspaceToolProvider.Arg(manifest,"checkpoint_id")!=Id || WorkspaceToolProvider.Arg(manifest,"approval_id")!=Id ||
                String.IsNullOrEmpty(WorkspaceToolProvider.Arg(manifest,"project_rev")) || !ValidOperation(entries))
                throw new InvalidDataException("Gemini 文件恢复记录无效。");
        }
        files.Clear();files.AddRange(entries);
    }
    bool ValidOperation(List<CheckpointFile> entries) {
        switch(tool) {
            case "file_move":
                return entries.Count==2 && !entries[0].WasNew && entries[0].AfterHash==null && entries[1].WasNew &&
                    entries[0].BeforeHash==entries[1].AfterHash &&
                    !String.Equals(entries[0].Path.Replace('\\','/'),entries[1].Path.Replace('\\','/'),StringComparison.OrdinalIgnoreCase);
            case "file_delete":return entries.Count==1 && !entries[0].WasNew && entries[0].AfterHash==null;
            case "file_write":case "file_edit":return entries.Count==1 && entries[0].AfterHash!=null;
            default:return false;
        }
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
        var project=VerifiedProject();
        return String.Join("\n",files.Select(f=>{
            string path=WorkspaceToolProvider.Resolve(project,f.Path,true);
            return f.Path+"\n"+UnifiedDiff.Compute(Encoding.UTF8.GetString(ReadBackup(f)),File.Exists(path)?Encoding.UTF8.GetString(WorkspaceToolProvider.Bytes(path)):"");
        }));
    }
    Project VerifiedProject() {
        var project=registeredProject==null?ctx.Project:registeredProject();
        if(project==null || project.Id!=ctx.Project.Id)throw new IOException("此改动关联的工程已移除。");
        if(rootIdentity!=null) {
            string root=WorkspaceToolProvider.Resolve(project,".",directory:true);
            if(!String.Equals(root,projectRoot,StringComparison.OrdinalIgnoreCase) || WorkspaceToolProvider.DirectoryIdentity(root)!=rootIdentity)
                throw new IOException("工程目录已变更或被替换，回滚已停止。");
        }
        return project;
    }
    byte[] ReadBackup(CheckpointFile file) {
        string path=Path.Combine(directory,file.Backup);
        Store.CheckStoragePath(path);
        using(var stream=File.OpenRead(Store.FileIoPath(path))) {
            Store.CheckStorageHandle(stream);
            if(stream.Length>WorkspaceToolProvider.MaxText)throw new InvalidDataException("Checkpoint 备份超过 256 KiB。");
            using(var buffer=new MemoryStream()){stream.CopyTo(buffer);return buffer.ToArray();}
        }
    }
    byte[] ReadVerifiedBackup(CheckpointFile file) {
        var data=ReadBackup(file);
        if(WorkspaceToolProvider.Hash(data)!=file.BeforeHash)throw new IOException("Checkpoint 备份校验失败。");
        return data;
    }
    static string CurrentHash(string path) {
        try {
            if((File.GetAttributes(path)&FileAttributes.Directory)!=0)throw new CheckpointConflictException(path);
            return WorkspaceToolProvider.Hash(WorkspaceToolProvider.Bytes(path));
        } catch(FileNotFoundException){return null;}
        catch(DirectoryNotFoundException){return null;}
    }
    public Task RestoreAsync(bool force,CancellationToken token) {
        return Task.Run(()=>{lock(WorkspaceToolProvider.MutationGate) {
            var project=VerifiedProject();
            var targets=files.Select(f=>new {File=f,Path=WorkspaceToolProvider.Resolve(project,f.Path,true),Data=ReadVerifiedBackup(f)}).ToArray();
            foreach(var t in targets) {
                token.ThrowIfCancellationRequested();
                if((!force || registeredProject!=null || rootIdentity!=null) && CurrentHash(t.Path)!=t.File.AfterHash)
                    throw new CheckpointConflictException(t.File.Path);
            }
            project=VerifiedProject();
            if(rootIdentity!=null) {
                // Each Gemini operation has a single filesystem commit, including a reverse rename for moves.
                foreach(var t in targets) {
                    WorkspaceToolProvider.Resolve(project,t.File.Path,true);
                    if(CurrentHash(t.Path)!=t.File.AfterHash)throw new CheckpointConflictException(t.File.Path);
                }
                var original=targets[0];
                if(tool=="file_move")File.Move(targets[1].Path,original.Path);
                else if(original.File.WasNew)File.Delete(original.Path);
                else if(original.File.BeforeHash!=original.File.AfterHash)
                    WorkspaceToolProvider.AtomicBytes(original.Path,original.Data,tool=="file_delete");
                return;
            }
            foreach(var t in targets){WorkspaceToolProvider.Resolve(project,t.File.Path,true);if(t.File.WasNew){if(File.Exists(t.Path))File.Delete(t.Path);}else{Directory.CreateDirectory(Path.GetDirectoryName(t.Path));WorkspaceToolProvider.AtomicBytes(t.Path,t.Data);}}
        }},token);
    }
}
}
