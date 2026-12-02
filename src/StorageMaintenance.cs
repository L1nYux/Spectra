using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading;

namespace L1nyux {
internal sealed class StorageUsage {
    internal readonly string Name;
    internal long Total,Reclaimable;
    internal int Files;
    internal StorageUsage(string name){Name=name;}
}

internal sealed class StorageReport {
    internal readonly StorageUsage History=new StorageUsage("对话历史与请求追踪"),Logs=new StorageUsage("诊断与审计日志"),
        Media=new StorageUsage("媒体附件"),Checkpoints=new StorageUsage("文件检查点"),Runtimes=new StorageUsage("已解包运行时");
    internal StorageUsage[] Rows {get{return new[]{History,Logs,Media,Checkpoints,Runtimes};}}
    internal long Reclaimable {get{return Rows.Sum(r=>r.Reclaimable);}}
    internal long Removed;
    internal int Skipped;
}

public static partial class Store {
    sealed class StorageCandidate {
        internal string File;
        internal long Bytes;
    }

    static readonly string[] chatFileSuffixes={".events.jsonl.append.json.bak",".events.jsonl.append.json",".events.jsonl",".meta.json.bak",".meta.json"};

    static bool IsHexName(string name,int length){return name.Length==length&&name.All(c=>(c>='0'&&c<='9')||(c>='a'&&c<='f'));}

    static HashSet<string> RetainedChatIds(Space mode) {
        var ids=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var root=DirectoryFor(mode);
        var purged=PurgedChats(mode);
        foreach(string suffix in new[]{"",".bak"}) {
            var path=Path.Combine(root,"meta.json"+suffix);
            if(!File.Exists(path)) {
                if(suffix==""&&File.Exists(Path.Combine(root,"workspace.json"))) {
                    string legacy=Path.Combine(root,"workspace.json");CheckStoragePath(legacy);
                    var imported=Json().Deserialize<Workspace>(File.ReadAllText(legacy));
                    if(imported==null||imported.Mode!=mode||imported.Chats==null)throw new InvalidDataException("无法读取旧版工作区索引。");
                    foreach(var chat in imported.Chats){CheckChatId(chat.Id);if(!purged.Contains(chat.Id))ids.Add(chat.Id);}
                } else if(suffix==""&&!File.Exists(path+".bak")&&new[]{"chats","media","checkpoints","traces"}.Any(name=>Directory.Exists(Path.Combine(root,name))))
                    throw new InvalidDataException("找不到工作区索引，无法确认哪些文件可以清理。");
                continue;
            }
            CheckStoragePath(path);
            var meta=Json().Deserialize<WorkspaceMeta>(File.ReadAllText(path));
            if(meta==null||meta.SchemaVersion!=2||meta.Mode!=mode||meta.Chats==null)throw new InvalidDataException("无法读取工作区或备份索引。");
            foreach(var item in meta.Chats){CheckChatId(item.Id);if(!purged.Contains(item.Id))ids.Add(item.Id);}
        }
        return ids;
    }

    static bool SafeToScan(string path) {
        try {CheckStoragePath(path);return true;}
        catch(InvalidDataException){return false;}
        catch(IOException){return false;}
        catch(UnauthorizedAccessException){return false;}
    }

    static IEnumerable<string> StorageFiles(string root,bool recursive) {
        if(!Directory.Exists(root)||!SafeToScan(root))yield break;
        var pending=new Stack<string>();pending.Push(root);
        while(pending.Count>0) {
            foreach(var path in Directory.EnumerateFileSystemEntries(pending.Pop())) {
                if(!SafeToScan(path))continue;
                if(File.Exists(path))yield return path;
                else if(recursive&&Directory.Exists(path))pending.Push(path);
            }
        }
    }

    static void Measure(IEnumerable<string> paths,StorageUsage row,Func<string,bool> reclaim,List<StorageCandidate> files) {
        foreach(var file in paths) {
            var info=new FileInfo(file);
            if(!info.Exists)continue;
            long size=info.Length;row.Total+=size;
            if(reclaim==null||!reclaim(file))continue;
            files.Add(new StorageCandidate{File=file,Bytes=size});row.Reclaimable+=size;row.Files++;
        }
    }

    static void MeasureChatTrees(string root,HashSet<string> ids,StorageUsage row,List<StorageCandidate> files) {
        if(!Directory.Exists(root)||!SafeToScan(root))return;
        foreach(string child in Directory.EnumerateDirectories(root)) {
            string id=Path.GetFileName(child);
            bool orphan=false;
            try{CheckChatId(id);orphan=!ids.Contains(id);}catch(InvalidDataException){}
            Measure(StorageFiles(child,true),row,orphan?(Func<string,bool>)(file=>true):null,files);
        }
    }

    static readonly Dictionary<string,string> bundledHashes=new Dictionary<string,string>(StringComparer.Ordinal);
    static string BundledHash(string resource,int length) {
        string key=resource+":"+length;
        lock(bundledHashes) {
            string cached;
            if(bundledHashes.TryGetValue(key,out cached))return cached;
        }
        using(var stream=Assembly.GetExecutingAssembly().GetManifestResourceStream(resource))
        using(var sha=SHA256.Create()) {
            if(stream==null)return null;
            string hash=BitConverter.ToString(sha.ComputeHash(stream)).Replace("-","").ToLowerInvariant().Substring(0,length);
            lock(bundledHashes)bundledHashes[key]=hash;
            return hash;
        }
    }

