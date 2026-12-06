using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace L1nyux {
public sealed partial class MainWindow {
    GeminiRuntime gemini;
    readonly DispatcherTimer geminiMonitor=new DispatcherTimer {Interval=TimeSpan.FromSeconds(1)};
    Action updateGeminiRequests;
    string[] geminiUploadFiles=new string[0];

    void AddGeminiUpload(StackPanel panel) {
        panel.Children.Clear();
        var row=new WrapPanel();panel.Children.Add(row);
        var selected=Label("",12,TextSecondaryHex());
        var pick=Btn("添加文件…",()=>{
            var dialog=new Microsoft.Win32.OpenFileDialog {Title="选择要添加到 Gemini 网页对话的文件",Multiselect=true,CheckFileExists=true,RestoreDirectory=true};
            if(dialog.ShowDialog(this)==true){geminiUploadFiles=dialog.FileNames;AddGeminiUpload(panel);}
        });
        row.Children.Add(pick);
        if(geminiUploadFiles.Length==0)return;
        string[] paths=geminiUploadFiles;
        var drag=ChipBtn("拖到 Gemini 对话",()=>{});
        drag.Margin=new Thickness(6,0,0,0);
        System.Windows.Point start=new System.Windows.Point();
        drag.PreviewMouseLeftButtonDown+=(s,e)=>start=e.GetPosition(drag);
        drag.PreviewMouseMove+=(s,e)=>{
            var delta=e.GetPosition(drag)-start;
            if(e.LeftButton!=System.Windows.Input.MouseButtonState.Pressed ||
                (Math.Abs(delta.X)<SystemParameters.MinimumHorizontalDragDistance&&Math.Abs(delta.Y)<SystemParameters.MinimumVerticalDragDistance))return;
            DragDrop.DoDragDrop(drag,new DataObject(DataFormats.FileDrop,paths),DragDropEffects.Copy);
        };
        row.Children.Add(drag);
        var copy=ChipBtn("复制文件路径",()=>CopyGemini(String.Join(" ",paths.Select(p=>"\""+p+"\"")),selected,
            "在 Gemini 网页选择「上传文件」，将路径粘贴到文件名框并打开。"));
        copy.Margin=new Thickness(6,0,0,0);row.Children.Add(copy);
        var clear=GhostBtn("清除",()=>{geminiUploadFiles=new string[0];AddGeminiUpload(panel);});row.Children.Add(clear);
        selected.Text=String.Join("、",paths.Select(System.IO.Path.GetFileName));
        selected.TextWrapping=TextWrapping.Wrap;panel.Children.Add(selected);
    }

    void CheckGeminiRuntime(object sender,EventArgs e) {
        if(gemini==null||closing)return;
        if(!gemini.Running) {
            if(operation!=null)return;
            StopGemini();
            if(page=="gemini")Render();else Sidebar();
            Notice("本机 MCP 服务或 HTTPS 通道已退出。请在桥接控制台重新启动共享。");
            return;
        }
        if(updateGeminiRequests!=null)updateGeminiRequests();
    }
    void OpenGeminiMode() {
        if(operation!=null || GeminiPage || (dirty && !TrySave()))return;
        if(!runs.HasLocalRuns)LocalRuntime.Close();
        page="gemini";
        Render();
    }
    void StopGemini() {
        geminiMonitor.Stop();
        if(gemini==null)return;
        try {gemini.Dispose();}
        finally {gemini=null;}
    }
    void CopyGemini(string value,TextBlock status,string message) {
        try {
            if(!String.IsNullOrWhiteSpace(value)) {
                Clipboard.SetText(value);
                status.Foreground=Ink(SuccessHex());
                status.Text=message;
            }
        }
        catch(Exception e){status.Foreground=Ink(ErrorHex());status.Text="复制失败。"+e.Message;}
    }
    void RenderGemini() {
        var previous=GeminiRuntime.Load();
        var panel=new StackPanel {Margin=new Thickness(24,16,24,24),MaxWidth=840};
        body.Children.Add(new ScrollViewer {Content=panel,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled});

        var heading=Label("Gemini 网页工程",23,TextHeadingHex());heading.FontWeight=FontWeights.SemiBold;panel.Children.Add(heading);Gap(panel,3);
        BuildComfySettings(panel);
        panel.Children.Add(Label("通过内置 local-shell-mcp 与 OAuth 桥接，让 Gemini 网页版 Custom App 安全读写下方选定的本机工程。",13,TextSecondaryHex()));Gap(panel,14);

        var projects=GeminiProjects;
        var current=projects.Find(projects.Selected);
        bool running=gemini!=null && gemini.Running;

        // Live status summary card
        var statusCardStack=new StackPanel();
        var statusRow=new DockPanel();
        var activePill=new Border {
            Background=Ink(running?T("#E6F4EC","#142A21"):T("#F1F3F1","#1F2731")),
            BorderBrush=Ink(running?T("#B4DEC6","#265742"):T("#DCE1DC","#303B48")),
            BorderThickness=new Thickness(1),CornerRadius=new CornerRadius(11),Padding=new Thickness(10,3,10,3),
            VerticalAlignment=VerticalAlignment.Center
        };
        var pillStack=new StackPanel {Orientation=Orientation.Horizontal,VerticalAlignment=VerticalAlignment.Center};
        pillStack.Children.Add(new Ellipse {Width=7,Height=7,Fill=Ink(running?T("#15803D","#34D399"):T("#738078","#8B9AA9")),Margin=new Thickness(0,0,6,0),VerticalAlignment=VerticalAlignment.Center});
        pillStack.Children.Add(Label(running?"运行中":"未启动",12,running?T("#166534","#34D399"):T("#4B5750","#B0B6BD")));
        activePill.Child=pillStack;
        DockPanel.SetDock(activePill,Dock.Right);statusRow.Children.Add(activePill);

        var stLeft=new StackPanel();
        stLeft.Children.Add(Label(running?"本机 MCP 服务已就绪":"本机 MCP 服务未启动",15.5,TextHeadingHex()));
        ((TextBlock)stLeft.Children[0]).FontWeight=FontWeights.SemiBold;
        Gap(stLeft,3);
        stLeft.Children.Add(Label(current!=null?"当前工程："+current.Name+"  ("+current.Path+")":"请先在下方登记并选择一个工程目录。",12.5,TextSecondaryHex()));
        statusRow.Children.Add(stLeft);
        statusCardStack.Children.Add(statusRow);

        var feedback=Label("",13,SuccessHex());
        if(running && !String.IsNullOrEmpty(previous.Origin)) {
            Gap(statusCardStack,12);
            var urlRow=new DockPanel();
            var quickCopy=ChipBtn("复制 MCP URL",()=>{
                var latest=GeminiRuntime.Load();
                CopyGemini(latest.Origin+"/mcp",feedback,"已复制 MCP URL。");
            });
            quickCopy.Margin=new Thickness(8,0,0,0);DockPanel.SetDock(quickCopy,Dock.Right);urlRow.Children.Add(quickCopy);
            var urlBox=new TextBox {Text=previous.Origin+"/mcp",IsReadOnly=true,FontFamily=MonoFont,FontSize=12.5};
            urlRow.Children.Add(urlBox);
            statusCardStack.Children.Add(urlRow);
        }
        panel.Children.Add(Card(statusCardStack,20,16));
        var uploads=new StackPanel();
        CardHeading(uploads,"网页对话附件","选择图片、视频、音频或文档，拖入已打开的 Gemini 对话。");
        var uploadControls=new StackPanel();uploads.Children.Add(uploadControls);
        AddGeminiUpload(uploadControls);panel.Children.Add(Card(uploads));

        // Project switch request banner
        var requestPanel=new Border {
            Visibility=Visibility.Collapsed,Background=Ink(T("#FEF6E7","#2C2111")),BorderBrush=Ink(T("#F0CA86","#6A4A1B")),
            BorderThickness=new Thickness(1),CornerRadius=new CornerRadius(10),
            Padding=new Thickness(14,10,14,10),Margin=new Thickness(0,0,0,16)
        };
        var reqDock=new DockPanel();
        var reqButtons=new StackPanel {Orientation=Orientation.Horizontal};
        var approve=Btn("允许切换",()=>{
            if(gemini==null)return;
            var requested=projects.Find(gemini.PendingProject());
            if(requested==null)return;
            gemini.ClearProjectRequest();SelectGeminiProject(requested);
        },true);
        var decline=Btn("拒绝",()=>{if(gemini!=null)gemini.ClearProjectRequest();requestPanel.Visibility=Visibility.Collapsed;});
        approve.Margin=new Thickness(0,0,8,0);
        reqButtons.Children.Add(approve);reqButtons.Children.Add(decline);
        DockPanel.SetDock(reqButtons,Dock.Right);reqDock.Children.Add(reqButtons);
        var requestLabel=Label("",13.5,WarnHex());requestLabel.FontWeight=FontWeights.SemiBold;requestLabel.VerticalAlignment=VerticalAlignment.Center;
        reqDock.Children.Add(requestLabel);
        requestPanel.Child=reqDock;
        panel.Children.Add(requestPanel);

        updateGeminiRequests=()=>{
            var requested=projects.Find(gemini.PendingProject());
            requestPanel.Visibility=requested==null?Visibility.Collapsed:Visibility.Visible;
            if(requested!=null)requestLabel.Text="Gemini 请求切换到工程「"+requested.Name+"」";
        };
        AddGeminiActivity(panel);

        // Card 1: Workspace & Tunnel config
        var cfgStack=new StackPanel();
        CardHeading(cfgStack,"工程范围与通道配置","Gemini 可读取所选工程中的文本、图片、视频、音频和 PDF。");

        var projectTools=new WrapPanel {VerticalAlignment=VerticalAlignment.Center};
        var picker=ProjectPicker(projects,projects.Selected,SelectGeminiProject,true);
        picker.Margin=new Thickness(0,0,8,0);projectTools.Children.Add(picker);
        projectTools.Children.Add(Btn("项目管理",()=>Navigate("gemini-projects")));
        Field(cfgStack,"当前工程工作区",projectTools);

        var fields=new StackPanel();cfgStack.Children.Add(fields);
        var quick=new CheckBox {
            Content="生成临时 HTTPS 地址（推荐，免自备域名）",
            IsEnabled=GeminiRuntime.HasQuickTunnel,
            IsChecked=GeminiRuntime.HasQuickTunnel && (previous.QuickTunnel || String.IsNullOrWhiteSpace(previous.Origin)),
            Margin=new Thickness(0,0,0,12)
        };
        fields.Children.Add(quick);

        var quickNote=Banner("临时地址在每次重启后可能变化，届时需用新生成的 MCP URL 重新连接 Gemini 自定义应用。","warn");
        quickNote.Margin=new Thickness(0,0,0,12);
        fields.Children.Add(quickNote);

        var customTransport=new StackPanel();
        var origin=new TextBox {Text=previous.Origin??"",FontFamily=MonoFont};
        Field(customTransport,"公开 HTTPS 域名",origin,6);
        customTransport.Children.Add(Label("固定域名需反向代理至本机 http://127.0.0.1:"+GeminiRuntime.Port+"。",12,TextSecondaryHex()));
        Gap(customTransport,12);

        var tunnelOptions=new Expander {Header="由 Harness 启动 Cloudflare 命名隧道",IsExpanded=!String.IsNullOrWhiteSpace(previous.TunnelPath)};
        var tunnelFields=new StackPanel {Margin=new Thickness(0,4,0,0)};tunnelOptions.Content=tunnelFields;
        var tunnelPath=new TextBox {Text=previous.TunnelPath??"",FontFamily=MonoFont};
        Field(tunnelFields,"cloudflared.exe 路径",tunnelPath);
        var tunnelToken=new PasswordBox();
        Field(tunnelFields,String.IsNullOrEmpty(previous.ProtectedTunnelToken)?"命名隧道 Token":"命名隧道 Token（已保存，留空可沿用）",tunnelToken,2);
        customTransport.Children.Add(tunnelOptions);
        fields.Children.Add(customTransport);

        Action updateTransport=()=>{
            bool isQuick=quick.IsChecked==true;
            origin.IsReadOnly=isQuick;
            tunnelOptions.IsEnabled=!isQuick;
            quickNote.Visibility=isQuick?Visibility.Visible:Visibility.Collapsed;
            customTransport.Visibility=isQuick?Visibility.Collapsed:Visibility.Visible;
        };
        quick.Click+=(s,e)=>updateTransport();updateTransport();

        Gap(cfgStack,6);
        feedback.Text=running?"本机服务已启动。可点击「检查 HTTPS」核对公网转发，再在下方复制连接参数。":"未启动。开启共享后，读取的工程文件会进入 Gemini 网页会话。";
        cfgStack.Children.Add(feedback);
        Gap(cfgStack,12);

        var actions=new WrapPanel();cfgStack.Children.Add(actions);
        var activation=Btn("保存并启动",()=>{},true);
        var check=Btn("检查 HTTPS",()=>{});
        var stop=Btn("停止共享",()=>{
            if(operation!=null)operation.Cancel();
            StopGemini();if(operation==null)Render();
        });
        foreach(var button in new[]{activation,check,stop}) {
            button.Margin=new Thickness(0,0,8,4);actions.Children.Add(button);
        }

        fields.IsEnabled=!running;
        activation.IsEnabled=!running && current!=null;
        check.IsEnabled=running;
        stop.IsEnabled=running;

        activation.Click+=async(s,e)=>{
            if(operation!=null)return;
            var prevCfg=GeminiRuntime.Load();
            var cts=new CancellationTokenSource(TimeSpan.FromSeconds(60));operation=cts;
            Busy(true);fields.IsEnabled=false;activation.IsEnabled=false;stop.IsEnabled=true;
            feedback.Foreground=Ink(SuccessHex());feedback.Text="正在启动本机 LSM…";
            try {
                var config=new GeminiConfig {Project=current.Path,Origin=origin.Text,TunnelPath=tunnelPath.Text.Trim(),QuickTunnel=quick.IsChecked==true};
                if(config.TunnelPath!="")config.ProtectedTunnelToken=tunnelToken.Password!=""?Store.Encrypt(tunnelToken.Password):
                    (config.TunnelPath==prevCfg.TunnelPath?prevCfg.ProtectedTunnelToken:"");
                StopGemini();gemini=new GeminiRuntime();
                if(config.QuickTunnel) {
                    feedback.Text="正在申请临时 HTTPS 地址…";
                    config.Origin=await gemini.StartQuick(cts.Token);
                }
                GeminiRuntime.Save(config,prevCfg);
                GeminiRuntime.SaveProjects(projects);
                await gemini.Start(config,cts.Token,projects);
                geminiMonitor.Start();
            } catch(Exception err) {
                StopGemini();
                feedback.Foreground=Ink(ErrorHex());
                feedback.Text=cts.IsCancellationRequested?"启动已停止或超时。":err.Message;
            } finally {
                operation=null;cts.Dispose();
                if(!closing) {
                    Busy(false);
                    if(gemini!=null)Render();
                    else {fields.IsEnabled=true;activation.IsEnabled=current!=null;stop.IsEnabled=false;}
                }
            }
        };

        check.Click+=async(s,e)=>{
            if(operation!=null || gemini==null)return;
            var latest=GeminiRuntime.Load();
            var cts=new CancellationTokenSource(TimeSpan.FromSeconds(12));operation=cts;Busy(true);check.IsEnabled=false;
            feedback.Foreground=Ink(SuccessHex());feedback.Text="正在从公开域名检查连接…";
            try {
                bool ok=await gemini.CheckPublic(latest.Origin,cts.Token);
                feedback.Foreground=Ink(ok?SuccessHex():ErrorHex());
                feedback.Text=ok?"HTTPS 已转发到本机。若 Gemini 仍报连接已关闭，请用当前 MCP URL 重新连接自定义应用。":"HTTPS 未转发到当前本机服务，请检查域名与隧道。";
            } catch(Exception e2) {feedback.Foreground=Ink(ErrorHex());feedback.Text="HTTPS 检查未完成。"+e2.Message;}
            finally {
                operation=null;cts.Dispose();
                if(!closing) {
                    Busy(false);
                    if(gemini==null)Render();
                    else if(!gemini.Running)CheckGeminiRuntime(null,EventArgs.Empty);
                    else check.IsEnabled=true;
                }
            }
        };
        panel.Children.Add(Card(cfgStack));
        AddGeminiCodexSettings(panel);

        // Card 2: Connect in Gemini
        var connectStack=new StackPanel();
        CardHeading(connectStack,"在 Gemini 中连接","完成下方三步即可在 Gemini 网页版或 Task 中安全协作。");
        foreach(var step in new[]{
            "在 Gemini 的 Settings → Connected Apps → Custom apps 添加复制的 MCP URL。",
            "在弹出的 OAuth 授权页面粘贴下方的授权 PIN 完成验证。",
            "复制工程指令保存为 Gem 或原生 Skill，并在对话或 Task 中通过 @ 选中此应用。"
        }) {
            var line=new DockPanel {Margin=new Thickness(0,0,0,5)};
            var dot=new Ellipse {Width=6,Height=6,Fill=Ink(AccentTextHex()),Margin=new Thickness(0,6,9,0),VerticalAlignment=VerticalAlignment.Top};
            DockPanel.SetDock(dot,Dock.Left);line.Children.Add(dot);
            line.Children.Add(Label(step,13,T("#3B4840","#B9C5D1")));
            connectStack.Children.Add(line);
        }
        Gap(connectStack,10);

        var links=new WrapPanel();connectStack.Children.Add(links);
        var copyUrl=Btn("复制 MCP URL",()=>{
            var latest=GeminiRuntime.Load();
            CopyGemini(latest.Origin+"/mcp",feedback,"已复制 MCP URL。");
        });
        var copyPin=Btn("复制授权 PIN",()=>{
            try {
                var latest=GeminiRuntime.Load();
                CopyGemini(Store.Decrypt(latest.ProtectedPin),feedback,"已复制授权 PIN。");
            } catch(Exception ex) {feedback.Foreground=Ink(ErrorHex());feedback.Text=ex.Message;}
        });
        copyUrl.IsEnabled=running && !String.IsNullOrEmpty(previous.Origin);
        copyPin.IsEnabled=running && !String.IsNullOrEmpty(previous.ProtectedPin);

        var instructions=Btn("复制工程指令",()=>CopyGemini(GeminiRuntime.Workstyle(),feedback,"已复制 Gem / Skill 工程指令。"));
        var open=Btn("打开 Gemini",()=>{
            try {Process.Start(new ProcessStartInfo("https://gemini.google.com/") {UseShellExecute=true});}
            catch(Exception ex) {feedback.Foreground=Ink(ErrorHex());feedback.Text=ex.Message;}
        });
        var connections=Btn("打开连接设置",()=>{
            try {Process.Start(new ProcessStartInfo("https://gemini.google.com/customize/connectors?hl=en") {UseShellExecute=true});}
            catch(Exception ex) {feedback.Foreground=Ink(ErrorHex());feedback.Text=ex.Message;}
        });
        foreach(var button in new[]{copyUrl,copyPin,instructions,open,connections}) {
            button.Margin=new Thickness(0,0,8,6);links.Children.Add(button);
        }
        panel.Children.Add(Card(connectStack));
    }

    void AddGeminiCodexSettings(Panel panel) {
        var settings=GeminiRuntime.LoadCodexSettings();
        var content=new StackPanel();
        CardHeading(content,"Codex 审查与改动",null);
        var enabled=new CheckBox{Content="启用 Codex 任务",IsChecked=settings.Enabled,Margin=new Thickness(0,0,0,10)};
        content.Children.Add(enabled);
        var path=new TextBox{Text=settings.Executable??"",FontFamily=MonoFont};
        var row=new DockPanel();
        var browse=GhostBtn("浏览",()=>{
            var picker=new Microsoft.Win32.OpenFileDialog{Title="选择信任的官方 codex.exe",
                Filter="Codex|codex.exe",CheckFileExists=true,RestoreDirectory=true};
            if(picker.ShowDialog(this)==true)path.Text=picker.FileName;
        });
        browse.Margin=new Thickness(8,0,0,0);
        DockPanel.SetDock(browse,Dock.Right);row.Children.Add(browse);row.Children.Add(path);
        Field(content,"可信 Codex 可执行文件",row);
        var feedback=Label("",12,TextSecondaryHex());
        var readiness=Label("",12,TextSecondaryHex());
        Action update=()=>{
            var bridge=gemini;
            var state=GeminiRuntime.ReadCodexSnapshot();
            if(bridge!=null&&bridge.OwnsCodexSnapshot(state)) {
                string reason=state.unavailable;
                if(reason=="Sign in to Codex using Spectra's private Codex home.")readiness.Text="等待 Codex 登录。复制登录命令并在 PowerShell 中运行。";
                else if(reason=="This Codex binary has not passed Spectra's Windows MXC acceptance.")readiness.Text="当前 Codex 版本未通过 Spectra 的 MXC 验收。";
                else readiness.Text=reason??"可接收待审批任务。每次审查前会验证隔离。";
            }
            else if(bridge!=null&&bridge.Running)readiness.Text="本机 Codex 任务状态不可用。";
            else readiness.Text="启动 Gemini 桥接后检查本机隔离状态。";
        };
        var save=Btn("保存 Codex 设置",()=>{
            try {
                GeminiRuntime.SaveCodexSettings(enabled.IsChecked==true,path.Text);
                feedback.Text="已保存 Codex 设置。";feedback.Foreground=Ink(SuccessHex());
            } catch(Exception error) {feedback.Text=error.Message;feedback.Foreground=Ink(ErrorHex());}
            update();
        });
        var login=GhostBtn("复制登录命令",()=>{
            try {
                Clipboard.SetText(GeminiRuntime.CodexLoginCommand());
                feedback.Text="已复制。请在 PowerShell 中运行，并按浏览器提示登录。";feedback.Foreground=Ink(SuccessHex());
            } catch(Exception error){feedback.Text=error.Message;feedback.Foreground=Ink(ErrorHex());}
        });
        login.Margin=new Thickness(8,0,0,0);
        var commands=new WrapPanel();commands.Children.Add(save);commands.Children.Add(login);content.Children.Add(commands);
        content.Children.Add(feedback);content.Children.Add(readiness);
        var timer=new DispatcherTimer{Interval=TimeSpan.FromSeconds(1)};
        timer.Tick+=(s,e)=>update();content.Unloaded+=(s,e)=>timer.Stop();
        panel.Children.Add(Card(content));update();timer.Start();
    }
}
}
