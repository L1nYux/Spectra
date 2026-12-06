using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace L1nyux {
// Disk DTOs deliberately exclude transcript bodies from the workspace index.
internal sealed class WorkspaceMeta {
    public List<McpServerConfig> McpServers {get;set;}
    public List<ProviderPreset> Presets {get;set;}
    public string ActivePresetId {get;set;}
    public int SchemaVersion {get;set;}
    public Space Mode {get;set;}
    public Profile Profile {get;set;}
    public ProjectBook Projects {get;set;}
    public List<Extension> Extensions {get;set;}
    public string Active {get;set;}
    public bool SendWithShiftEnter {get;set;}
    public List<ChatIndex> Chats {get;set;}
}
internal sealed class ChatIndex {
    public string Id {get;set;}
    public bool Pinned {get;set;}
    public bool Archived {get;set;}
    public string TrashedAtUtc {get;set;}
    public string CustomTitle {get;set;}
    public string ProjectId {get;set;}
    public string UpdatedAtUtc {get;set;}
    public int TurnCount {get;set;}
    public string PreviewTitle {get;set;}
}
internal sealed class ChatDraft {
    public string Draft {get;set;}
    public List<ProjectAttachment> Attachments {get;set;}
    public Turn Pending {get;set;}
    public PendingRequest Recovery {get;set;}
    public List<RetryItem> Retries {get;set;}
    public Dictionary<string,object> Options {get;set;}
}
internal sealed class ChatAppend {
    public long Offset {get;set;}
    public ChatEvent Event {get;set;}
}
public static partial class Store {
    // All public persistence operations serialize within the desktop process.
    static readonly object StorageGate=new object();
    internal static string RootOverride=null;
    sealed class EventState {
        public long Length;
        public DateTime Stamp;
        public List<ChatEvent> Events=new List<ChatEvent>();
        public Dictionary<string,ChatEvent> Ids=new Dictionary<string,ChatEvent>(StringComparer.Ordinal);
    }
    static readonly Dictionary<string,EventState> eventCache=new Dictionary<string,EventState>(StringComparer.OrdinalIgnoreCase);
    static string UtcNow() {return DateTime.UtcNow.ToString("o",CultureInfo.InvariantCulture);}
    static void CheckMode(Space mode) {
        if(mode!=Space.Local && mode!=Space.Online)throw new InvalidDataException("工作区模式无效。");
    }
    static void CheckChatId(string id) {
        if(String.IsNullOrEmpty(id) || id.Length>80 || id.Any(c=>!((c>='a' && c<='z') || (c>='A' && c<='Z') || (c>='0' && c<='9') || c=='-' || c=='_')))
            throw new InvalidDataException("会话标识无效。");
    }
    static string ChatPath(Space mode,string id,string suffix) {
        CheckMode(mode);CheckChatId(id);
        string path=Path.Combine(DirectoryFor(mode),"chats",id+suffix);
        CheckStoragePath(path);return path;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct StorageFileInfo {
        public uint Attributes,CreationLow,CreationHigh,AccessLow,AccessHigh,WriteLow,WriteHigh;
        public uint VolumeSerial,SizeHigh,SizeLow,LinkCount,IndexHigh,IndexLow;
    }
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool GetFileInformationByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle file,out StorageFileInfo info);
    internal static void CheckStorageHandle(FileStream stream) {
        StorageFileInfo info;
        if(!GetFileInformationByHandle(stream.SafeFileHandle,out info) || info.LinkCount!=1 ||
            (info.Attributes&(uint)(FileAttributes.ReparsePoint|FileAttributes.Hidden|FileAttributes.System))!=0)
            throw new InvalidDataException("存储文件必须是非隐藏的普通本机文件，不能是链接。");
    }
    internal static void CheckStoragePath(string path) {
        if(!LocalRuntime.IsLocalPath(path))throw new InvalidDataException("存储路径必须位于本机磁盘。");
        string full=Path.GetFullPath(path);
        for(string current=full;current!=null;current=Path.GetDirectoryName(current)) {
            string io=FileIoPath(current);
            if(!File.Exists(io) && !Directory.Exists(io))continue;
            var attributes=File.GetAttributes(io);
            if((attributes&FileAttributes.ReparsePoint)!=0 ||
                (current==full && (attributes&(FileAttributes.Hidden|FileAttributes.System))!=0))
                throw new InvalidDataException("存储路径不能是链接、隐藏或系统文件。");
            // AppData itself is hidden on Windows; only the managed target is
            // checked for hidden/system attributes, ancestors for redirection.
        }
        string target=FileIoPath(full);
        if(File.Exists(target))using(var stream=new FileStream(target,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete))CheckStorageHandle(stream);
    }
    static void NormalizeTurn(Turn turn) {
        if(turn==null)throw new InvalidDataException("回合数据无效。");
        if(turn.Id==null)turn.Id="";
        if(turn.Reasoning==null)turn.Reasoning="";
        if(turn.TimestampUtc==null)turn.TimestampUtc="";
        if(turn.Attachments==null)turn.Attachments=new List<ProjectAttachment>();
        if(turn.ToolSteps==null)turn.ToolSteps=new List<ToolStep>();
        if(turn.Metrics==null)turn.Metrics=new TurnMetrics();
    }
    static void CheckChat(Workspace w,Chat chat) {
        Validate(w,w.Mode);
        if(chat==null || chat.Mode!=w.Mode || !w.Chats.Contains(chat))throw new InvalidDataException("对话与工作区不匹配。");
    }
    internal static RequestTrace ReadTrace(string path) {
        lock(StorageGate) {
            CheckStoragePath(path);
            if(!File.Exists(path))return null;
            return Json().Deserialize<RequestTrace>(File.ReadAllText(path,Encoding.UTF8));
        }
    }
    static string TraceFile(Space mode,string chatId,string turnId) {
        CheckChatId(chatId);
        // Older imports may use arbitrary turn IDs. Only safe identifiers become filenames.
        string name=turnId;
        if(String.IsNullOrEmpty(name)||!System.Text.RegularExpressions.Regex.IsMatch(name,@"\A(?!(?:con|prn|aux|nul|com[1-9]|lpt[1-9])\z)[a-z0-9_-]{1,80}\z"))
            name="~"+WorkspaceToolProvider.Hash(Encoding.UTF8.GetBytes(name??""));
        return Path.Combine(DirectoryFor(mode),"traces",chatId,name+".json");
    }
    static void SeparateTrace(Space mode,string chatId,ChatEvent ev) {
        object trace;
        if(ev.Type!="turn_complete"||!ev.Payload.TryGetValue("Trace",out trace)||trace==null)return;
        var existing=ReadEvents(ChatPath(mode,chatId,".events.jsonl"));
        ChatEvent old;
        var path=TraceFile(mode,chatId,Convert.ToString(ev.Payload["TurnId"]));
        if(existing.Ids.TryGetValue(ev.Id,out old)) {
            if(old.Payload.ContainsKey("Trace")&&old.Payload["Trace"]!=null)return;
            object stored;
            if(old.Payload.TryGetValue("TraceStored",out stored)&&Object.Equals(stored,true)) {
                CheckStoragePath(path);
                string incoming=Json().Serialize(trace);
                if(!File.Exists(path))throw new InvalidDataException("回合请求轨迹标识冲突。");
                string onDisk=File.ReadAllText(path,Encoding.UTF8);
                if(onDisk!=incoming && Json().Serialize(Json().Deserialize<RequestTrace>(onDisk))!=Json().Serialize(Json().Deserialize<RequestTrace>(incoming)))
                    throw new InvalidDataException("回合请求轨迹标识冲突。");
                ev.Payload.Remove("Trace");ev.Payload["TraceStored"]=true;
                return;
            }
        }
        CheckStoragePath(path);
        string json=Json().Serialize(trace);
        if(File.Exists(path)) {
            if(File.ReadAllText(path,Encoding.UTF8)!=json)throw new InvalidDataException("回合请求轨迹标识冲突。");
        } else WriteFile(path,json);
        ev.Payload.Remove("Trace");ev.Payload["TraceStored"]=true;
    }
    static void LinkTrace(Space mode,string chatId,ChatEvent ev,Turn turn) {
        object stored;
        if(ev.Payload.TryGetValue("TraceStored",out stored)&&Object.Equals(stored,true))
            turn.UseTraceFile(TraceFile(mode,chatId,turn.Id));
    }
    static ChatEvent TurnEvent(Turn turn) {
        NormalizeTurn(turn);
        if(String.IsNullOrEmpty(turn.Id))turn.Id=Guid.NewGuid().ToString("N");
        if(String.IsNullOrEmpty(turn.TimestampUtc))turn.TimestampUtc=UtcNow();
        return new ChatEvent {Type="turn_complete",Id=turn.Id,TimestampUtc=turn.TimestampUtc,
            Payload=new Dictionary<string,object> {
                {"TurnId",turn.Id},{"User",turn.User},{"Answer",turn.Answer},{"Reasoning",turn.Reasoning},
                {"Attachments",turn.Attachments},{"Input",turn.Input},{"Output",turn.Output},
                {"CachedInput",turn.CachedInput},{"Estimated",turn.Estimated},{"Model",turn.Model},
                {"TimestampUtc",turn.TimestampUtc},{"ToolSteps",turn.ToolSteps},{"Metrics",turn.Metrics},{"Trace",turn.Trace}
            }};
    }
    static Turn EventTurn(ChatEvent ev) {
        if(ev.Payload==null || !ev.Payload.ContainsKey("TurnId"))throw new InvalidDataException("回合事件缺少 TurnId。");
        var turn=Json().Deserialize<Turn>(Json().Serialize(ev.Payload));
        turn.Id=Convert.ToString(ev.Payload["TurnId"],CultureInfo.InvariantCulture);
        if(String.IsNullOrEmpty(turn.Id))throw new InvalidDataException("回合事件标识无效。");
        if(String.IsNullOrEmpty(turn.TimestampUtc))turn.TimestampUtc=ev.TimestampUtc;
        NormalizeTurn(turn);return turn;
    }
    static void CheckEvent(ChatEvent ev) {
        if(ev==null || String.IsNullOrWhiteSpace(ev.Type) || String.IsNullOrWhiteSpace(ev.Id) || ev.Payload==null || String.IsNullOrWhiteSpace(ev.TimestampUtc))
            throw new InvalidDataException("会话事件无效。");
        if(ev.Type=="turn_complete")EventTurn(ev);
    }
    static byte[] EventBytes(ChatEvent ev) {return new UTF8Encoding(false,true).GetBytes(Json().Serialize(ev)+"\n");}
    // The atomic intent bridges a crash during an append. Only its own incomplete
    // suffix may be truncated; previously committed JSONL bytes never change.
    static void RecoverAppend(string path) {
        string intent=path+".append.json";
        CheckStoragePath(intent);
        if(!File.Exists(intent))return;
        var entry=Json().Deserialize<ChatAppend>(File.ReadAllText(intent,Encoding.UTF8));
        if(entry==null || entry.Offset<0)throw new InvalidDataException("追加恢复记录无效。");
        CheckEvent(entry.Event);
        byte[] bytes=EventBytes(entry.Event);
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        using(var stream=new FileStream(path,FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.Read)) {
            CheckStorageHandle(stream);
            if(stream.Length<entry.Offset || stream.Length>entry.Offset+bytes.Length)throw new InvalidDataException("追加日志长度与恢复记录不匹配。");
            if(entry.Offset>0) {stream.Position=entry.Offset-1;if(stream.ReadByte()!=10)throw new InvalidDataException("追加记录不在事件边界。");}
            stream.Position=entry.Offset;
            long present=stream.Length-entry.Offset;
            for(int i=0;i<present;i++)if(stream.ReadByte()!=bytes[i])throw new InvalidDataException("追加日志与恢复记录不匹配。");
            stream.Position=entry.Offset+present;
            stream.Write(bytes,(int)present,bytes.Length-(int)present);stream.Flush(true);
        }
        File.Delete(intent);
        eventCache.Remove(path);
    }
    static EventState ReadEvents(string path) {
        RecoverAppend(path);
        var info=new FileInfo(path);
        EventState state;
        if(eventCache.TryGetValue(path,out state) && info.Exists && state.Length==info.Length && state.Stamp==info.LastWriteTimeUtc)return state;
        state=new EventState();
        if(info.Exists) {
            // A non-newline-terminated final record is uncommitted, never replayed.
            // It is removed only when the next append is ready to commit.
            byte[] bytes=File.ReadAllBytes(path);
            int end=Array.LastIndexOf(bytes,(byte)10)+1;
            string text=new UTF8Encoding(false,true).GetString(bytes,0,end);
            foreach(string line in text.Split(new[]{'\n'},StringSplitOptions.RemoveEmptyEntries)) {
                var ev=Json().Deserialize<ChatEvent>(line);CheckEvent(ev);
                ChatEvent previous;
                if(state.Ids.TryGetValue(ev.Id,out previous)) {
                    if(Json().Serialize(previous)!=Json().Serialize(ev))throw new InvalidDataException("事件标识冲突。");
                    continue;
                }
                state.Events.Add(ev);state.Ids.Add(ev.Id,ev);
            }
            state.Length=end;state.Stamp=info.LastWriteTimeUtc;
        }
        if(eventCache.Count>=8&&!eventCache.ContainsKey(path))eventCache.Remove(eventCache.Keys.First());
        eventCache[path]=state;return state;
    }
    static void AppendEvent(Space mode,string chatId,ChatEvent ev) {
        if(ev==null)throw new ArgumentNullException("ev");
        if(String.IsNullOrEmpty(ev.Id))ev.Id=Guid.NewGuid().ToString("N");
        if(String.IsNullOrEmpty(ev.TimestampUtc))ev.TimestampUtc=UtcNow();
        CheckEvent(ev);
        // Freeze caller-owned payloads before journaling or caching them.
        ev=Json().Deserialize<ChatEvent>(Json().Serialize(ev));
        string path=ChatPath(mode,chatId,".events.jsonl");
        var state=ReadEvents(path);
        ChatEvent old;
        if(state.Ids.TryGetValue(ev.Id,out old)) {
            if(Json().Serialize(old)!=Json().Serialize(ev))throw new InvalidDataException("事件标识已存在且内容不同。");
            return;
        }
        byte[] bytes=EventBytes(ev);
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        using(var stream=new FileStream(path,FileMode.OpenOrCreate,FileAccess.Write,FileShare.Read)) {
            CheckStorageHandle(stream);
            // Remove an abandoned, uncommitted suffix before publishing the
            // next intent. A crash after intent publication must see either
            // this event's bytes or no bytes at its offset, never old garbage.
            if(stream.Length!=state.Length) {stream.SetLength(state.Length);stream.Flush(true);}
            stream.Position=state.Length;
            WriteFile(path+".append.json",Json().Serialize(new ChatAppend {Offset=state.Length,Event=ev}));
            stream.Write(bytes,0,bytes.Length);stream.Flush(true);
        }
        File.Delete(path+".append.json");
        state.Length+=bytes.Length;state.Stamp=File.GetLastWriteTimeUtc(path);
        state.Events.Add(ev);state.Ids.Add(ev.Id,ev);
    }
    public static List<ChatEvent> LoadChatEvents(Space mode,string chatId) {
        lock(StorageGate) {
            return Json().Deserialize<List<ChatEvent>>(Json().Serialize(ReadEvents(ChatPath(mode,chatId,".events.jsonl")).Events));
        }
    }
    public static void SaveWorkspaceMeta(Workspace w) {
        lock(StorageGate) {
            WriteWorkspaceMeta(w,false);
        }
    }
    static void WriteWorkspaceMeta(Workspace w,bool preserveBackup) {
        Validate(w,w.Mode);
        var meta=new WorkspaceMeta {SchemaVersion=2,Mode=w.Mode,Profile=w.Profile,Projects=w.Projects,Presets=w.Presets,ActivePresetId=w.ActivePresetId,
            Extensions=w.Extensions,McpServers=w.McpServers,Active=w.Active,SendWithShiftEnter=w.SendWithShiftEnter,
            Chats=w.Chats.Select(c=>new ChatIndex {Id=c.Id,Pinned=c.Pinned,Archived=c.Archived,TrashedAtUtc=c.TrashedAtUtc,CustomTitle=c.CustomTitle,ProjectId=c.ProjectId,
                UpdatedAtUtc=c.UpdatedAtUtc,TurnCount=c.TurnCount,PreviewTitle=c.Title()}).ToList()};
        WriteFile(Path.Combine(DirectoryFor(w.Mode),"meta.json"),Json().Serialize(meta),preserveBackup);
    }
    public static void SaveChatDraft(Workspace w,Chat chat) {
        lock(StorageGate) {
            CheckChat(w,chat);
            WriteDraft(w.Mode,chat,false);
        }
    }
    static void WriteDraft(Space mode,Chat chat,bool skipUnchanged) {
        string path=ChatPath(mode,chat.Id,".meta.json");
        string content=Json().Serialize(new ChatDraft {
            Draft=chat.Draft,Attachments=chat.Attachments,Pending=chat.Pending,Recovery=chat.Recovery,Retries=chat.Retries,Options=chat.Options});
        if(skipUnchanged && File.Exists(path) && File.ReadAllText(path,Encoding.UTF8)==content)return;
        WriteFile(path,content);
    }
    static void PrepareAppend(Workspace w,Chat chat) {
        // Publish a new chat in the index before committing its first event.
        // A crash afterwards can always find and replay the event, even if its
        // cached TurnCount was never refreshed.
        string metaPath=Path.Combine(DirectoryFor(w.Mode),"meta.json");
        var meta=File.Exists(metaPath)?Json().Deserialize<WorkspaceMeta>(File.ReadAllText(metaPath,Encoding.UTF8)):null;
        if(meta==null || meta.Chats==null || !meta.Chats.Any(c=>c.Id==chat.Id)) {
            SaveChatDraft(w,chat);SaveWorkspaceMeta(w);
        } else if(!File.Exists(ChatPath(w.Mode,chat.Id,".meta.json")))SaveChatDraft(w,chat);
    }
    public static void AppendTurn(Workspace w,Chat chat,Turn turn) {
        lock(StorageGate) {
            CheckChat(w,chat);EnsureLoaded(chat);NormalizeTurn(turn);
            var ev=TurnEvent(turn);
            PrepareAppend(w,chat);SeparateTrace(w.Mode,chat.Id,ev);AppendEvent(w.Mode,chat.Id,ev);
            LinkTrace(w.Mode,chat.Id,ev,turn);
            if(!chat.Turns.Any(t=>t.Id==turn.Id))chat.Turns.Add(turn);
            chat.UpdatedAtUtc=ev.TimestampUtc;
            SaveWorkspaceMeta(w);
        }
    }
    public static void AppendChatEvent(Workspace w,string chatId,ChatEvent ev) {
        lock(StorageGate) {
            Validate(w,w.Mode);CheckChatId(chatId);
            var chat=w.Chats.FirstOrDefault(c=>c.Id==chatId);
            if(chat==null)throw new InvalidDataException("会话不属于工作区。");
            EnsureLoaded(chat);PrepareAppend(w,chat);
            if(ev.Type=="reply_version"||ev.Type=="reply_selected")ReplayReply(chat,ev,false);
            if(ev.Payload!=null&&ev.Payload.ContainsKey("Trace"))ev=Json().Deserialize<ChatEvent>(Json().Serialize(ev));
            SeparateTrace(w.Mode,chatId,ev);AppendEvent(w.Mode,chatId,ev);
            if(ev.Type=="turn_complete") {
                var turn=EventTurn(ev);LinkTrace(w.Mode,chatId,ev,turn);
                if(!chat.Turns.Any(t=>t.Id==turn.Id))chat.Turns.Add(turn);
            }
            if(ev.Type=="reply_version"||ev.Type=="reply_selected")ReplayReply(chat,ev);
            chat.UpdatedAtUtc=ev.TimestampUtc;SaveWorkspaceMeta(w);
        }
    }
    public static void Save(Workspace w) {
        lock(StorageGate) {
            Validate(w,w.Mode);
            // Compatibility entry point: append new turns, never rewrite history.
            foreach(var chat in w.Chats) {
                if(chat.Index!=null)continue;
                var state=ReadEvents(ChatPath(w.Mode,chat.Id,".events.jsonl"));
                foreach(var turn in chat.Turns) {
                    if(!String.IsNullOrEmpty(turn.Id) && state.Ids.ContainsKey(turn.Id))continue;
                    var ev=TurnEvent(turn);SeparateTrace(w.Mode,chat.Id,ev);AppendEvent(w.Mode,chat.Id,ev);LinkTrace(w.Mode,chat.Id,ev,turn);
                }
                var last=ReadEvents(ChatPath(w.Mode,chat.Id,".events.jsonl")).Events.LastOrDefault();
                if(last!=null)chat.UpdatedAtUtc=last.TimestampUtc;
                WriteDraft(w.Mode,chat,true);
            }
            SaveWorkspaceMeta(w);
        }
    }
    static Workspace ReadWorkspace(Space mode,string path) {
        var meta=Json().Deserialize<WorkspaceMeta>(File.ReadAllText(path,Encoding.UTF8));
        if(meta==null || meta.SchemaVersion!=2 || meta.Mode!=mode || meta.Chats==null)throw new InvalidDataException("工作区索引版本或模式无效。");
        var w=new Workspace {Mode=mode,Profile=meta.Profile,Projects=meta.Projects??new ProjectBook(),Extensions=meta.Extensions,Presets=meta.Presets,ActivePresetId=meta.ActivePresetId,
            Active=meta.Active,McpServers=meta.McpServers,SendWithShiftEnter=meta.SendWithShiftEnter,Chats=new List<Chat>()};
        var purged=PurgedChats(mode);
        foreach(var index in meta.Chats) {
            if(index==null)throw new InvalidDataException("会话索引无效。");
            CheckChatId(index.Id);
            if(purged.Contains(index.Id))continue;
            var chat=new Chat {Mode=mode,Id=index.Id,Pinned=index.Pinned,Archived=index.Archived,TrashedAtUtc=index.TrashedAtUtc,CustomTitle=index.CustomTitle,
                ProjectId=index.ProjectId,UpdatedAtUtc=index.UpdatedAtUtc,Index=index};
            w.Chats.Add(chat);
        }
        if(!w.Chats.Any(chat=>chat.Id==w.Active)&&purged.Contains(w.Active))w.SelectVisibleChat();
        Validate(w,mode);w.SelectVisibleChat();
        return w;
    }
    internal static Workspace ReadConnectionSettings(Space mode) {
        lock(StorageGate) {
            string directory=DirectoryFor(mode);
            foreach(string file in new[]{"meta.json","meta.json.bak","workspace.json"}) {
                string path=Path.Combine(directory,file);
                CheckStoragePath(path);
                if(!File.Exists(FileIoPath(path)))continue;
                WorkspaceMeta meta;
                using(var stream=new FileStream(FileIoPath(path),FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete)) {
                    CheckStorageHandle(stream);
                    using(var reader=new StreamReader(stream,Encoding.UTF8))meta=Json().Deserialize<WorkspaceMeta>(reader.ReadToEnd());
                }
                if(meta==null||meta.Mode!=mode||meta.Profile==null||(file!="workspace.json"&&meta.SchemaVersion!=2))
                    throw new InvalidDataException("工作区连接设置无效。");
                return new Workspace {Mode=mode,Profile=meta.Profile,Presets=meta.Presets,ActivePresetId=meta.ActivePresetId};
            }
            return null;
        }
    }
    static Workspace ReadWorkspaceRecovering(Space mode,string path) {
        string backup=path+".bak";
        Exception failure=null;
        if(File.Exists(path)) {
            try {return ReadWorkspace(mode,path);}
            catch(ArgumentException error) {failure=error;}
            catch(InvalidOperationException error) {failure=error;}
            catch(InvalidDataException error) {failure=error;}
            catch(FileNotFoundException error) {failure=error;}
        }
        CheckStoragePath(backup);
        if(!File.Exists(backup)) {
            if(failure!=null)throw new InvalidDataException("工作区索引损坏，且找不到恢复备份。",failure);
            return null;
        }
        var restored=ReadWorkspace(mode,backup);
        RestoreNewerChats(restored,File.GetLastWriteTimeUtc(backup));
        WriteWorkspaceMeta(restored,true);
        return restored;
    }
    static void RestoreNewerChats(Workspace workspace,DateTime backupTime) {
        string directory=Path.Combine(DirectoryFor(workspace.Mode),"chats");
        CheckStoragePath(directory);
        if(!Directory.Exists(directory))return;
        var purged=PurgedChats(workspace.Mode);
        var known=new HashSet<string>(workspace.Chats.Select(c=>c.Id),StringComparer.OrdinalIgnoreCase);
        foreach(string path in Directory.EnumerateFiles(directory)) {
            string filename=Path.GetFileName(path);
            const string events=".events.jsonl",draft=".meta.json";
            string suffix=filename.EndsWith(events,StringComparison.OrdinalIgnoreCase)?events:
                filename.EndsWith(draft,StringComparison.OrdinalIgnoreCase)?draft:null;
            if(suffix==null)continue;
            string id=filename.Substring(0,filename.Length-suffix.Length);
            if(known.Contains(id)||purged.Contains(id))continue;
            DateTime updated=File.GetLastWriteTimeUtc(path);
            if(updated<backupTime)continue;
            try {CheckChatId(id);CheckStoragePath(path);}
            catch(InvalidDataException){continue;}
            var index=new ChatIndex {Id=id,PreviewTitle="已恢复的对话",UpdatedAtUtc=updated.ToString("o",CultureInfo.InvariantCulture),
                TurnCount=File.Exists(Path.Combine(directory,id+events))?1:0};
            workspace.Chats.Add(new Chat {Id=id,Mode=workspace.Mode,UpdatedAtUtc=index.UpdatedAtUtc,Index=index});
            known.Add(id);
        }
    }
    static bool HasUnindexedData(Space mode) {
        var root=DirectoryFor(mode);
        foreach(string name in new[]{"chats","traces","checkpoints","media"}) {
            string directory=Path.Combine(root,name);
            CheckStoragePath(directory);
            if(Directory.Exists(directory)&&Directory.EnumerateFileSystemEntries(directory).Any())return true;
        }
        return false;
    }
    internal static void EnsureLoaded(Chat target) {
        lock(StorageGate) {
            if(target.Index==null)return;
            var mode=target.Mode;
            string draftPath=ChatPath(mode,target.Id,".meta.json");
            var draft=File.Exists(draftPath)?Json().Deserialize<ChatDraft>(File.ReadAllText(draftPath,Encoding.UTF8)):
                new ChatDraft {Draft="",Attachments=new List<ProjectAttachment>(),Options=new Dictionary<string,object>()};
            if(draft==null)throw new InvalidDataException("会话草稿无效。");
            var chat=new Chat {Mode=mode,Id=target.Id,ProjectId=target.ProjectId,
                UpdatedAtUtc=target.UpdatedAtUtc,Draft=draft.Draft,Attachments=draft.Attachments,Pending=draft.Pending,
                Recovery=draft.Recovery,Retries=draft.Retries,Options=draft.Options};
            var events=ReadEvents(ChatPath(mode,target.Id,".events.jsonl")).Events;
            var turns=new HashSet<string>(StringComparer.Ordinal);
            foreach(var ev in events) {
                if(ev.Type=="turn_complete") {
                    var turn=EventTurn(ev);
                    LinkTrace(mode,target.Id,ev,turn);
                    if(turns.Add(turn.Id))chat.Turns.Add(turn);
                }
                if(ev.Type=="compaction"&&ev.Payload.ContainsKey("through_turn")&&ev.Payload.ContainsKey("summary"))
                    chat.Compaction=new Compaction{ThroughTurn=Convert.ToString(ev.Payload["through_turn"]),Summary=Convert.ToString(ev.Payload["summary"])};
                if(ev.Type=="reply_version"||ev.Type=="reply_selected")ReplayReply(chat,ev);
                chat.UpdatedAtUtc=ev.TimestampUtc;
            }
            if(chat.Attachments==null)chat.Attachments=new List<ProjectAttachment>();
            if(chat.Options==null)chat.Options=new Dictionary<string,object>();
            if(chat.Pending!=null){chat.RecoverInterruptedRequest();WriteDraft(mode,chat,false);}
            target.InstallDetails(chat);
        }
    }
    static void BackupLegacy(string path) {
        string backup=path+".migrated.bak";
        if(!File.Exists(path))return;
        if(File.Exists(backup)) {
            // Preserve both files when a preexisting migration backup exists.
            backup=path+"."+Guid.NewGuid().ToString("N")+".migrated.bak";
        }
        File.Move(path,backup);
    }
    public static Workspace Load(Space mode) {
        lock(StorageGate) {
            CheckMode(mode);
            string metaPath=Path.Combine(DirectoryFor(mode),"meta.json");
            string legacy=Path.Combine(DirectoryFor(mode),"workspace.json");
            CheckStoragePath(metaPath);CheckStoragePath(legacy);
            Workspace w=ReadWorkspaceRecovering(mode,metaPath);
            if(w!=null) {
                // Finish a migration interrupted after publishing the new index.
                BackupLegacy(legacy);
            } else if(File.Exists(legacy)) {
                w=Json().Deserialize<Workspace>(File.ReadAllText(legacy,Encoding.UTF8));
                if(w!=null)w.ImportLegacyProfile();Validate(w,mode);
                string timestamp=File.GetLastWriteTimeUtc(legacy).ToString("o",CultureInfo.InvariantCulture);
                foreach(var chat in w.Chats)for(int i=0;i<chat.Turns.Count;i++) {
                    var turn=chat.Turns[i];
                    if(String.IsNullOrEmpty(turn.Id))using(var sha=SHA256.Create()) {
                        byte[] hash=sha.ComputeHash(Encoding.UTF8.GetBytes(chat.Id+":"+i.ToString(CultureInfo.InvariantCulture)));
                        turn.Id=BitConverter.ToString(hash,0,16).Replace("-","").ToLowerInvariant();
                    }
                    if(String.IsNullOrEmpty(turn.TimestampUtc))turn.TimestampUtc=timestamp;
                    chat.UpdatedAtUtc=turn.TimestampUtc;
                }
                Save(w);BackupLegacy(legacy);
            } else {
                if(HasUnindexedData(mode))throw new InvalidDataException("工作区索引与备份缺失，已保留现有会话文件。");
                w=Fresh(mode);Save(w);
            }
            var recovering=w.Chats.Where(c=>c.Index==null&&c.Pending!=null).ToList();
            RecoverPending(w);
            foreach(var chat in recovering)SaveChatDraft(w,chat);
            if(mode==Space.Local && String.IsNullOrWhiteSpace(w.Profile.ModelPath)) {
                var available=ModelCatalog.Scan(w.Profile);
                var model=available.FirstOrDefault(x=>String.Equals(x.Name,w.Profile.Model,StringComparison.OrdinalIgnoreCase))??available.FirstOrDefault();
                if(model!=null) {w.Profile.Model=model.Name;w.Profile.ModelPath=model.Path;SaveWorkspaceMeta(w);}
            }
            return w;
        }
    }
}
}