    static void MeasureRuntime(string root,int hashLength,string resource,string executable,StorageUsage row,
        List<StorageCandidate> files,List<string> runtimeDirectories) {
        if(!Directory.Exists(root)||!SafeToScan(root))return;
        string current=BundledHash(resource,hashLength);
        foreach(string dir in Directory.EnumerateDirectories(root)) {
            string name=Path.GetFileName(dir);
            var contents=StorageFiles(dir,true).ToList();
            string entry=Path.Combine(dir,executable);
            bool old=current!=null&&IsHexName(name,hashLength)&&name!=current&&contents.Contains(entry,StringComparer.OrdinalIgnoreCase);
            // Remove the executable first. Windows protects the image file while a process is using it.
            if(old)runtimeDirectories.Add(dir);
            Measure(contents.OrderBy(path=>String.Equals(path,entry,StringComparison.OrdinalIgnoreCase)?0:1),row,
                old?(Func<string,bool>)(file=>true):null,files);
        }
    }

    internal static StorageReport ManageStorage(bool clean,CancellationToken token) {
        lock(StorageGate) {
            var report=new StorageReport();var files=new List<StorageCandidate>();var runtimeDirectories=new List<string>();
            var common=Path.GetDirectoryName(DirectoryFor(Space.Local));
            var gemini=Path.Combine(common,"gemini");
            foreach(var mode in new[]{Space.Local,Space.Online}) {
                token.ThrowIfCancellationRequested();
                string root=DirectoryFor(mode);
                var ids=RetainedChatIds(mode);
                Measure(StorageFiles(Path.Combine(root,"chats"),false),report.History,path=>{
                    string name=Path.GetFileName(path);
                    var suffix=chatFileSuffixes.FirstOrDefault(s=>name.EndsWith(s,StringComparison.OrdinalIgnoreCase));
                    if(suffix==null)return false;
                    string id=name.Substring(0,name.Length-suffix.Length);
                    try{CheckChatId(id);return !ids.Contains(id);}catch(InvalidDataException){return false;}
                },files);
                MeasureChatTrees(Path.Combine(root,"traces"),ids,report.History,files);
                MeasureChatTrees(Path.Combine(root,"checkpoints"),ids,report.Checkpoints,files);
                Measure(StorageFiles(root,false).Where(p=>Path.GetFileName(p).StartsWith("audit.jsonl",StringComparison.Ordinal)),report.Logs,null,files);
                if(mode==Space.Online) {
                    var orphan=new HashSet<string>(OrphanMedia(ids),StringComparer.OrdinalIgnoreCase);
                    Measure(StorageFiles(Path.Combine(root,"media"),false),report.Media,orphan.Contains,files);
                }
            }
            Measure(StorageFiles(Path.Combine(common,"logs"),true),report.Logs,null,files);
            Measure(StorageFiles(Path.Combine(gemini,"state"),true).Where(p=>Path.GetFileName(p).StartsWith("audit.jsonl",StringComparison.Ordinal)),report.Logs,null,files);
            Measure(StorageFiles(Path.Combine(gemini,"state"),true).Where(p=>p.IndexOf(Path.DirectorySeparatorChar+"checkpoints"+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase)>=0),report.Checkpoints,null,files);
            MeasureRuntime(Path.Combine(DirectoryFor(Space.Local),"runtime"),64,"l1nyux-local.exe","l1nyux-local.exe",report.Runtimes,files,runtimeDirectories);
            MeasureRuntime(Path.Combine(gemini,"runtime"),24,"GeminiRuntime.zip","python.exe",report.Runtimes,files,runtimeDirectories);
            MeasureRuntime(Path.Combine(gemini,"tunnel"),16,"cloudflared.exe","cloudflared.exe",report.Runtimes,files,runtimeDirectories);
            if(!clean)return report;
            token.ThrowIfCancellationRequested();

            var blocked=new List<string>();var emptyParents=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var modeRoots=new[]{DirectoryFor(Space.Local),DirectoryFor(Space.Online),gemini};
            foreach(var file in files) {
                if(blocked.Any(prefix=>file.File.StartsWith(prefix,StringComparison.OrdinalIgnoreCase))){report.Skipped++;continue;}
                try {
                    CheckStoragePath(file.File);
                    File.Delete(file.File);eventCache.Remove(file.File);report.Removed+=file.Bytes;
                    string parent=Path.GetDirectoryName(file.File);
                    while(parent!=null&&!modeRoots.Contains(parent,StringComparer.OrdinalIgnoreCase)) {
                        if(modeRoots.Contains(Path.GetDirectoryName(parent),StringComparer.OrdinalIgnoreCase))break;
                        emptyParents.Add(parent);parent=Path.GetDirectoryName(parent);
                    }
                } catch(InvalidDataException) {BlockRuntime(file.File,runtimeDirectories,blocked);report.Skipped++;}
                catch(IOException) {BlockRuntime(file.File,runtimeDirectories,blocked);report.Skipped++;}
                catch(UnauthorizedAccessException) {BlockRuntime(file.File,runtimeDirectories,blocked);report.Skipped++;}
            }
            foreach(var dir in emptyParents.OrderByDescending(path=>path.Length)) {
                try {if(Directory.Exists(dir)&&SafeToScan(dir)&&!Directory.EnumerateFileSystemEntries(dir).Any())Directory.Delete(dir,false);}
                catch(IOException){}
                catch(UnauthorizedAccessException){}
            }
            return report;
        }
    }

    static void BlockRuntime(string file,IEnumerable<string> runtimeDirectories,List<string> blocked) {
        string dir=Path.GetDirectoryName(file);
        if(runtimeDirectories.Contains(dir,StringComparer.OrdinalIgnoreCase))blocked.Add(dir+Path.DirectorySeparatorChar);
    }
}
}
