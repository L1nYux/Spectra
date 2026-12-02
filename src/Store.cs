using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;

namespace L1nyux {
public enum Space { Local, Online }
public sealed class ProviderPreset {
    string endpoint,model,protocol;
    public string Id {get;set;}
    public string Name {get;set;}
    public string Endpoint {get{return endpoint;}set{if(endpoint!=value){ProtectedKey="";ProtectedHeaders="";Capabilities=null;}endpoint=value;}}
    public string Model {get{return model;}set{if(model!=value)Capabilities=null;model=value;}}
    public string ProtectedKey {get;set;}
    public int ContextLimit {get;set;}
    public bool Jailbreak {get;set;}
    public string JailbreakProfile {get;set;}
    public bool SendStreamOptions {get;set;}
    public bool UseSystemProxy {get;set;}
    public int MaxTokens {get;set;}
    public double Temperature {get;set;}
    public string Protocol {get{return protocol;}set{if((protocol=="anthropic")!=(value=="anthropic"))Capabilities=null;protocol=value;}}
    public bool UseMaxCompletionTokens {get;set;}
    public bool OmitTemperature {get;set;}
    public string ReasoningEffort {get;set;}
    public string AnthropicThinking {get;set;}
    public int ThinkingBudget {get;set;}
    public bool CachePrompt {get;set;}
    public string ProtectedHeaders {get;set;}
    public Dictionary<string,string> Capabilities {get;set;}
    public ProviderPreset() {
        Id=Guid.NewGuid().ToString("N");Name="新预设";Endpoint="https://api.openai.com/v1";Model="";
        ContextLimit=128000;SendStreamOptions=true;UseSystemProxy=true;MaxTokens=4096;Temperature=0.65;
    }
}
public sealed class Profile {
    public string Model { get; set; }
    public string ModelPath { get; set; }
    public string ModelDirectory { get; set; }
    public string Endpoint { get; set; }
    public string ProtectedKey { get; set; }
    public int Limit { get; set; }
    public bool Jailbreak { get; set; }
    public string JailbreakProfile { get; set; }
    public int MaxTokens { get; set; }
    public double Temperature { get; set; }
    public double TopP { get; set; }
    public int TopK { get; set; }
    public double RepeatPenalty { get; set; }
    public int Threads { get; set; }
    public int GpuLayers { get; set; }
    public bool EnableThinking { get; set; }
    public string[] Stop { get; set; }
    public bool SendStreamOptions {get;set;}
    public bool UseSystemProxy {get;set;}
    public Profile() { SendStreamOptions=true;UseSystemProxy=true;MaxTokens=4096;Temperature=0.65;TopP=0.92;TopK=40;RepeatPenalty=1;Stop=new string[0]; }
    internal void NormalizeLocalDefaults() {
        if(MaxTokens==0)MaxTokens=4096;
        if(Temperature==0)Temperature=0.65;
        if(TopP==0)TopP=0.92;
        if(TopK==0)TopK=40;
        if(RepeatPenalty==0)RepeatPenalty=1;
        if(Stop==null)Stop=new string[0];
    }
}
public sealed class Turn {
    RequestTrace trace;
    internal string TracePath;
    public RequestTrace Trace {
        get{return trace??(TracePath==null?null:Store.ReadTrace(TracePath));}
        set{TracePath=null;trace=value;}
    }
    internal void UseTraceFile(string path){trace=null;TracePath=path;}
    public string Id { get; set; }
    public string Reasoning { get; set; }
    public long CachedInput { get; set; }
    public string TimestampUtc { get; set; }
    public List<ToolStep> ToolSteps { get; set; }
    public TurnMetrics Metrics { get; set; }
    public List<ProjectAttachment> Attachments {get;set;}
    public string User { get; set; }
    public string Answer { get; set; }
    public long Input { get; set; }
    public long Output { get; set; }
    public bool Estimated { get; set; }
    public string Model { get; set; }
    public Turn() { Id=""; Reasoning=""; TimestampUtc=""; Attachments=new List<ProjectAttachment>(); ToolSteps=new List<ToolStep>(); Metrics=new TurnMetrics(); }
}
public sealed class ToolStep {
    public string Id { get; set; }
    public string Name { get; set; }
    public string ArgumentsJson { get; set; }
    public string Output { get; set; }
    public bool IsError { get; set; }
    public long DurationMs { get; set; }
    public ToolStep() { Id=""; Name=""; ArgumentsJson="{}"; Output=""; }
}
public sealed class TurnMetrics {
    public long TtftMs { get; set; }
    public long TotalMs { get; set; }
    public double TokensPerSec { get; set; }
    public long KvReusedTokens { get; set; }
    public long PromptMs { get; set; }
    public long GenMs { get; set; }
}
public sealed class ChatEvent {
    public string Type { get; set; }
    public string Id { get; set; }
    public string TimestampUtc { get; set; }
    public Dictionary<string,object> Payload { get; set; }
    public ChatEvent() { Type=""; Id=""; TimestampUtc=""; Payload=new Dictionary<string,object>(); }
}
public sealed class Chat {
    internal const int MaxAttachments=4;
    internal volatile ChatIndex Index;
    internal int TurnCount {get{var index=Index;return index==null?Turns.Count:index.TurnCount;}}
    void LoadDetails(){if(Index!=null)Store.EnsureLoaded(this);}
    Compaction compaction;
    public Compaction Compaction {get{LoadDetails();return compaction;}set{LoadDetails();compaction=value;}}
    Dictionary<string,object> options;
    public Dictionary<string,object> Options {get{LoadDetails();return options;}set{LoadDetails();options=value;}}
    public string UpdatedAtUtc { get; set; }
    public bool Pinned { get; set; }
    public bool Archived {get;set;}
    public string TrashedAtUtc {get;set;}
    internal bool Visible {get{return !Archived&&String.IsNullOrEmpty(TrashedAtUtc);}}
    internal Dictionary<string,ReplySet> Replies=new Dictionary<string,ReplySet>(StringComparer.Ordinal);
    public string CustomTitle { get; set; }
    Turn pending;
    public Turn Pending {get{LoadDetails();return pending;}set{LoadDetails();pending=value;}}
    PendingRequest pendingRequest;
    internal PendingRequest Recovery {get{LoadDetails();return pendingRequest;}set{LoadDetails();pendingRequest=value;}}
    List<RetryItem> retries;
    internal List<RetryItem> Retries {get{LoadDetails();return retries;}set{LoadDetails();retries=value??new List<RetryItem>();}}
    internal readonly HashSet<string> NextRequestExclusions=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    public string ProjectId { get; set; }
    List<ProjectAttachment> attachments;
    public List<ProjectAttachment> Attachments {get{LoadDetails();return attachments;}set{LoadDetails();attachments=value;}}
    public Space Mode { get; set; }
    public string Id { get; set; }
    string draft;
    public string Draft {get{LoadDetails();return draft;}set{LoadDetails();draft=value;}}
    List<Turn> turns;
    public List<Turn> Turns {get{LoadDetails();return turns;}set{LoadDetails();turns=value;}}
    internal void InstallDetails(Chat loaded) {
        turns=loaded.turns;attachments=loaded.attachments;draft=loaded.draft;pending=loaded.pending;
        options=loaded.options;compaction=loaded.compaction;UpdatedAtUtc=loaded.UpdatedAtUtc;
        pendingRequest=loaded.pendingRequest;retries=loaded.retries;
        Replies=loaded.Replies;
        Index=null;
    }
    public Chat() { Id=Guid.NewGuid().ToString("N"); Turns=new List<Turn>(); Draft=""; Attachments=new List<ProjectAttachment>(); Options=new Dictionary<string,object>(); UpdatedAtUtc="";retries=new List<RetryItem>(); }
    public string Title() {
        if(!String.IsNullOrWhiteSpace(CustomTitle))return CustomTitle;
        var index=Index;
        if(index!=null)return index.PreviewTitle??"新对话";
        var first=Turns.Count==0?Pending:Turns[0];
        if(first==null&&Retries.Count>0)first=Retries[Retries.Count-1].Input;
        string t=first==null?Draft:first.User;
        if(String.IsNullOrWhiteSpace(t)) {
            var files=first==null?Attachments:first.Attachments;
            if(files!=null&&files.Count>0)t=files[0].RelativePath;
        }
        if (String.IsNullOrWhiteSpace(t)) return "新对话";
        t=String.Join(" ",t.Trim().Split((char[])null,StringSplitOptions.RemoveEmptyEntries));
        return t.Length>26 ? t.Substring(0,26)+"…" : t;
    }
    internal void ChangeProject(string id) {
        ProjectId=id;
        Attachments.RemoveAll(a=>!a.InScope(id));
    }
    internal bool HasInput() {
        return !String.IsNullOrWhiteSpace(Draft)||Attachments.Any(a=>a.InScope(ProjectId));
    }
    internal string AttachmentLimitError {
        get{return AttachmentLimit(Attachments.Count(a=>a.InScope(ProjectId)));}
    }
    internal static string AttachmentLimit(int count) {
        return count<=MaxAttachments?null:"当前有 "+count+" 个附件。请移除或排除至最多 "+MaxAttachments+" 个后发送。";
    }
    internal void RestoreInput(string text,IEnumerable<ProjectAttachment> files) {
        if(!String.IsNullOrWhiteSpace(text))Draft=String.IsNullOrWhiteSpace(Draft)?text:text+Environment.NewLine+Environment.NewLine+Draft;
        Attachments=(files??Enumerable.Empty<ProjectAttachment>()).Where(a=>a.InScope(ProjectId)).Concat(Attachments)
            .GroupBy(a=>a.Identity(),StringComparer.OrdinalIgnoreCase).Select(g=>g.Last()).ToList();
    }
    internal void RecoverInterruptedRequest() {
        if(Pending==null)return;
        if(String.IsNullOrEmpty(Pending.Id)||!Turns.Any(t=>t.Id==Pending.Id)) {
            if(Recovery==null)RestoreInput(Pending.User,Pending.Attachments);
            else AddRetry(Pending,Recovery,"上次生成在完成前中断。",false);
        }
        Pending=null;Recovery=null;
    }
    internal void AddRetry(Turn input,PendingRequest request,string error,bool changedFiles) {
        if(Retries.Any(item=>item.Input.Id==input.Id))return;
        Retries.Insert(0,new RetryItem{Input=input,Request=request,Error=error,ChangedFiles=changedFiles});
    }
    public void Rename(string value) {
        string name=String.Join(" ",(value??"").Split((char[])null,StringSplitOptions.RemoveEmptyEntries));
        if(name.Length>80 || name.Any(Char.IsControl))throw new ArgumentException("对话名称最多 80 个字符，不能包含控制字符。");
        if(name.Length==0&&Index!=null)LoadDetails();
        CustomTitle=name.Length==0?null:name;
    }
}
public sealed class Extension {
    public string Description {get;set;}
    public string LoadMode {get;set;}
    public string ProjectId {get;set;}
    public string[] Transforms { get; set; }
    public string Kind { get; set; }
    public string Name { get; set; }
    public string Content { get; set; }
    public bool Enabled { get; set; }
}
public sealed class Workspace {
    public List<McpServerConfig> McpServers {get;set;}
    public List<ProviderPreset> Presets {get;set;}
    public string ActivePresetId {get;set;}
    string providerStamp,providerId;
    public bool SendWithShiftEnter {get;set;}
    public ProjectBook Projects {get;set;}
    public Space Mode { get; set; }
    public Profile Profile { get; set; }
    public List<Chat> Chats { get; set; }
    public string Active { get; set; }
    public List<Extension> Extensions { get; set; }
    public Workspace(){Projects=new ProjectBook();Presets=new List<ProviderPreset>();McpServers=new List<McpServerConfig>();}
    string ProfileStamp() {return Store.Json().Serialize(new {Profile.Endpoint,Profile.Model,Profile.ProtectedKey,Profile.Limit,Profile.MaxTokens,Profile.Temperature,Profile.SendStreamOptions,Profile.UseSystemProxy,Profile.Jailbreak,Profile.JailbreakProfile});}
    internal void ImportLegacyProfile() {providerId=ActivePresetId;providerStamp="";}
    public ProviderPreset ActivePreset() {
        SyncPresets();return Mode==Space.Online?Presets.FirstOrDefault(p=>p.Id==ActivePresetId):null;
    }
    internal ProviderPreset PresetForCapabilities() {
        if(Mode!=Space.Online||Presets==null)return null;
        return Presets.FirstOrDefault(p=>p.Id==ActivePresetId&&p.Endpoint==Profile.Endpoint&&p.Model==Profile.Model);
    }
    internal void SyncPresets() {
        if(Mode!=Space.Online)return;
        if(Presets==null)Presets=new List<ProviderPreset>();
        if(Presets.Any(p=>p==null || String.IsNullOrWhiteSpace(p.Id)) || Presets.Select(p=>p.Id).Distinct(StringComparer.Ordinal).Count()!=Presets.Count)
            throw new InvalidDataException("API 预设标识无效或重复。");
        if(Presets.Count==0 && !String.IsNullOrWhiteSpace(Profile.Endpoint)) {
            var migrated=new ProviderPreset {Name="默认预设",Endpoint=Profile.Endpoint,Model=Profile.Model,ProtectedKey=Profile.ProtectedKey,
                MaxTokens=Profile.MaxTokens,Temperature=Profile.Temperature,SendStreamOptions=Profile.SendStreamOptions,UseSystemProxy=Profile.UseSystemProxy,
                Jailbreak=Profile.Jailbreak,JailbreakProfile=Profile.JailbreakProfile};
            Presets.Add(migrated);ActivePresetId=migrated.Id;
        }
        if(Presets.Count==0)return;
        var active=Presets.FirstOrDefault(p=>p.Id==ActivePresetId)??Presets[0];
        ActivePresetId=active.Id;
        if(providerStamp!=null && providerId==active.Id && providerStamp!=ProfileStamp()) {
            string secret=Profile.ProtectedKey;
            if(active.Endpoint!=Profile.Endpoint && secret==active.ProtectedKey)secret="";
            active.Endpoint=Profile.Endpoint;active.Model=Profile.Model;active.ProtectedKey=secret;
            active.ContextLimit=Profile.Limit;active.MaxTokens=Profile.MaxTokens;active.Temperature=Profile.Temperature;
            active.SendStreamOptions=Profile.SendStreamOptions;active.UseSystemProxy=Profile.UseSystemProxy;
            active.Jailbreak=Profile.Jailbreak;active.JailbreakProfile=Profile.JailbreakProfile;
        }
        if(active.ContextLimit<=0)active.ContextLimit=128000;
        Profile.Endpoint=active.Endpoint;Profile.Model=active.Model;Profile.ProtectedKey=active.ProtectedKey;
        Profile.Limit=active.ContextLimit;Profile.MaxTokens=active.MaxTokens;Profile.Temperature=active.Temperature;
        Profile.SendStreamOptions=active.SendStreamOptions;Profile.UseSystemProxy=active.UseSystemProxy;
        Profile.JailbreakProfile=active.JailbreakProfile;
        Profile.Jailbreak=active.Jailbreak && !String.IsNullOrEmpty(active.JailbreakProfile);
        providerStamp=ProfileStamp();providerId=active.Id;
    }
    public void SelectPreset(string id) {
        if(Mode!=Space.Online)throw new InvalidOperationException("仅联网模式可切换 API 预设。");
        SyncPresets();
        if(!Presets.Any(p=>p.Id==id))throw new ArgumentException("API 预设不存在。");
        ActivePresetId=id;providerStamp=null;SyncPresets();
    }
    public Chat Current() { return Chats.First(c=>c.Id==Active); }
    internal void SelectVisibleChat() {
        if(Chats.Any(c=>c.Id==Active&&c.Visible))return;
        var next=Chats.FirstOrDefault(c=>c.Visible);
        if(next==null)NewChat();else Active=next.Id;
    }
    public void NewChat() { var c=new Chat { Mode=Mode,ProjectId=Projects.Selected }; Chats.Insert(0,c); Active=c.Id; }
}
public static partial class Store {
    public static JavaScriptSerializer Json() { return new JavaScriptSerializer { MaxJsonLength=Int32.MaxValue }; }
    public static Workspace Fresh(Space mode) {
        var w=new Workspace { Mode=mode, Profile=new Profile { Endpoint=mode==Space.Local ? "" : "https://api.openai.com/v1", Model="", Limit=8192 }, Chats=new List<Chat>(), Extensions=new List<Extension>() };
        w.Extensions.Add(new Extension { Kind="plugin", Name="整理为清单", Content="请将以下内容整理为可执行的清单。\n\n{{input}}", Enabled=false });
        w.Extensions.Add(new Extension { Kind="skill", Name="代码审阅", Content="审阅代码时，优先指出会影响正确性的问题。说明触发条件，并给出最小修改建议。", Enabled=false });
        w.SyncPresets();w.NewChat(); return w;
    }
    public static string DirectoryFor(Space mode) {
        CheckMode(mode);
        if(RootOverride!=null)return Path.Combine(RootOverride,mode==Space.Local?"local":"online");
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"L1nyux Harness",mode==Space.Local ? "local" : "online");
    }
    internal static void Validate(Workspace w,Space mode) {
        CheckMode(mode);
        if(w==null || w.Mode!=mode || w.Profile==null || w.Extensions==null || w.Chats==null || w.Chats.Count==0 || w.Chats.Any(c=>c==null || c.Mode!=mode || (c.Index==null&&c.Turns==null)) || !w.Chats.Any(c=>c.Id==w.Active))
            throw new InvalidDataException("工作区数据无效。请检查工作区文件及其备份。");
        if(w.Projects==null) w.Projects=new ProjectBook();
        if(w.McpServers==null)w.McpServers=new List<McpServerConfig>();
        if(mode==Space.Local) {
            w.Profile.NormalizeLocalDefaults();
            if(String.IsNullOrEmpty(w.Profile.JailbreakProfile))w.Profile.Jailbreak=false;
        }
        else w.SyncPresets();
        if(w.Projects.Items==null) w.Projects.Items=new List<Project>();
        if(w.Chats.Select(c=>c.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=w.Chats.Count)
            throw new InvalidDataException("会话标识重复。");
        foreach(var c in w.Chats) {
            CheckChatId(c.Id);
            if(c.Index!=null)continue;
            if(c.Attachments==null) c.Attachments=new List<ProjectAttachment>();
            if(c.Options==null) c.Options=new Dictionary<string,object>();
            foreach(var turn in c.Turns) NormalizeTurn(turn);
            if(c.Pending!=null) NormalizeTurn(c.Pending);
        }
    }
    internal static void RecoverPending(Workspace w) {
        foreach(var chat in w.Chats.Where(c=>c.Index==null&&c.Pending!=null))chat.RecoverInterruptedRequest();
    }
    internal static void WriteFile(string path,string content,bool preserveBackup=false) {
        lock(StorageGate) {
        CheckStoragePath(path);
        Directory.CreateDirectory(FileIoPath(Path.GetDirectoryName(path)));
        var tmp=FileIoPath(TemporarySibling(path));
        string backup=preserveBackup?null:FileIoPath(path+".bak");
        path=FileIoPath(path);
        try {
        using(var stream=new FileStream(tmp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
        using(var writer=new StreamWriter(stream,new UTF8Encoding(false))) {
            writer.Write(content); writer.Flush(); stream.Flush(true);
        }
        if(File.Exists(path)) File.Replace(tmp,path,backup,true); else File.Move(tmp,path);
        } finally {if(File.Exists(tmp))File.Delete(tmp);}
        }
    }
    internal static string TemporarySibling(string path) {
        return Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path)),".l1nyux-"+Guid.NewGuid().ToString("N")+".tmp");
    }
    internal static string FileIoPath(string path,bool extended=false) {
        if(!extended&&path.Length<240)return path;
        string full=Path.GetFullPath(path);
        return full.Length>2&&full[1]==':'&&full[2]=='\\'?@"\\?\"+full:full;
    }
    static string StartupFile {get{return Path.Combine(Path.GetDirectoryName(DirectoryFor(Space.Local)),"startup.txt");}}
    public static Space StartupMode() {
        try {return File.ReadAllText(StartupFile).Trim()=="Online"?Space.Online:Space.Local;}
        catch(IOException){return Space.Local;}
        catch(UnauthorizedAccessException){return Space.Local;}
    }
    public static void RememberMode(Space mode) {WriteFile(StartupFile,mode.ToString());}
    static string ThemeFile {get{return Path.Combine(Path.GetDirectoryName(DirectoryFor(Space.Local)),"theme.txt");}}
    public static bool DarkTheme() {
        try {return String.Equals(File.ReadAllText(ThemeFile).Trim(),"Dark",StringComparison.OrdinalIgnoreCase);}
        catch(IOException){return false;}
        catch(UnauthorizedAccessException){return false;}
    }
    public static void RememberTheme(bool dark) {WriteFile(ThemeFile,dark?"Dark":"Light");}
    public static string Encrypt(string key) {
        return String.IsNullOrEmpty(key) ? "" : Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(key),null,DataProtectionScope.CurrentUser));
    }
    public static string Decrypt(string blob) {
        if(String.IsNullOrEmpty(blob)) return "";
        try {
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(blob),null,DataProtectionScope.CurrentUser));
        } catch(CryptographicException) {
            throw new InvalidOperationException("已保存的凭证无法在当前 Windows 账户解密，请重新填写并保存。");
        } catch(FormatException) {
            throw new InvalidOperationException("已保存的凭证格式无效，请重新填写并保存。");
        }
    }
}
}
