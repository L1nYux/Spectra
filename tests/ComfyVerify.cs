using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using L1nyux;
using Map=System.Collections.Generic.Dictionary<string,object>;

internal static partial class Verify {
    static void ComfyChecks(string directory) {
        Check(ComfyConfig.ValidateUrl("http://localhost:8188/")=="http://127.0.0.1:8188","ComfyUI loopback normalization");
        foreach(string url in new[]{"https://remote.example:8188","http://192.168.1.2:8188","http://127.0.0.1:8188/other","http://user:pass@127.0.0.1:8188"})
            Reject(()=>ComfyConfig.ValidateUrl(url),"ComfyUI rejects remote, redirected or credential URLs");
        var cfg=new ComfyConfig {Url="http://127.0.0.1:1",Local=true,Online=true,Gemini=false};cfg.Save();
        var loaded=ComfyConfig.Load();
        Check(loaded.Enabled(Space.Local)&&loaded.Enabled(Space.Online)&&!loaded.Gemini,"ComfyUI settings persist all three mode switches");
        var provider=new ComfyToolProvider(loaded);var specs=provider.ListTools().ToArray();
        Check(specs.Length==2&&!specs.Single(s=>s.Name=="comfyui_query").IsWrite&&specs.Single(s=>s.Name=="comfyui_control").IsWrite,
            "both native modes expose the shared read/write ComfyUI schemas");
        string projectRoot=Path.Combine(directory,"comfy-project");Directory.CreateDirectory(projectRoot);
        var project=new Project {Id="comfy-fixture",Name="Comfy fixture",Path=projectRoot};
        string graph="{\"1\":{\"class_type\":\"TestImage\",\"inputs\":{\"text\":\"审批内容\"}}}";
        File.WriteAllText(Path.Combine(projectRoot,"workflow.json"),graph);
        foreach(var mode in new[]{Space.Local,Space.Online}) {
            var registry=new ToolRegistry();registry.Add(provider);int approvals=0;
            var ctx=new ToolContext {Mode=mode,Project=project,Permission=PermissionMode.ReadOnly,ApprovalGate=(a,t)=>{
                approvals++;return Task.FromResult(new ApprovalDecision{Approved=true});}};
            var denied=registry.ExecuteAsync(new ToolCallRequest{Name="comfyui_control",ArgumentsJson="{\"action\":\"free\"}"},ctx,CancellationToken.None).GetAwaiter().GetResult();
            Check(denied.IsError&&approvals==0,mode+" read-only blocks ComfyUI writes before dispatch");
            ctx.Permission=PermissionMode.AutoApproveWorkspace;
            ctx.ApprovalGate=(a,t)=>{approvals++;Check(a.Detail.Contains("class_type")&&!a.Detail.Contains("workflow.json"),"workflow file expands into reviewed graph");return Task.FromResult(new ApprovalDecision{Approved=false});};
            denied=registry.ExecuteAsync(new ToolCallRequest{Name="comfyui_control",ArgumentsJson="{\"action\":\"run\",\"path\":\"workflow.json\"}"},ctx,CancellationToken.None).GetAwaiter().GetResult();
            Check(denied.IsError&&approvals==1,mode+" workspace auto-approval cannot approve ComfyUI generation");
            ctx.ApprovalGate=(a,t)=>Task.FromResult(new ApprovalDecision{Approved=false});
            var escape=registry.ExecuteAsync(new ToolCallRequest{Name="comfyui_control",ArgumentsJson="{\"action\":\"run\",\"path\":\"../escape.json\"}"},ctx,CancellationToken.None).GetAwaiter().GetResult();
            Check(escape.IsError,mode+" rejects workflow paths outside the project");
        }
        // Port 1 intentionally has no ComfyUI. This verifies the packaged worker and
        // JSON bridge, without touching any user's queue or spending credits.
        using(var cts=new CancellationTokenSource(TimeSpan.FromMinutes(3))) {
            var result=provider.ExecuteAsync(new ToolCallRequest{Name="comfyui_query",ArgumentsJson="{\"action\":\"status\"}"},new ToolContext(),cts.Token).GetAwaiter().GetResult();
            Check(result.IsError&&result.Content.Contains("ComfyUI"),"packaged Python worker returns a structured connection error");
            result=provider.ExecuteAsync(new ToolCallRequest{Name="comfyui_control",ArgumentsJson="{\"action\":\"run\",\"workflow\":{\"nodes\":[]}}"},new ToolContext(),cts.Token).GetAwaiter().GetResult();
            Check(result.IsError&&result.Content.Contains("API"),"packaged worker rejects canvas workflows before contacting ComfyUI");
            var registry=new ToolRegistry();registry.Add(provider);
            string upload=Path.Combine(projectRoot,"upload.png");File.WriteAllBytes(upload,new byte[]{1,2,3});
            var ctx=new ToolContext {Mode=Space.Local,Project=project,Permission=PermissionMode.AskBeforeWrite,
                ApprovalGate=(approval,t)=>{Check(approval.Detail.Contains("source_sha256"),"upload approval includes source content hash");File.WriteAllBytes(upload,new byte[]{4,5,6});return Task.FromResult(new ApprovalDecision{Approved=true});}};
            result=registry.ExecuteAsync(new ToolCallRequest{Name="comfyui_control",ArgumentsJson="{\"action\":\"upload\",\"path\":\"upload.png\"}"},ctx,cts.Token).GetAwaiter().GetResult();
            Check(result.IsError&&result.Content.Contains("审批后已改变"),"native upload rejects source changes after approval before sending bytes");
        }
        using(var resource=typeof(Store).Assembly.GetManifestResourceStream("GeminiRuntime.zip"))
        using(var zip=new System.IO.Compression.ZipArchive(resource,System.IO.Compression.ZipArchiveMode.Read)) {
            Check(zip.GetEntry("comfy_bridge.py")!=null&&zip.GetEntry("comfy_tools.json")!=null,"Gemini runtime bundles the same ComfyUI implementation and schemas");
        }
        var app=new Application();
        var window=new MainWindow(Store.Fresh,space=>{},Space.Local);
        try {
            window.Show();Tick();
            var panel=new StackPanel();typeof(MainWindow).GetMethod("BuildComfySettings",BindingFlags.Instance|BindingFlags.NonPublic).Invoke(window,new object[]{panel});
            Check(Tree(panel).OfType<CheckBox>().Count()==3&&Tree(panel).OfType<TextBox>().Any(t=>t.Text==cfg.Url),"ComfyUI settings UI exposes one address and three mode switches");
            foreach(var mode in new[]{Space.Local,Space.Online}) {
                var workspace=Store.Fresh(mode);
                typeof(MainWindow).GetField("w",BindingFlags.Instance|BindingFlags.NonPublic).SetValue(window,workspace);
                var controls=new StackPanel();typeof(MainWindow).GetMethod("AddToolControls",BindingFlags.Instance|BindingFlags.NonPublic).Invoke(window,new object[]{controls});
                Check(controls.Children.OfType<ComboBox>().Any(),mode+" exposes tool permission control without selecting a project");
            }
        }finally{window.Close();app.Shutdown();}
    }
}
