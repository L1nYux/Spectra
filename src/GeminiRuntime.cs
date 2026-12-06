using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace L1nyux {
public sealed class GeminiConfig {
    public bool QuickTunnel {get;set;}
    public string Project {get;set;}
    public string Origin {get;set;}
    public string TunnelPath {get;set;}
    public string ProtectedTunnelToken {get;set;}
    public string ProtectedPin {get;set;}
    public string ProtectedSecret {get;set;}
    public string StateId {get;set;}
}
public sealed class GeminiRuntime : IDisposable {
    public const int Port=8766;
    const uint HandleFlagInherit=1;
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool SetHandleInformation(IntPtr handle,uint mask,uint flags);
    static readonly string OpenSsh=Path.Combine(Environment.SystemDirectory,"OpenSSH","ssh.exe");
    static readonly string Root=Path.Combine(Path.GetDirectoryName(Store.DirectoryFor(Space.Local)),"gemini");
    static readonly string SettingsPath=Path.Combine(Root,"settings.json");
    static readonly string ProjectsPath=Path.Combine(Root,"projects.json");
    static readonly string CodexDirectory=Path.Combine(Root,"codex");
    static readonly string FileCheckpoints=Path.Combine(Root,"file-checkpoints");
    readonly string instance=Guid.NewGuid().ToString("N");
    Process lsm,tunnel;
    SafeFileHandle lsmTree;
    Socket portReservation;
    string liveState;
    string codexControl;
    public string LiveOrigin {get;private set;}
    public int LivePort {get;private set;}

    public static GeminiConfig Load() {
        return (File.Exists(SettingsPath) ? Store.Json().Deserialize<GeminiConfig>(File.ReadAllText(SettingsPath)) : null) ?? new GeminiConfig();
    }
    public static ProjectBook LoadProjects() {
        var stored=ReadProjects();
        if(stored!=null)return new ProjectBook {Items=stored.Items??new List<Project>(),Selected=stored.Selected};
        var book=new ProjectBook();
        var legacy=Load().Project;
        if(!String.IsNullOrWhiteSpace(legacy) && Directory.Exists(legacy)) {
            try {book.Selected=book.Add(Path.GetFileName(legacy.TrimEnd('\\')),legacy).Id;}
            catch(ArgumentException){}
            catch(IOException){}
        }
        return book;
    }
    sealed class ProjectFile {
        public string Selected {get;set;}
        public List<Project> Items {get;set;}
        public string Generation {get;set;}
    }
    static ProjectFile ReadProjects() {
        return File.Exists(ProjectsPath)?Store.Json().Deserialize<ProjectFile>(File.ReadAllText(ProjectsPath)):null;
    }
    static string PersistProjects(ProjectBook book) {
        var previous=ReadProjects();
        var old=previous==null||previous.Items==null?null:previous.Items.FirstOrDefault(p=>p.Id==previous.Selected);
        var active=book.Find(book.Selected);
        string path=active==null?null:ValidateProject(active.Path);
        string generation=previous!=null && previous.Selected==book.Selected &&
            String.Equals(old==null?null:old.Path,path,StringComparison.OrdinalIgnoreCase) && !String.IsNullOrEmpty(previous.Generation)
            ? previous.Generation : Guid.NewGuid().ToString("N");
        Store.WriteFile(ProjectsPath,Store.Json().Serialize(new ProjectFile{Selected=book.Selected,Items=book.Items,Generation=generation}));
        return generation;
    }
    public static void SaveProjects(ProjectBook book) {PersistProjects(book);}

    internal sealed class CodexSettings {
        public bool Enabled {get;set;}
        public string Executable {get;set;}
        public string Sha256 {get;set;}
        public string Revision {get;set;}
    }
    internal sealed class CodexTask {
        public string job_id {get;set;}
        public int round {get;set;}
        public string status {get;set;}
        public string title {get;set;}
        public string project_id {get;set;}
        public string reason {get;set;}
        public string result {get;set;}
        public string approval_id {get;set;}
        public string change_path {get;set;}
        public string change_status {get;set;}
        public string change_reason {get;set;}
    }
    internal sealed class CodexSnapshot {
        public string instance {get;set;}
        public List<Dictionary<string,object>> approvals {get;set;}
        public List<CodexTask> tasks {get;set;}
        public string unavailable {get;set;}
    }
    static string CodexSettingsPath {get{return Path.Combine(CodexDirectory,"settings.json");}}
    internal static CodexSettings LoadCodexSettings() {
        return ReadLocalJson<CodexSettings>(CodexSettingsPath) ?? new CodexSettings();
    }
    internal static string CodexLoginCommand() {
        var settings=LoadCodexSettings();
        if(!settings.Enabled||String.IsNullOrWhiteSpace(settings.Executable))
            throw new InvalidOperationException("请先保存启用后的 Codex 设置。");
        string executable="'"+settings.Executable.Replace("'","''")+"'";
        string home="'"+Path.Combine(CodexDirectory,"home").Replace("'","''")+"'";
        return "& { $priorSpectraCodexHome = $env:CODEX_HOME; try { $env:CODEX_HOME = "+home+
            "; & "+executable+" -c 'cli_auth_credentials_store=file' login } finally { $env:CODEX_HOME = $priorSpectraCodexHome } }";
    }
    internal static void SaveCodexSettings(bool enabled,string executable) {
        var previous=LoadCodexSettings();
        string path=String.IsNullOrWhiteSpace(executable)?null:executable.Trim();
        string digest=path==previous.Executable?previous.Sha256:null;
        if(enabled) {
            if(path==null)throw new ArgumentException("请先选择信任的官方 codex.exe。");
            path=LocalRuntime.ValidateLocalPath(executable);
            if(!String.Equals(Path.GetFileName(path),"codex.exe",StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("请选择信任的官方 codex.exe。");
            using(var sha=SHA256.Create())
            using(var stream=File.OpenRead(path))
                digest=BitConverter.ToString(sha.ComputeHash(stream)).Replace("-","").ToLowerInvariant();
        }
        if(previous.Enabled==enabled&&previous.Executable==path&&previous.Sha256==digest)return;
        Store.WriteFile(CodexSettingsPath,Store.Json().Serialize(new CodexSettings{
            Enabled=enabled,Executable=path,Sha256=digest,Revision=Guid.NewGuid().ToString("N")
        }));
    }
    static T ReadLocalJson<T>(string path) where T:class {
        try {
            using(var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete))
            using(var reader=new StreamReader(stream))return Store.Json().Deserialize<T>(reader.ReadToEnd());
        } catch(IOException){return null;}
        catch(UnauthorizedAccessException){return null;}
        catch(ArgumentException){return null;}
        catch(InvalidOperationException){return null;}
    }
    internal static CodexSnapshot ReadCodexSnapshot() {return ReadLocalJson<CodexSnapshot>(Path.Combine(CodexDirectory,"desktop.json"));}
    internal bool OwnsCodexSnapshot(CodexSnapshot snapshot) {return Running&&snapshot!=null&&snapshot.instance==instance;}
    internal void CancelCodex(CodexTask task) {
        Guid id;
        if(codexControl==null||!Running||!Guid.TryParseExact(task.job_id,"N",out id)||task.round<1||task.round>2)return;
        Store.WriteFile(Path.Combine(codexControl,"cancel-"+id.ToString("N")+"-"+task.round+".json"),"{}");
    }
    public static string ValidateOrigin(string value) {
        Uri uri;
        if(!Uri.TryCreate((value??"").Trim(),UriKind.Absolute,out uri) || uri.Scheme!="https" ||
            uri.IsLoopback || uri.HostNameType!=UriHostNameType.Dns || uri.Host.IndexOf('.')<0 ||
            uri.AbsolutePath!="/" || uri.Query!="" || uri.Fragment!="" || uri.UserInfo!="")
            throw new ArgumentException("请输入公开 HTTPS 域名，例如 https://mcp.example.com。");
        return uri.GetLeftPart(UriPartial.Authority);
    }
    static bool Contains(string root,string candidate) {
        string prefix=root.TrimEnd('\\','/')+Path.DirectorySeparatorChar;
        return (candidate.TrimEnd('\\','/')+Path.DirectorySeparatorChar).StartsWith(prefix,StringComparison.OrdinalIgnoreCase);
    }
    public static string ValidateProject(string value) {
        var path=LocalRuntime.ValidateLocalPath((value??"").Trim());
        if(!Directory.Exists(path) || String.Equals(path,Path.GetPathRoot(path),StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("请选择磁盘下的一个工程目录。");
        string data=Path.GetDirectoryName(Store.DirectoryFor(Space.Local));
        string home=Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string windows=Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if(Contains(data,path) || Contains(path,data) || Contains(path,home) || Contains(windows,path))
            throw new ArgumentException("请选择具体工程目录。Windows 系统目录、用户根目录和 Harness 数据目录不能共享。");
        return path;
    }
    static string RandomSecret(int size) {
        var data=new byte[size];
        using(var rng=RandomNumberGenerator.Create())rng.GetBytes(data);
        return BitConverter.ToString(data).Replace("-","").ToLowerInvariant();
    }
    public static void Save(GeminiConfig cfg,GeminiConfig previous) {
        cfg.Project=ValidateProject(cfg.Project);cfg.Origin=ValidateOrigin(cfg.Origin);
        if(!cfg.QuickTunnel && cfg.ProtectedTunnelToken!=null && cfg.ProtectedTunnelToken!="" && String.IsNullOrWhiteSpace(cfg.TunnelPath))
            throw new ArgumentException("使用命名隧道 Token 时请指定 cloudflared.exe。");
        if(!cfg.QuickTunnel && !String.IsNullOrWhiteSpace(cfg.TunnelPath)) {
            cfg.TunnelPath=LocalRuntime.ValidateLocalPath(cfg.TunnelPath);
            if(!File.Exists(cfg.TunnelPath) || !String.Equals(Path.GetFileName(cfg.TunnelPath),"cloudflared.exe",StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("请选择官方 cloudflared.exe 文件。");
            if(String.IsNullOrWhiteSpace(cfg.ProtectedTunnelToken))
                throw new ArgumentException("请输入命名隧道 Token，或清空 cloudflared 路径使用已有 HTTPS 通道。");
        }
        bool same=cfg.Origin==previous.Origin &&
            !String.IsNullOrWhiteSpace(previous.ProtectedPin) && !String.IsNullOrWhiteSpace(previous.ProtectedSecret) &&
            !String.IsNullOrWhiteSpace(previous.StateId);
        cfg.ProtectedPin=same?previous.ProtectedPin:Store.Encrypt(RandomSecret(18));
        cfg.ProtectedSecret=same?previous.ProtectedSecret:Store.Encrypt(RandomSecret(32));
        cfg.StateId=same?previous.StateId:Guid.NewGuid().ToString("N");
        Store.WriteFile(SettingsPath,Store.Json().Serialize(cfg));
    }
    static bool HasCloudflare {get{
        using(var stream=Assembly.GetExecutingAssembly().GetManifestResourceStream("cloudflared.exe"))return stream!=null;
    }}
    public static bool HasQuickTunnel {get{return HasCloudflare || File.Exists(OpenSsh);}}
    static string QuickClient() {
        const string hash="555b46c85582461d189cac30d14ad05480d612613801be9f110b8ce08c5b2113";
        string dir=Path.Combine(Root,"tunnel",hash.Substring(0,16));
        Directory.CreateDirectory(dir);
        string executable=Path.Combine(dir,"cloudflared.exe");
        using(var sha=SHA256.Create()) {
            if(File.Exists(executable)) {
                using(var f=File.OpenRead(executable)){
                    string existing=BitConverter.ToString(sha.ComputeHash(f)).Replace("-","").ToLowerInvariant();
                    if(existing==hash)return executable;
                }
            }
            string temp=executable+"."+Guid.NewGuid().ToString("N")+".tmp";
            using(var resource=Assembly.GetExecutingAssembly().GetManifestResourceStream("cloudflared.exe")) {
                if(resource==null)throw new InvalidOperationException("此构建缺少 Cloudflare 临时隧道组件。");
                string actual=BitConverter.ToString(sha.ComputeHash(resource)).Replace("-","").ToLowerInvariant();
                if(actual!=hash)throw new InvalidOperationException("隧道客户端校验失败。");
                resource.Position=0;
                try {
                    using(var f=File.Create(temp)) {resource.CopyTo(f);f.Flush(true);}
                    if(File.Exists(executable))File.Replace(temp,executable,null);else File.Move(temp,executable);
                } finally {if(File.Exists(temp)) File.Delete(temp);}
            }
        }
        return executable;
    }
    static Socket ReservePort(int port) {
        var socket=new Socket(AddressFamily.InterNetwork,SocketType.Stream,ProtocolType.Tcp);
        try {
            // A redirected tunnel process must not keep the reservation alive after we release it.
            if(!SetHandleInformation(socket.Handle,HandleFlagInherit,0))
                throw new Win32Exception(Marshal.GetLastWin32Error(),"无法保护本机 MCP 端口预留句柄。");
            socket.ExclusiveAddressUse=true;
            socket.Bind(new IPEndPoint(IPAddress.Loopback,port));
            return socket;
        } catch {
            socket.Dispose();
            throw;
        }
    }
    void SelectPort(bool quick) {
        if(portReservation!=null) return;
        try {portReservation=ReservePort(Port);}
        catch(SocketException e) {
            if(e.SocketErrorCode!=SocketError.AddressAlreadyInUse && e.SocketErrorCode!=SocketError.AccessDenied) throw;
            if(!quick)
                throw new InvalidOperationException("固定域名模式无法使用 127.0.0.1:"+Port+"。端口已被其他程序占用或被系统保留，请释放端口后重试。",e);
            portReservation=ReservePort(0);
        }
        LivePort=((IPEndPoint)portReservation.LocalEndPoint).Port;
    }
    void ReleasePort() {
        if(portReservation==null) return;
        portReservation.Dispose();
        portReservation=null;
    }
    static ProcessStartInfo QuickInfo(bool cloudflare,int port) {
        if(cloudflare) {
            var executable=QuickClient();
            var info=StartInfo(executable,"tunnel --no-autoupdate --protocol http2 --url http://127.0.0.1:"+port,Path.GetDirectoryName(executable));
            info.EnvironmentVariables.Remove("TUNNEL_TOKEN");
            info.EnvironmentVariables.Remove("TUNNEL_TOKEN_FILE");
            return info;
        }
        var directory=Path.Combine(Root,"tunnel");
        var knownHosts=Path.Combine(directory,"localhost-run-known-hosts");
        // Host key verified against the service's published ED25519 fingerprint.
        Store.WriteFile(knownHosts,"localhost.run ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAILVqOuSMnyeGDVO1lG6EaG5In/dXABCchhmHKkuRU2s9\n");
        return StartInfo(OpenSsh,"-F NUL -T -o UserKnownHostsFile=localhost-run-known-hosts -o GlobalKnownHostsFile=NUL"+
            " -o StrictHostKeyChecking=yes -o HostKeyAlgorithms=ssh-ed25519 -o IdentityAgent=none -o PubkeyAuthentication=no"+
            " -o BatchMode=yes -o ServerAliveInterval=30 -o ExitOnForwardFailure=yes -R 80:127.0.0.1:"+port+" nokey@localhost.run",directory);
    }
    public async Task<string> StartQuick(CancellationToken cancel) {
        if(lsm!=null || tunnel!=null || portReservation!=null)
            throw new InvalidOperationException("请先停止当前 Gemini 共享。");
        try {
            SelectPort(true);
            int port=LivePort;
            bool cloudflare=HasCloudflare;
            var info=await Task.Run<ProcessStartInfo>(()=>QuickInfo(cloudflare,port),cancel);
            cancel.ThrowIfCancellationRequested();
            string hostname=cloudflare?@"trycloudflare\.com":@"(?:app\.)?lhr\.(?:life|rocks)";
            string publicUrl=@"https://[a-z0-9-]+\."+hostname+@"(?=[\s/\u001b]|$)";
            var ready=new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var tail=new DiagnosticTail();
            tunnel=new Process {StartInfo=info,EnableRaisingEvents=true};
            DataReceivedEventHandler onLine=(s,e)=>{
                if(e.Data==null)return;
                var match=Regex.Match(e.Data,publicUrl,RegexOptions.IgnoreCase);
                if(match.Success)ready.TrySetResult(match.Value);
            };
            tunnel.OutputDataReceived+=onLine;
            tunnel.ErrorDataReceived+=(s,e)=>{
                tail.Record("gemini.tunnel",e.Data);
                onLine(s,e);
            };
            tunnel.Exited+=(s,e)=>ready.TrySetException(new InvalidOperationException("临时 HTTPS 通道退出。"+tail.Detail()));
            ProcessGuard.Start(tunnel);
            tunnel.BeginErrorReadLine();
            tunnel.BeginOutputReadLine();
            using(cancel.Register(()=>ready.TrySetCanceled()))return await ready.Task;
        } catch {
            Dispose();
            throw;
        }
    }
    public void SetProjects(ProjectBook book) {
        if(liveState==null)return;
        string revision=PersistProjects(book);
        Store.WriteFile(Path.Combine(liveState,"project-scope.json"),Store.Json().Serialize(
            new ScopeFile {Active=book.Selected,Version=revision,Projects=book.Items}));
        var pending=PendingProject();
        if(pending!=null && (pending==book.Selected || book.Find(pending)==null))ClearProjectRequest();
    }
    sealed class ScopeFile {
        public string Active {get;set;}
        public string Version {get;set;}
        public List<Project> Projects {get;set;}
    }
    public string PendingProject() {
        if(liveState==null)return null;
        var file=Path.Combine(liveState,"project-request.json");
        if(!File.Exists(file))return null;
        try {
            var request=Store.Json().Deserialize<Dictionary<string,string>>(File.ReadAllText(file));
            return request["id"];
        } catch(IOException) {return null;}
        catch(ArgumentException) {return null;}
        catch(KeyNotFoundException) {return null;}
    }
    public void ClearProjectRequest() {
        if(liveState==null)return;
        try { File.Delete(Path.Combine(liveState,"project-request.json")); }
        catch(IOException) {}
        catch(UnauthorizedAccessException) {}
    }
    public string AuditPath {get{return liveState==null?null:Path.Combine(liveState,"audit.jsonl");}}
    public List<Dictionary<string,object>> PendingCommands() {
        if(liveState==null)return new List<Dictionary<string,object>>();
        var path=Path.Combine(liveState,"pending-approvals.json");
        var pending=(ReadLocalJson<List<Dictionary<string,object>>>(path)??new List<Dictionary<string,object>>())
            .Where(q=>new[]{"command_run","file_write","comfyui_control"}.Contains(Convert.ToString(q["kind"]))).ToList();
        var codex=ReadCodexSnapshot();
        if(OwnsCodexSnapshot(codex)&&codex.approvals!=null)pending.AddRange(codex.approvals);
        return pending;
    }
    internal List<Dictionary<string,object>> UndecidedCommands() {
        var pending=PendingCommands();
        if(liveState==null||pending.Count==0)return pending;
        string path=Path.Combine(liveState,"approval-decisions.json");
        try {
            if(!File.Exists(path))return pending;
            var decisions=Store.Json().Deserialize<List<Dictionary<string,object>>>(File.ReadAllText(path));
            if(decisions==null)return pending;
            var resolved=new HashSet<string>(decisions.Where(item=>item!=null&&item.ContainsKey("id")).Select(item=>Convert.ToString(item["id"])));
            return pending.Where(item=>!resolved.Contains(Convert.ToString(item["id"]))).ToList();
        } catch(IOException){return pending;}catch(ArgumentException){return pending;}
        catch(UnauthorizedAccessException){return pending;}
    }
    public void DecideCommand(string id,ApprovalDecision decision) {
        if(liveState==null)return;
        var current=new HashSet<string>(PendingCommands().Select(q=>Convert.ToString(q["id"])));
        if(!current.Contains(id))return;
        var path=Path.Combine(liveState,"approval-decisions.json");
        var decisions=File.Exists(path)?Store.Json().Deserialize<List<Dictionary<string,object>>>(File.ReadAllText(path)):new List<Dictionary<string,object>>();
        if(decisions.Any(d=>Convert.ToString(d["id"])==id))return;
        decisions.RemoveAll(d=>!current.Contains(Convert.ToString(d["id"])));
        decisions.Add(new Dictionary<string,object>{{"id",id},{"approved",decision.Approved},{"reason",Diagnostics.SafeText(decision.Reason)}});
        Store.WriteFile(path,Store.Json().Serialize(decisions));
    }
    internal sealed class FileChange {
        public string Directory,Id,ProjectId,Status,Path;
        public DateTime Created;
    }
    static IEnumerable<string> CheckpointDirectories(string root) {
        Store.CheckStoragePath(root);
        if(!Directory.Exists(root))return Enumerable.Empty<string>();
        Guid parsed;
        return Directory.GetDirectories(root).Where(p=>Guid.TryParseExact(Path.GetFileName(p),"N",out parsed));
    }
    internal static List<FileChange> FileChangeHistory() {
        var legacy=CheckpointDirectories(Path.Combine(Root,"state")).SelectMany(p=>CheckpointDirectories(Path.Combine(p,"checkpoints")));
        var changes=new List<FileChange>();
        foreach(string directory in CheckpointDirectories(FileCheckpoints).Concat(legacy)) {
            bool committed=File.Exists(Path.Combine(directory,"manifest.json"));
            string record=committed?"manifest.json":"operation.json";
            if(!File.Exists(Path.Combine(directory,record)))continue;
            var item=new FileChange{Directory=directory,Id=Path.GetFileName(directory),Status="unreadable",Created=System.IO.Directory.GetLastWriteTimeUtc(directory)};
            changes.Add(item);
            try {
                var manifest=CheckpointManager.ReadRecord(directory,record);
                item.ProjectId=WorkspaceToolProvider.Arg(manifest,"project_id");
                string created=WorkspaceToolProvider.Arg(manifest,"created_at");
                DateTime date;
                if(DateTime.TryParse(created,System.Globalization.CultureInfo.InvariantCulture,System.Globalization.DateTimeStyles.AdjustToUniversal,out date))item.Created=date;
                var files=Store.Json().Deserialize<List<CheckpointFile>>(Store.Json().Serialize(manifest["files"]));
                item.Path=String.Join(" → ",files.Select(f=>f.Path));
                item.Status=committed?"ok":File.Exists(Path.Combine(directory,"outcome.json"))
                    ?WorkspaceToolProvider.Arg(CheckpointManager.ReadRecord(directory,"outcome.json"),"status")
                    :"recovery_pending";
            } catch(IOException){}catch(UnauthorizedAccessException){}catch(InvalidDataException){}
            catch(ArgumentException){}catch(InvalidOperationException){}catch(KeyNotFoundException){}
        }
        return changes.OrderByDescending(c=>c.Created).ToList();
    }
    public static string Workstyle() {
        using(var stream=Assembly.GetExecutingAssembly().GetManifestResourceStream("GeminiWorkstyle.md"))
        using(var reader=new StreamReader(stream))return reader.ReadToEnd();
    }
    static readonly object runtimeGate=new object();
    internal static string ExpandRuntime() {
        lock(runtimeGate)return ExpandRuntimeCore();
    }
    static string ExpandRuntimeCore() {
        using(var stream=Assembly.GetExecutingAssembly().GetManifestResourceStream("GeminiRuntime.zip"))
        using(var sha=SHA256.Create()) {
            if(stream==null)throw new InvalidOperationException("安装包缺少 Gemini 本地组件。");
            string hash=BitConverter.ToString(sha.ComputeHash(stream)).Replace("-","").ToLowerInvariant();
            string target=Path.Combine(Root,"runtime",hash.Substring(0,24));
            var marker=Path.Combine(target,"ready.txt");
            string markerFile=Store.FileIoPath(marker);
            if(File.Exists(markerFile) && File.ReadAllText(markerFile)==hash && File.Exists(Store.FileIoPath(Path.Combine(target,"python.exe"))))return target;
            string targetDirectory=Store.FileIoPath(target,true);
            if(Directory.Exists(targetDirectory))throw new IOException("Gemini 运行时目录不完整。请重新生成或恢复 "+target+"。");
            string staging=Path.Combine(Path.GetDirectoryName(target),".unpack-"+Guid.NewGuid().ToString("N").Substring(0,16));
            string stagingDirectory=Store.FileIoPath(staging,true);
            Store.CheckStoragePath(staging);
            Directory.CreateDirectory(stagingDirectory);
            try {
                stream.Position=0;
                using(var archive=new ZipArchive(stream,ZipArchiveMode.Read,true))ExtractRuntime(archive,staging);
                Store.WriteFile(Path.Combine(staging,"ready.txt"),hash);
                Directory.Move(stagingDirectory,targetDirectory);
            } finally {
                try {if(Directory.Exists(stagingDirectory))Directory.Delete(stagingDirectory,true);}
                catch(IOException){}catch(UnauthorizedAccessException){}
            }
            return target;
        }
    }
    static void ExtractRuntime(ZipArchive archive,string staging) {
        string root=Path.GetFullPath(staging).TrimEnd(Path.DirectorySeparatorChar)+Path.DirectorySeparatorChar;
        foreach(var entry in archive.Entries) {
            string path=Path.GetFullPath(Path.Combine(root,entry.FullName));
            if(!path.StartsWith(root,StringComparison.OrdinalIgnoreCase)||entry.FullName.IndexOf(':')>=0)
                throw new InvalidDataException("Gemini 运行时归档路径无效。");
            if(String.IsNullOrEmpty(entry.Name))Directory.CreateDirectory(Store.FileIoPath(path));
            else {
                Directory.CreateDirectory(Store.FileIoPath(Path.GetDirectoryName(path)));
                using(var source=entry.Open())
                using(var destination=new FileStream(Store.FileIoPath(path),FileMode.CreateNew,FileAccess.Write,FileShare.None))source.CopyTo(destination);
            }
        }
    }
    static ProcessStartInfo StartInfo(string exe,string args,string cwd) {
        return new ProcessStartInfo(exe,args) {
            UseShellExecute=false,CreateNoWindow=true,WindowStyle=ProcessWindowStyle.Hidden,WorkingDirectory=cwd,
            RedirectStandardOutput=true,RedirectStandardError=true
        };
    }
    static Process Launch(ProcessStartInfo info,string category,DiagnosticTail tail,params string[] secrets) {
        var proc=new Process {StartInfo=info};
        proc.OutputDataReceived+=(s,e)=>{};
        proc.ErrorDataReceived+=(s,e)=>tail.Record(category,e.Data,secrets);
        try {
            ProcessGuard.Start(proc);
            proc.BeginOutputReadLine();proc.BeginErrorReadLine();
            return proc;
        } catch {
            StopProcess(proc);
            throw;
        }
    }
    public async Task Start(GeminiConfig cfg,CancellationToken cancel,ProjectBook projects=null) {
        if(lsm!=null || (!cfg.QuickTunnel && tunnel!=null))
            throw new InvalidOperationException("请先停止当前 Gemini 共享。");
        try {await StartService(cfg,cancel,projects);}
        catch {Dispose();throw;}
    }
    async Task StartService(GeminiConfig cfg,CancellationToken cancel,ProjectBook projects) {
        string project=ValidateProject(cfg.Project);
        string origin=ValidateOrigin(cfg.Origin);
        SelectPort(cfg.QuickTunnel);
        int port=LivePort;
        LiveOrigin=origin;
        string runtime=await Task.Run<string>(()=>ExpandRuntime(),cancel);
        cancel.ThrowIfCancellationRequested();
        var info=StartInfo(Path.Combine(runtime,"python.exe"),"-I -B -u serve.py",runtime);
        foreach(string key in info.EnvironmentVariables.Keys.Cast<string>().Where(k=>k.StartsWith("LOCAL_SHELL_MCP_",StringComparison.OrdinalIgnoreCase)).ToArray())
            info.EnvironmentVariables.Remove(key);
        var environment=new Dictionary<string,string> {
            {"HOST","127.0.0.1"},{"PORT",port.ToString(System.Globalization.CultureInfo.InvariantCulture)},{"MODE","mcp"},{"WORKSPACE_ROOT",project},
            {"PUBLIC_BASE_URL",origin},{"OAUTH_RESOURCE",origin+"/mcp"},{"OAUTH_ADMIN_PIN",Store.Decrypt(cfg.ProtectedPin)},
            {"OAUTH_JWT_SECRET",Store.Decrypt(cfg.ProtectedSecret)},{"AUTH_MODE","oauth"},{"AUTH_BYPASS_LOCALHOST","false"},
            {"REQUIRE_AUTH_FOR_MCP_DISCOVERY","true"},{"ALLOW_FULL_CONTAINER","false"},{"UI_ENABLED","false"},
            {"LIVE_WORKSPACE_ENABLED","false"},{"REMOTE_ENABLED","false"},{"FILE_DOWNLOAD_ENABLED","false"},
            {"STATE_BACKEND","file"},{"STATE_DIR",Path.Combine(Root,"state",cfg.StateId)},
            {"AUDIT_LOG_PATH",Path.Combine(Root,"state",cfg.StateId,"audit.jsonl")}
        };
        if(String.IsNullOrWhiteSpace(environment["OAUTH_ADMIN_PIN"]) || String.IsNullOrWhiteSpace(environment["OAUTH_JWT_SECRET"]))
            throw new InvalidOperationException("请先保存 Gemini 设置以生成 OAuth 凭证。");
        foreach(var item in environment)info.EnvironmentVariables["LOCAL_SHELL_MCP_"+item.Key]=item.Value;
        liveState=environment["STATE_DIR"];
        if(projects!=null) {
            SetProjects(projects);ClearProjectRequest();
            info.EnvironmentVariables["L1NYUX_PROJECT_STATE"]=liveState;
            info.EnvironmentVariables["SPECTRA_CODEX_DIRECTORY"]=CodexDirectory;
            codexControl=Path.Combine(liveState,"codex-control-"+instance);
        } else {
            info.EnvironmentVariables.Remove("L1NYUX_PROJECT_STATE");
            info.EnvironmentVariables.Remove("SPECTRA_CODEX_DIRECTORY");
        }
        info.EnvironmentVariables["L1NYUX_INSTANCE"]=instance;
        info.EnvironmentVariables["L1NYUX_REQUIRE_WRITE_APPROVAL"]="1";
        info.EnvironmentVariables["SPECTRA_FILE_CHECKPOINTS"]=FileCheckpoints;
        info.EnvironmentVariables["SPECTRA_COMFY_SETTINGS"]=ComfyConfig.SettingsPath;
        Store.CheckStoragePath(ComfyTaskStore.Submissions);
        info.EnvironmentVariables["SPECTRA_COMFY_TASKS"]=ComfyTaskStore.Submissions;
        var tail=new DiagnosticTail();
        // Keep the port exclusive until Python is ready to take over the bind.
        ReleasePort();
        lsm=Launch(info,"gemini.lsm",tail,environment["OAUTH_ADMIN_PIN"],environment["OAUTH_JWT_SECRET"]);
        if(codexControl!=null)lsmTree=ProcessGuard.AttachScoped(lsm);
        using(var client=new HttpClient(new HttpClientHandler {UseProxy=false,AllowAutoRedirect=false})) {
            client.Timeout=TimeSpan.FromSeconds(2);
            bool ready=false;
            for(int n=0;n<32;n++) {
                cancel.ThrowIfCancellationRequested();
                if(lsm.HasExited)throw new InvalidOperationException("LSM 未能启动。"+tail.Detail());
                try {ready=await Probe(client,"http://127.0.0.1:"+port,instance,cancel);}
                catch(HttpRequestException){}
                catch(TaskCanceledException){cancel.ThrowIfCancellationRequested();}
                catch(ArgumentException){}
                catch(InvalidOperationException){}
                if(ready)break;
                await Task.Delay(350,cancel);
            }
            if(!ready)throw new InvalidOperationException("等待本机 LSM 端口超时。"+tail.Detail());
        }
        if(!cfg.QuickTunnel && !String.IsNullOrWhiteSpace(cfg.TunnelPath)) {
            var tunnelInfo=StartInfo(cfg.TunnelPath,"tunnel --no-autoupdate run",Path.GetDirectoryName(cfg.TunnelPath));
            string token=Store.Decrypt(cfg.ProtectedTunnelToken);
            tunnelInfo.EnvironmentVariables["TUNNEL_TOKEN"]=token;
            tunnel=Launch(tunnelInfo,"gemini.tunnel",new DiagnosticTail(),token);
        }
    }
    internal static async Task<bool> Probe(HttpClient client,string origin,string expectedInstance,CancellationToken cancel) {
        using(var response=await OnlineStreamDeadline.WaitAsync(client.GetAsync(origin+"/healthz",cancel),cancel,late=>late.Dispose()).ConfigureAwait(false)) {
            if(!response.IsSuccessStatusCode)return false;
            var health=Store.Json().Deserialize<Dictionary<string,object>>(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
            object id;
            return health!=null && health.TryGetValue("instance",out id) && Equals(id,expectedInstance);
        }
    }
    internal GeminiDiagnosticTarget DiagnosticTarget() {
        return new GeminiDiagnosticTarget(LivePort,LiveOrigin,instance);
    }
    public async Task<bool> CheckPublic(string origin,CancellationToken cancel) {
        if(lsm==null || lsm.HasExited || (tunnel!=null && tunnel.HasExited))return false;
        using(var client=new HttpClient(new HttpClientHandler {AllowAutoRedirect=false,UseCookies=false})) {
            client.Timeout=TimeSpan.FromSeconds(8);
            return await Probe(client,ValidateOrigin(origin),instance,cancel);
        }
    }
    public bool Running {get{return lsm!=null && !lsm.HasExited && (tunnel==null || !tunnel.HasExited);}}
    static void StopProcess(Process proc) {
        if(proc==null)return;
        try {if(!proc.HasExited) {proc.Kill();proc.WaitForExit(3000);}}
        catch(InvalidOperationException) {}
        catch(System.ComponentModel.Win32Exception) {}
        finally {proc.Dispose();}
    }
    public void Dispose() {
        try {StopProcess(tunnel);}
        finally {
            tunnel=null;
            try {
                if(codexControl!=null&&lsm!=null&&!lsm.HasExited) {
                    try {
                        Store.WriteFile(Path.Combine(codexControl,"stop.json"),"{}");
                        lsm.WaitForExit(8500);
                    } catch(IOException){}catch(UnauthorizedAccessException){}
                }
            } finally {
                try {StopProcess(lsm);}
                finally {
                    if(lsmTree!=null)lsmTree.Dispose();
                    if(codexControl!=null) {
                        try {
                            foreach(var path in Directory.EnumerateFiles(codexControl,"*.json"))File.Delete(path);
                            Directory.Delete(codexControl);
                        } catch(IOException){}catch(UnauthorizedAccessException){}
                    }
                    ReleasePort();lsm=null;lsmTree=null;liveState=null;codexControl=null;LiveOrigin=null;LivePort=0;
                }
            }
        }
    }
}
}
