using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace L1nyux {
public sealed partial class MainWindow {
    Window connectionDiagnostics;

    void OpenConnectionDiagnostics() {
        if(connectionDiagnostics!=null) {connectionDiagnostics.Activate();return;}
        var dialog=new Window {Title="连接诊断",Owner=this,Width=670,Height=600,MinWidth=465,MinHeight=440,
            ShowInTaskbar=false,WindowStartupLocation=WindowStartupLocation.CenterOwner};
        UiChrome.ApplyWindowTheme(dialog,darkMode,AccentHex());
        connectionDiagnostics=dialog;
        var tabs=new TabControl{Margin=new Thickness(16)};Named(tabs,"诊断连接类型");
        tabs.Items.Add(BuildDiagnosticTab(dialog,"本地引擎",new[]{"模型路径","运行时解包","进程启动","协议握手"},
            new[]{"本地模式 → 设置 → 模型文件","存储与缓存 → 诊断日志","存储与缓存 → 诊断日志","存储与缓存 → 诊断日志"},
            "读取当前 GGUF 元数据，并用独立进程检查引擎管道。",null,
            ()=>{
                Workspace workspace;
                bool loaded=workspaces.TryGetValue(Space.Local,out workspace);
                string path=loaded?ProjectTemplates.LocalPath(workspace,workspace.Current()):null;
                return (report,token)=>{
                    var saved=loaded?null:Store.ReadConnectionSettings(Space.Local);
                    LocalRuntime.Diagnose(saved==null?path:saved.Profile.ModelPath,report,token);
                    return Task.FromResult(0);
                };
            },"打开模型设置",()=>!GeminiPage&&Local,()=>Navigate("settings")));

        var stream=new CheckBox {Content="发送一条简短的流式测试请求（可能计费）",Margin=new Thickness(0,0,0,10)};
        tabs.Items.Add(BuildDiagnosticTab(dialog,"API",new[]{"地址配置","代理","DNS / TLS","HTTP","鉴权","模型探测","流式回复"},
            new[]{"API 模型设置 → 基础地址","API 模型设置 → 系统代理","API 模型设置 → 基础地址、系统代理",
                "API 模型设置 → 基础地址、接口协议","API 模型设置 → API Key、协议高级选项","API 模型设置 → 拉取模型列表","API 模型设置 → 测试连接"},
            "检查当前对话使用的预设。默认只查询模型列表。",stream,
            ()=>{
                Workspace workspace;
                bool loaded=workspaces.TryGetValue(Space.Online,out workspace);
                var active=loaded?ProjectTemplates.TemplatePreset(workspace,workspace.Current())??ReadDiagnosticPreset(workspace):null;
                string snapshot=active==null?null:Store.Json().Serialize(active);
                bool useStream=stream.IsChecked==true;
                return (report,token)=>ConnectionDiagnostics.Api(loaded?(snapshot==null?null:Store.Json().Deserialize<ProviderPreset>(snapshot)):
                    ReadDiagnosticPreset(Store.ReadConnectionSettings(Space.Online)),useStream,report,token);
            },"打开 API 设置",()=>!GeminiPage&&!Local,()=>Navigate("settings")));

        tabs.Items.Add(BuildDiagnosticTab(dialog,"Gemini",new[]{"本地桥接","HTTPS 隧道","OAuth / MCP","Gemini 网页授权与调用"},
            new[]{"Gemini 网页工程 → 启动共享","Gemini 网页工程 → 检查 HTTPS","Gemini 网页工程 → 连接参数","Gemini 网页 → 自定义应用"},
            "检查正在运行的桥接。OAuth 探测使用公开发现端点和无凭证的 MCP 请求。",null,
            ()=>{
                var target=gemini==null?null:gemini.DiagnosticTarget();
                return (report,token)=>ConnectionDiagnostics.Gemini(target,report,token);
            },"打开桥接控制台",()=>GeminiPage,()=>Navigate("gemini")));

        Action comfySettings=()=>Navigate(GeminiPage?"gemini":"extensions");
        tabs.Items.Add(BuildDiagnosticTab(dialog,"ComfyUI",new[]{"地址配置","服务可达","接口响应","已登记任务查询"},
            new[]{"ComfyUI 连接 → 服务地址","ComfyUI 连接 → 测试连接","ComfyUI 连接 → 测试连接","任务中心 → ComfyUI"},
            "读取当前连接的系统信息和队列，并查询最多 8 条已登记任务。",null,
            ()=> (report,token)=>ConnectionDiagnostics.Comfy(()=>ComfyConfig.Load().Url,report,token),
            "打开 ComfyUI 设置",()=>true,comfySettings,()=>ShowTaskCenter(true)));

        tabs.SelectedIndex=GeminiPage?2:Local?0:1;
        dialog.Closed+=(s,e)=>connectionDiagnostics=null;
        dialog.Content=tabs;dialog.Show();
    }

    static ProviderPreset ReadDiagnosticPreset(Workspace workspace) {
        if(workspace==null)return null;
        if(workspace.Presets!=null&&workspace.Presets.Count>0)
            return workspace.Presets.FirstOrDefault(p=>p!=null&&p.Id==workspace.ActivePresetId)??workspace.Presets.FirstOrDefault();
        var profile=workspace.Profile;
        if(profile==null||String.IsNullOrWhiteSpace(profile.Endpoint))return null;
        return new ProviderPreset {Endpoint=profile.Endpoint,Model=profile.Model,ProtectedKey=profile.ProtectedKey,
            UseSystemProxy=profile.UseSystemProxy,SendStreamOptions=profile.SendStreamOptions};
    }

    TabItem BuildDiagnosticTab(Window dialog,string name,string[] stages,string[] checks,string help,CheckBox option,
        Func<Func<ConnectionDiagnosticReport,CancellationToken,Task>> capture,string settingsLabel,Func<bool> settingsAvailable,
        Action openSettings,Action openTasks=null) {
        var tab=new TabItem{Header=name};
        var layout=new DockPanel{Margin=new Thickness(14)};tab.Content=layout;
        var heading=new StackPanel();DockPanel.SetDock(heading,Dock.Top);layout.Children.Add(heading);
        var description=Label(help,13,TextSecondaryHex());description.Margin=new Thickness(0,0,0,10);heading.Children.Add(description);
        if(option!=null)heading.Children.Add(option);
        var commands=new WrapPanel();heading.Children.Add(commands);
        var summary=Label("尚未运行诊断",13,TextSecondaryHex());summary.Margin=new Thickness(0,4,0,9);
        AutomationProperties.SetLiveSetting(summary,AutomationLiveSetting.Polite);heading.Children.Add(summary);

        var rows=new StackPanel();
        layout.Children.Add(new ScrollViewer {Content=rows,VerticalScrollBarVisibility=ScrollBarVisibility.Auto});
        var statuses=new TextBlock[stages.Length];var details=new TextBlock[stages.Length];
        var hints=new TextBlock[stages.Length];
        for(int i=0;i<stages.Length;i++) {
            var row=new StackPanel{Margin=new Thickness(0,7,10,7)};
            var top=new DockPanel();row.Children.Add(top);
            var status=Label("未运行",12,TextSecondaryHex());status.Margin=new Thickness(14,0,0,0);
            DockPanel.SetDock(status,Dock.Right);top.Children.Add(status);statuses[i]=status;
            var title=Label(stages[i],14,TextHeadingHex());title.FontWeight=FontWeights.SemiBold;top.Children.Add(title);
            details[i]=Label("",13);details[i].Margin=new Thickness(0,3,0,0);details[i].Visibility=Visibility.Collapsed;row.Children.Add(details[i]);
            hints[i]=Label("",12,TextSecondaryHex());hints[i].Margin=new Thickness(0,3,0,0);hints[i].Visibility=Visibility.Collapsed;row.Children.Add(hints[i]);
            rows.Children.Add(row);rows.Children.Add(new Border {Height=1,Background=Ink(DividerHex())});
        }

        ConnectionDiagnosticReport report=null;
        CancellationTokenSource active=null;
        bool closed=false;
        var copy=GhostBtn("复制脱敏结果",()=>{
            if(report==null)return;
            try {Clipboard.SetText(report.CopyText());summary.Text="已复制脱敏结果";}
            catch(System.Runtime.InteropServices.ExternalException) {summary.Text="剪贴板暂不可用，请重试。";}
        });
        copy.IsEnabled=false;
        var cancel=GhostBtn("取消",()=>{
            var current=active;
            if(current==null)return;
            summary.Text="正在取消…";
            current.Cancel();
        });
        cancel.IsEnabled=false;
        Action paint=()=>{
            if(report==null||closed)return;
            var snapshot=report.Snapshot();
            for(int i=0;i<snapshot.Length;i++) {
                var step=snapshot[i];
                statuses[i].Text=ConnectionDiagnosticReport.StateText(step.State);
                statuses[i].Foreground=Ink(step.State==DiagnosticState.Passed?SuccessHex():step.State==DiagnosticState.Failed?ErrorHex():
                    step.State==DiagnosticState.Unverified?WarnHex():TextSecondaryHex());
                details[i].Text=step.Detail+(String.IsNullOrWhiteSpace(step.DisplayOnly)?"":"\n"+Diagnostics.SafeText(step.DisplayOnly));
                details[i].Visibility=details[i].Text.Length==0?Visibility.Collapsed:Visibility.Visible;
                hints[i].Text="检查入口  "+step.Check;
                hints[i].Visibility=step.State==DiagnosticState.Failed||step.State==DiagnosticState.Unverified?Visibility.Visible:Visibility.Collapsed;
            }
            if(active!=null)return;
            int passed=snapshot.Count(step=>step.State==DiagnosticState.Passed);
            var failures=snapshot.Where(step=>step.State==DiagnosticState.Failed).Select(step=>step.Name).ToArray();
            string failureText=failures.Length==0?"":" · "+String.Join("、",failures)+"失败";
            summary.Text=snapshot.Any(step=>step.State==DiagnosticState.Cancelled)?"已取消，保留已取得的结果。":
                passed==snapshot.Length?"全部通过":passed>0?"部分通过 · "+passed+" 项通过"+failureText:
                failures.Length>0?"诊断失败"+failureText:"当前连接未验证";
        };
        Button run=null;
        run=Btn("运行诊断",async()=>{
            if(active!=null)return;
            using(var request=new CancellationTokenSource()) {
                active=request;
                report=new ConnectionDiagnosticReport(name,stages,checks,()=>Dispatcher.BeginInvoke(new Action(()=>{
                    if(active==request)paint();
                })));
                var current=report;
                run.IsEnabled=false;cancel.IsEnabled=true;copy.IsEnabled=false;
                if(option!=null)option.IsEnabled=false;
                summary.Text="正在诊断…";paint();
                try {
                    var probe=capture();
                    await Task.Run(()=>current.Run(()=>probe(current,request.Token),request.Token));
                } catch(Exception) {current.Fail(0,"无法读取当前连接设置。");}
                finally {
                    active=null;
                    if(!closed) {
                        run.Content="重新诊断";run.IsEnabled=true;cancel.IsEnabled=false;copy.IsEnabled=true;
                        if(option!=null)option.IsEnabled=true;
                        paint();
                    }
                }
            }
        },true);
        var settings=GhostBtn(settingsLabel,()=>{if(settingsAvailable())openSettings();});
        settings.ToolTip="请在对应模式中打开设置。";
        var controls=new[]{run,cancel,copy,settings};
        foreach(var button in controls) {button.Margin=new Thickness(0,0,6,5);commands.Children.Add(button);}
        if(openTasks!=null) {
            var tasks=GhostBtn("打开任务查询",openTasks);tasks.Margin=new Thickness(0,0,6,5);commands.Children.Add(tasks);
        }
        Action refreshSettings=()=>settings.IsEnabled=settingsAvailable();
        dialog.Activated+=(s,e)=>refreshSettings();tab.GotKeyboardFocus+=(s,e)=>refreshSettings();refreshSettings();
        dialog.Closed+=(s,e)=>{closed=true;if(active!=null)active.Cancel();};
        return tab;
    }
}
}
