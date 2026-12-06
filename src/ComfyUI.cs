using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Map=System.Collections.Generic.Dictionary<string,object>;

namespace L1nyux {
public sealed class ComfyConfig {
    public string Url {get;set;}
    public bool Local {get;set;} public bool Online {get;set;} public bool Gemini {get;set;}
    public ComfyConfig(){Url="http://127.0.0.1:8188";Local=true;Online=true;Gemini=true;}
    public static string SettingsPath {get{return Path.Combine(Path.GetDirectoryName(Store.DirectoryFor(Space.Local)),"comfyui.json");}}
    public static string ValidateUrl(string value) {
        Uri uri;
        if(!Uri.TryCreate((value??"").Trim(),UriKind.Absolute,out uri)||uri.Scheme!="http"||
            !(uri.Host=="127.0.0.1"||uri.Host=="localhost")||uri.Port<1||uri.UserInfo!=""||uri.Query!=""||uri.Fragment!=""||uri.AbsolutePath!="/")
            throw new ArgumentException("ComfyUI 地址须为 http://127.0.0.1:端口（或 localhost）。");
        return "http://127.0.0.1:"+uri.Port;
    }
    public static ComfyConfig Load() {
        Store.CheckStoragePath(SettingsPath);
        if(!File.Exists(SettingsPath))return new ComfyConfig();
        var config=Store.Json().Deserialize<ComfyConfig>(File.ReadAllText(SettingsPath,Encoding.UTF8));
        if(config==null)throw new InvalidDataException("ComfyUI 配置无效，请重新保存连接设置。");
        config.Url=ValidateUrl(config.Url);return config;
    }
    public void Save(){Url=ValidateUrl(Url);Store.WriteFile(SettingsPath,Store.Json().Serialize(this));}
    public bool Enabled(Space mode){return mode==Space.Local?Local:Online;}
}

public sealed class ComfyToolProvider : IToolProvider {
    readonly ComfyConfig config;
    readonly string expectedProjectIdentity;
    public ComfyToolProvider(ComfyConfig config):this(config,null) {}
    internal ComfyToolProvider(ComfyConfig config,string expectedProjectIdentity) {
        this.config=Store.Json().Deserialize<ComfyConfig>(Store.Json().Serialize(config));
        this.config.Url=ComfyConfig.ValidateUrl(this.config.Url);
        this.expectedProjectIdentity=expectedProjectIdentity;
    }
    public IEnumerable<ToolSpec> ListTools() {
        using(var stream=Assembly.GetExecutingAssembly().GetManifestResourceStream("ComfyTools.json"))
        using(var reader=new StreamReader(stream)) {
            foreach(Map spec in (IEnumerable)Store.Json().DeserializeObject(reader.ReadToEnd()))
                yield return new ToolSpec {Name=(string)spec["name"],Source="builtin",Description=(string)spec["description"],
                    IsWrite=(bool)spec["write"],ParametersSchemaJson=Store.Json().Serialize(spec["parameters"])};
        }
    }
    // Expand workflow files before approval so the actual graph can be reviewed.
    internal static void PrepareApproval(ToolCallRequest call,ToolContext context) {
        var args=WorkspaceToolProvider.Arguments(call);
        if(WorkspaceToolProvider.Arg(args,"action")=="upload") {
            string source=WorkspaceToolProvider.Resolve(context.Project,WorkspaceToolProvider.Arg(args,"path"));
            if(new FileInfo(source).Length>16*1024*1024)throw new IOException("上传图片最多 16 MiB。");
            using(var stream=File.OpenRead(source))using(var sha=SHA256.Create())args["source_sha256"]=BitConverter.ToString(sha.ComputeHash(stream)).Replace("-","").ToLowerInvariant();
            call.ArgumentsJson=Store.Json().Serialize(args);
        }
        if(WorkspaceToolProvider.Arg(args,"action")=="run"&&!String.IsNullOrEmpty(WorkspaceToolProvider.Arg(args,"path"))) {
            object inline;
            if(args.TryGetValue("workflow",out inline)&&inline is Map&&((Map)inline).Count>0)throw new ArgumentException("workflow 与 path 须二选一。");
            string path=WorkspaceToolProvider.Resolve(context.Project,WorkspaceToolProvider.Arg(args,"path"));
            if(new FileInfo(path).Length>1024*1024)throw new IOException("工作流最多 1 MiB。");
            args["workflow"]=Store.Json().DeserializeObject(File.ReadAllText(path,Encoding.UTF8));
            args.Remove("path");call.ArgumentsJson=Store.Json().Serialize(args);
        }
    }
    public async Task<ToolCallResult> ExecuteAsync(ToolCallRequest request,ToolContext context,CancellationToken token) {
        var args=WorkspaceToolProvider.Arguments(request);
        string sourceHash=WorkspaceToolProvider.Arg(args,"source_sha256");args.Remove("source_sha256");
        string action=WorkspaceToolProvider.Arg(args,"action"),readPath=null,savePath=null;
        if(action=="upload"||(action=="run"&&!String.IsNullOrEmpty(WorkspaceToolProvider.Arg(args,"path"))))
            readPath=WorkspaceToolProvider.Resolve(context.Project,WorkspaceToolProvider.Arg(args,"path"));
        if(action=="download") {
            savePath=WorkspaceToolProvider.Resolve(context.Project,WorkspaceToolProvider.Arg(args,"destination"),true);
            if(expectedProjectIdentity!=null&&ComfyTaskStore.ProjectIdentity(context.Project.Path)!=expectedProjectIdentity)
                throw new IOException("保存目标的项目目录已变更。");
            if(File.Exists(savePath)||!Directory.Exists(Path.GetDirectoryName(savePath)))throw new IOException("下载目标须为已有项目目录中的新文件。");
        }
        object track=null;
        if(request.Name=="comfyui_control"&&(action=="run"||action=="cancel")) {
            Store.CheckStoragePath(action=="run"?ComfyTaskStore.Submissions:ComfyTaskStore.Cancellations);
            track=new {directory=ComfyTaskStore.Submissions,Source=context.Mode==Space.Local?"Local":"API",
                ProjectId=context.Project==null?null:context.Project.Id,ProjectName=context.Project==null?null:context.Project.Name,
                ProjectPath=context.Project==null?null:context.Project.Path,
                ProjectIdentity=action=="run"&&context.Project!=null?ComfyTaskStore.ProjectIdentity(context.Project.Path):null,context.ChatId};
        }
        var response=await InvokeAsync(new {url=config.Url,tool=request.Name,arguments=args,read_path=readPath,save_path=savePath,
            project_root=context.Project==null?null:context.Project.Path,project_identity=expectedProjectIdentity,source_hash=sourceHash,track},token).ConfigureAwait(false);
        object error;
        if(response.TryGetValue("error",out error))return new ToolCallResult {IsError=true,Content=Convert.ToString(error)};
        var value=response["result"] as Map;
        string state=value==null?null:WorkspaceToolProvider.Arg(value,"status");
        var result=new ToolCallResult {Content=Store.Json().Serialize(response["result"]),IsError=state=="failed"||state=="error"||state=="confirmation"};
        if(savePath!=null)result.ModifiedPaths.Add(WorkspaceToolProvider.Arg(args,"destination"));
        return result;
    }
    internal async Task<T> TaskQueryAsync<T>(string tool,object arguments,CancellationToken token) {
        var response=await InvokeAsync(new {url=config.Url,tool,arguments},token,tool=="task_preview"?12*1024*1024:2*1024*1024).ConfigureAwait(false);
        object error,offline;
        if(response.TryGetValue("error",out error)) {
            if(response.TryGetValue("connection_unavailable",out offline)&&Equals(offline,true))throw new ComfyConnectionException(Convert.ToString(error));
            throw new InvalidDataException(Convert.ToString(error));
        }
        return Store.Json().ConvertToType<T>(response["result"]);
    }
    static async Task<Map> InvokeAsync(object request,CancellationToken token,int maximum=2*1024*1024) {
        string runtime=await Task.Run(()=>GeminiRuntime.ExpandRuntime(),token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var info=new ProcessStartInfo(Path.Combine(runtime,"python.exe"),"-I -B -u comfy_bridge.py") {
            WorkingDirectory=runtime,UseShellExecute=false,CreateNoWindow=true,WindowStyle=ProcessWindowStyle.Hidden,
            RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true,StandardOutputEncoding=Encoding.UTF8,StandardErrorEncoding=Encoding.UTF8
        };
        using(var timeout=CancellationTokenSource.CreateLinkedTokenSource(token))
        using(var proc=new Process {StartInfo=info}) {
            timeout.CancelAfter(TimeSpan.FromSeconds(35));ProcessGuard.Start(proc);
            using(timeout.Token.Register(()=>{try{if(!proc.HasExited)proc.Kill();}catch(InvalidOperationException){}catch(System.ComponentModel.Win32Exception){}})) {
                var errors=ReadBounded(proc.StandardError,timeout.Token,16384);
                var output=ReadBounded(proc.StandardOutput,timeout.Token,maximum);
                var body=Encoding.UTF8.GetBytes(Store.Json().Serialize(request));
                try {
                    await proc.StandardInput.BaseStream.WriteAsync(body,0,body.Length,timeout.Token).ConfigureAwait(false);proc.StandardInput.Close();
                    string json=await output.ConfigureAwait(false);await errors.ConfigureAwait(false);timeout.Token.ThrowIfCancellationRequested();
                    var response=Store.Json().Deserialize<Map>(json);
                    if(response==null)throw new IOException("ComfyUI 适配器未返回结果。");
                    return response;
                } catch(Exception) {
                    token.ThrowIfCancellationRequested();
                    if(timeout.IsCancellationRequested)throw new ComfyConnectionException("ComfyUI 请求超时。若刚提交任务，请在任务中心查询队列或历史，避免重复生成。");throw;
                } finally {
                    try{if(!proc.HasExited)proc.Kill();}catch(InvalidOperationException){}catch(System.ComponentModel.Win32Exception){}
                }
            }
        }
    }
    static async Task<string> ReadBounded(StreamReader reader,CancellationToken token,int maximum) {
        var result=new StringBuilder();var buffer=new char[4096];int n;
        while((n=await reader.ReadAsync(buffer,0,buffer.Length).ConfigureAwait(false))>0){token.ThrowIfCancellationRequested();if(result.Length+n>maximum)throw new IOException("ComfyUI 适配器响应超过限制。");result.Append(buffer,0,n);}
        return result.ToString();
    }
}

internal sealed class ComfyConnectionException : IOException {
    internal ComfyConnectionException(string message):base(message){}
}

public sealed partial class MainWindow {
    bool ComfyAvailable(){try{return ComfyConfig.Load().Enabled(w.Mode);}catch{return false;}}
    void BuildComfySettings(StackPanel panel) {
        ComfyConfig previous;
        try{previous=ComfyConfig.Load();}catch(Exception e){previous=new ComfyConfig();Notice(e.Message);}
        var section=new StackPanel();var title=Label("ComfyUI 连接",16,TextHeadingHex());title.FontWeight=FontWeights.SemiBold;section.Children.Add(title);Gap(section,5);
        var help=Label("三个模式共用本机连接。可查询模型与节点、提交工作流、管理任务、上传图片及下载结果；生成与变更操作按现有权限审批。",12.5,TextSecondaryHex());help.TextWrapping=TextWrapping.Wrap;section.Children.Add(help);
        var url=new TextBox {Text=previous.Url,FontFamily=MonoFont};Field(section,"ComfyUI 服务地址",url);
        var local=new CheckBox {Content="本地模式",IsChecked=previous.Local,Margin=new Thickness(0,0,16,0)};
        var online=new CheckBox {Content="API 模式",IsChecked=previous.Online,Margin=new Thickness(0,0,16,0)};
        var web=new CheckBox {Content="Gemini 模式",IsChecked=previous.Gemini};
        var choices=new WrapPanel();choices.Children.Add(local);choices.Children.Add(online);choices.Children.Add(web);section.Children.Add(choices);Gap(section,10);
        var buttons=new WrapPanel();var status=Label("",12.5,TextSecondaryHex());status.TextWrapping=TextWrapping.Wrap;
        buttons.Children.Add(Btn("保存连接",()=>{try{new ComfyConfig {Url=url.Text,Local=local.IsChecked==true,Online=online.IsChecked==true,Gemini=web.IsChecked==true}.Save();status.Text="已保存，后续工具调用使用新设置。";}catch(Exception e){status.Text=e.Message;}},true));
        var test=ChipBtn("测试连接",async()=>{
            try{status.Text="正在连接…";using(var cts=new CancellationTokenSource(TimeSpan.FromSeconds(40))) {
                var result=await new ComfyToolProvider(new ComfyConfig {Url=ComfyConfig.ValidateUrl(url.Text)}).ExecuteAsync(
                    new ToolCallRequest {Name="comfyui_query",ArgumentsJson="{\"action\":\"status\"}"},new ToolContext(),cts.Token);
                status.Text=result.IsError?result.Content:"连接成功，ComfyUI 服务可用。";
            }}catch(Exception e){status.Text=e.Message;}
        });test.Margin=new Thickness(8,0,0,0);buttons.Children.Add(test);section.Children.Add(buttons);Gap(section,5);section.Children.Add(status);panel.Children.Add(Card(section));Gap(panel,12);
    }
}
}
