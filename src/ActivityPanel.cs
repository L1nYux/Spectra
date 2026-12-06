using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Shapes;
using System.Windows.Threading;
namespace L1nyux {
public sealed partial class MainWindow {
    readonly Dictionary<string,Window> geminiApprovalWindows=new Dictionary<string,Window>(StringComparer.Ordinal);
    readonly Dictionary<string,HashSet<string>> approvedEdits=new Dictionary<string,HashSet<string>>();
    StackPanel liveTools;
    void AddGeminiActivity(Panel panel) {
        var box=new Border {
            Background=Ink(T("#FFFFFF","#1A1D20")),BorderBrush=Ink(T("#E2E6E1","#2C3034")),
            BorderThickness=new Thickness(1),CornerRadius=new CornerRadius(12),
            Padding=new Thickness(16,11,16,11),Margin=new Thickness(0,0,0,12)
        };
        var row=new DockPanel();
        var left=new DockPanel {VerticalAlignment=VerticalAlignment.Center};
        var dot=new Ellipse {Width=7,Height=7,Fill=Ink(TextMutedHex()),Margin=new Thickness(0,0,8,0),VerticalAlignment=VerticalAlignment.Center};
        var label=Label("",13,TextSecondaryHex());label.VerticalAlignment=VerticalAlignment.Center;
        DockPanel.SetDock(dot,Dock.Left);left.Children.Add(dot);left.Children.Add(label);

        var right=new StackPanel {Orientation=Orientation.Horizontal,VerticalAlignment=VerticalAlignment.Center};
        var review=ChipBtn("审查操作",()=>{
            var runtime=gemini;if(runtime==null)return;
            var item=runtime.UndecidedCommands().FirstOrDefault();if(item!=null)ReviewGeminiRequest(runtime,item);
        });
        review.Margin=new Thickness(8,0,0,0);
        var audit=ChipBtn("工具审计",()=>{if(gemini!=null&&gemini.AuditPath!=null)OpenAudit(gemini.AuditPath);else Notice("启动 Gemini 桥接后可查看此次工具审计。");});
        audit.Margin=new Thickness(8,0,0,0);
        var recent=ChipBtn("最近改动",()=>ShowGeminiCheckpoint());
        recent.Margin=new Thickness(8,0,0,0);
        var tasks=ChipBtn("任务中心",OpenTaskCenter);tasks.Margin=new Thickness(8,0,0,0);
        foreach(var button in new[]{review,audit,recent,tasks}){
            button.Padding=new Thickness(5,4,5,4);button.FontSize=12;button.MinHeight=28;right.Children.Add(button);
        }
        DockPanel.SetDock(right,Dock.Right);
        row.Children.Add(right);row.Children.Add(left);
        box.Child=row;

        Action update=()=>{
            int count=gemini==null?0:gemini.UndecidedCommands().Count;
            review.IsEnabled=count>0;
            label.Text=count==0?"没有待审批操作":"待审批操作 "+count;
            label.Foreground=Ink(count>0?WarnHex():TextSecondaryHex());
            label.FontWeight=count>0?FontWeights.SemiBold:FontWeights.Normal;
            dot.Fill=Ink(count>0?WarnHex():TextMutedHex());
        };
        var timer=new DispatcherTimer{Interval=TimeSpan.FromSeconds(1)};timer.Tick+=(s,e)=>update();row.Unloaded+=(s,e)=>timer.Stop();
        panel.Children.Add(box);update();timer.Start();
    }

    void ReviewGeminiRequest(GeminiRuntime runtime,Dictionary<string,object> item) {
        string id=Convert.ToString(item["id"]);
        if(runtime!=gemini||!runtime.UndecidedCommands().Any(entry=>Convert.ToString(entry["id"])==id))return;
        Window existing;
        if(geminiApprovalWindows.TryGetValue(id,out existing)){existing.Activate();return;}
        var fields=item["detail"] as Dictionary<string,object>;
        string diff=fields==null?"":WorkspaceToolProvider.Arg(fields,"diff");
        var display=fields==null?new Dictionary<string,object>():new Dictionary<string,object>(fields);
        display.Remove("diff");
        var request=new ApprovalRequest{Id=id,Tool=Convert.ToString(item["kind"]),Summary=Convert.ToString(item["summary"]),Detail=Store.Json().Serialize(display),Diff=diff};
        if(request.Tool=="codex_turn") {
            Func<string,string> value=key=>WorkspaceToolProvider.Arg(display,key);
            var project=GeminiProjects.Find(value("project"));
            string changePath=value("change_path");
            bool editing=!String.IsNullOrEmpty(changePath);
            request.Detail=(editing?"Codex 拟定单文件改动":"Codex 只读审查")+" · 第 "+value("round")+" 轮\n工程  "+
                (project==null?value("project"):project.Name)+"\n目录  "+value("root")+"\n代次  "+value("generation")+
                "\nOAuth 主体  "+value("subject")+"\n签发方  "+value("issuer")+"\n客户端  "+value("client_id")+
                "\n\n批准后，Spectra 会生成本轮独立的工程文本副本。任务内容及审查所需的副本内容会发送给 Codex。工具仅可读取副本中的工程文件，禁止写入、联网或提升权限。"+
                (editing?"\n\n目标文件  "+changePath+"\n生成差异后，Spectra 会再请求一次应用审批。":"")+
                "\n\n"+value("title")+"\n\n"+value("prompt");
        } else if(request.Tool=="codex_apply") {
            Func<string,string> value=key=>WorkspaceToolProvider.Arg(display,key);
            var project=GeminiProjects.Find(value("project"));
            request.Detail="工程  "+(project==null?value("project"):project.Name)+"\n目录  "+value("root")+
                "\n文件  "+value("path")+"\n任务  "+value("title")+
                "\n批准后将重新核对文件版本，应用成功后可在「最近改动」回滚。"+
                (String.Equals(value("escaped"),"true",StringComparison.OrdinalIgnoreCase)?"\n差异中的控制字符和反斜杠用转义形式显示。":"");
        } else if(request.Tool=="comfyui_control") {
            var args=display.ContainsKey("arguments")?display["arguments"] as Dictionary<string,object>:null;
            if(args!=null&&WorkspaceToolProvider.Arg(args,"action")=="interrupt") {
                request.Summary="ComfyUI · 全局中断";
                request.Detail="作用范围  "+WorkspaceToolProvider.Arg(display,"url")+" 上当前执行的任务，包括其他客户端提交的任务。";
            }
        }
        var window=OpenApproval(request,
            decision=>{try{runtime.DecideCommand(id,decision);}catch(Exception error){Notice(error.Message);}},CancellationToken.None);
        geminiApprovalWindows[id]=window;window.Closed+=(s,e)=>geminiApprovalWindows.Remove(id);
    }
    void ShowGeminiCheckpoint() {
        try {
            var changes=GeminiRuntime.FileChangeHistory();
            if(changes.Count==0){Notice("暂无 Gemini 文件改动。");return;}
            var window=new Window{Title="Gemini 最近改动",Owner=this,Width=740,Height=520,MinWidth=460,MinHeight=320,WindowStartupLocation=WindowStartupLocation.CenterOwner};
            UiChrome.ApplyWindowTheme(window,darkMode,AccentHex());
            var panel=new DockPanel{Margin=new Thickness(18)};
            var picker=new ComboBox{Margin=new Thickness(0,0,0,10)};
            System.Windows.Automation.AutomationProperties.SetName(picker,"Gemini 文件改动");
            var status=new Dictionary<string,string>{
                {"ok","检查点"},{"interrupted","中断"},{"conflict","恢复冲突"},
                {"recovery_pending","待恢复"},{"unreadable","记录无法读取"}
            };
            foreach(var change in changes) {
                var project=GeminiProjects.Find(change.ProjectId);
                string stage; if(!status.TryGetValue(change.Status,out stage))stage=status["unreadable"];
                picker.Items.Add(change.Created.ToLocalTime().ToString("MM-dd HH:mm:ss")+" · "+stage+" · "+
                    (project==null?"工程不可用":project.Name)+" · "+(change.Path??change.Id));
            }
            DockPanel.SetDock(picker,Dock.Top);panel.Children.Add(picker);
            var footer=new WrapPanel{HorizontalAlignment=HorizontalAlignment.Right,Margin=new Thickness(0,12,0,0)};
            var close=Btn("关闭",()=>window.Close());close.Margin=new Thickness(0,0,8,0);
            CheckpointManager manager=null;
            CheckpointManager.GeminiRecovery recovery=null;
            var detail=new ContentControl{HorizontalContentAlignment=HorizontalAlignment.Stretch,VerticalContentAlignment=VerticalAlignment.Stretch};
            ContentControl comparison=null;
            var view=Btn("查看差异",()=>{
                if(recovery==null)return;
                try {comparison.Content=DiffContent(recovery.GetDiff());}
                catch(Exception error) {
                    var notice=Label("无法比较当前文件。"+error.Message,13,TextSecondaryHex());
                    notice.TextWrapping=TextWrapping.Wrap;comparison.Content=notice;
                }
            });view.Margin=new Thickness(0,0,8,0);
            var export=Btn("导出备份…",()=>{
                var selected=recovery;
                if(selected==null||!selected.HasBackup)return;
                try {
                    var dialog=new Microsoft.Win32.SaveFileDialog{Title="导出变更前备份",FileName=selected.BackupName,
                        Filter="所有文件 (*.*)|*.*",AddExtension=false,OverwritePrompt=false};
                    if(dialog.ShowDialog(window)!=true)return;
                    selected.Export(dialog.FileName);
                    MessageBox.Show(window,"已导出变更前的文件。",window.Title);
                }catch(Exception error){MessageBox.Show(window,error.Message,window.Title);}
            });export.Margin=new Thickness(0,0,8,0);
            Button restore=null;
            restore=Btn("回滚此操作",async()=>{
                var selected=manager;
                if(selected==null)return;
                if(MessageBox.Show(window,"恢复这些文件？",Title,MessageBoxButton.YesNo)!=MessageBoxResult.Yes)return;
                picker.IsEnabled=false;restore.IsEnabled=false;
                try{await selected.RestoreAsync(false,CancellationToken.None);window.Close();Notice("已回滚 Gemini 文件改动。");}
                catch(Exception error){MessageBox.Show(window,error.Message,Title);picker.IsEnabled=true;restore.IsEnabled=true;}
            },true);
            footer.Children.Add(view);footer.Children.Add(export);footer.Children.Add(close);footer.Children.Add(restore);
            DockPanel.SetDock(footer,Dock.Bottom);panel.Children.Add(footer);
            panel.Children.Add(detail);
            picker.SelectionChanged+=(s,e)=>{
                if(picker.SelectedIndex<0)return;
                var change=changes[picker.SelectedIndex];
                manager=null;recovery=null;comparison=null;restore.IsEnabled=false;
                view.Visibility=export.Visibility=Visibility.Collapsed;
                string message;
                try {
                    switch(change.Status) {
                        case "ok":
                            var checkpoint=CheckpointManager.OpenGemini(change.Directory,id=>GeminiRuntime.LoadProjects().Find(id));
                            detail.Content=DiffContent(checkpoint.GetTurnDiff());
                            manager=checkpoint;restore.IsEnabled=true;return;
                        case "conflict":message="工程、文件或备份与记录不一致。已保留备份和恢复记录，自动回滚已停用。";break;
                        case "interrupted":message="文件与变更前状态一致。桥接保留了记录，未重放审批。";break;
                        case "recovery_pending":message="备份已保留，检查点尚未发布。桥接重启或再次轮询时会核对文件状态。";break;
                        default:message="无法读取恢复记录。";break;
                    }
                }catch(Exception error){message=error.Message;}
                if(change.Status=="conflict") {
                    try {
                        recovery=CheckpointManager.OpenGeminiRecovery(change.Directory,id=>GeminiRuntime.LoadProjects().Find(id));
                        if(!recovery.HasBackup)message+="\n变更前没有文件可供导出。";
                    }catch(Exception error){message+="\n"+error.Message;}
                }
                var notice=Label(message+"\n审批 ID  "+change.Id,13,TextSecondaryHex());notice.TextWrapping=TextWrapping.Wrap;
                if(recovery==null){detail.Content=notice;return;}
                var review=new DockPanel();
                notice.Margin=new Thickness(0,0,0,10);
                DockPanel.SetDock(notice,Dock.Top);review.Children.Add(notice);
                comparison=new ContentControl{HorizontalContentAlignment=HorizontalAlignment.Stretch,VerticalContentAlignment=VerticalAlignment.Stretch};
                review.Children.Add(comparison);
                detail.Content=review;view.Visibility=export.Visibility=Visibility.Visible;
                export.IsEnabled=recovery.HasBackup;
            };
            picker.SelectedIndex=0;
            window.Content=panel;window.Show();
        }catch(Exception error){Notice(error.Message);}
    }
    Task<ApprovalDecision> AskToolAsync(Workspace workspace,Chat chat,ApprovalRequest request,CancellationToken token) {
        var result=new TaskCompletionSource<ApprovalDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        string key=workspace.Mode+":"+chat.Id;
        Dispatcher.BeginInvoke(new Action(()=>{
            if(token.IsCancellationRequested||closing){result.TrySetCanceled();return;}
            HashSet<string> allowed;
            if(!approvedEdits.TryGetValue(key,out allowed))approvedEdits.Add(key,allowed=new HashSet<string>());
            if(request.WorkspaceEdit&&allowed.Contains(request.Tool)){result.TrySetResult(new ApprovalDecision{Approved=true});return;}
            var run=runs.Find(workspace.Mode,chat.Id);
            if(run!=null)run.Approval=request.Summary;
            VisualEffects.SetSemanticEdgeAura(semanticEdgeAura,"approval",AccentTextHex());
            var window=OpenApproval(request,decision=>{
                if(run!=null){run.Approval=null;run.ApprovalWindow=null;}
                if(decision.Approved&&decision.AllowSession)allowed.Add(request.Tool);
                VisualEffects.SetSemanticEdgeAura(semanticEdgeAura,runs.HasActiveRuns?"streaming":"idle",AccentTextHex());
                result.TrySetResult(decision);
            },token);
            if(run!=null)run.ApprovalWindow=window;
        }));
        return result.Task;
    }
    Window OpenApproval(ApprovalRequest request,Action<ApprovalDecision> decide,CancellationToken token) {
        var dialog=new Window{Owner=this,Title="操作审批",Width=680,Height=540,MinWidth=440,MinHeight=320,WindowStartupLocation=WindowStartupLocation.CenterOwner};
        UiChrome.ApplyWindowTheme(dialog,darkMode,AccentHex());
        var panel=new DockPanel{Margin=new Thickness(18)};

        var headRow=new DockPanel{Margin=new Thickness(0,0,0,12)};
        var badge=new Border{
            Width=30,Height=30,CornerRadius=new CornerRadius(8),Margin=new Thickness(0,0,10,0),
            Background=Ink(T("#FEF6E7","#2C2111")),BorderBrush=Ink(T("#F0CA86","#6A4A1B")),BorderThickness=new Thickness(1),
            Child=VectorIcon("M 8,3 V8.5 M 8,11.5 V12.2",WarnHex(),15)
        };
        DockPanel.SetDock(badge,Dock.Left);headRow.Children.Add(badge);
        var heading=Label(request.Summary,16.5,TextHeadingHex());heading.FontWeight=FontWeights.SemiBold;heading.VerticalAlignment=VerticalAlignment.Center;
        headRow.Children.Add(heading);
        DockPanel.SetDock(headRow,Dock.Top);panel.Children.Add(headRow);

        var footer=new StackPanel{Margin=new Thickness(0,12,0,0)};
        var reason=new TextBox();Field(footer,"拒绝理由（可选）",reason,12);
        var buttons=new WrapPanel();footer.Children.Add(buttons);
        bool answered=false;
        Action<bool,bool> answer=(ok,session)=>{answered=true;try{decide(new ApprovalDecision{Approved=ok,AllowSession=session,Reason=reason.Text});}finally{dialog.Close();}};
        var allowOnce=Btn(request.Tool=="codex_apply"?"应用改动":"允许一次",()=>answer(true,false),true);allowOnce.Margin=new Thickness(0,0,8,0);
        buttons.Children.Add(allowOnce);
        if(request.WorkspaceEdit) {
            var allowSession=Btn("本会话允许此类编辑",()=>answer(true,true));allowSession.Margin=new Thickness(0,0,8,0);
            buttons.Children.Add(allowSession);
        }
        var reject=Btn("拒绝",()=>answer(false,false));reject.Margin=new Thickness(0,0,8,0);
        buttons.Children.Add(reject);
        DockPanel.SetDock(footer,Dock.Bottom);panel.Children.Add(footer);

        var details=new StackPanel();
        if(request.Tool=="command_run") {
            var warning=Label("命令和子进程继承 Spectra 的 Windows 用户权限。工程目录仅用作起始工作目录，进程可访问该账户有权访问的工程外文件、网络和系统资源。命令产生的改动没有文件检查点，无法通过 Spectra 回滚。",13,WarnHex());
            warning.TextWrapping=TextWrapping.Wrap;warning.Margin=new Thickness(0,0,0,10);
            details.Children.Add(warning);
        }
        if(!String.IsNullOrWhiteSpace(request.Detail)) {
            var detailBox=new Border {
                Background=Ink(T("#F8F9F7","#202326")),BorderBrush=Ink(T("#E2E6E1","#2C3034")),
                BorderThickness=new Thickness(1),CornerRadius=new CornerRadius(8),
                Padding=new Thickness(12,9,12,9),Margin=new Thickness(0,0,0,10)
            };
            detailBox.Child=new TextBox {
                Style=StyleRes("MessageTextBox"),Text=request.Detail,FontFamily=MonoFont,FontSize=12.5,
                MaxHeight=request.Tool=="codex_turn"?Double.PositiveInfinity:130,VerticalScrollBarVisibility=ScrollBarVisibility.Auto
            };
            details.Children.Add(detailBox);
        }
        if(!String.IsNullOrEmpty(request.Diff))details.Children.Add(DiffContent(request.Diff));
        panel.Children.Add(new ScrollViewer{Content=details,VerticalScrollBarVisibility=ScrollBarVisibility.Auto});
        dialog.Content=panel;
        var registration=token.Register(()=>Dispatcher.BeginInvoke(new Action(()=>{if(dialog.IsVisible)dialog.Close();})));
        dialog.Closed+=(s,e)=>{registration.Dispose();if(!answered)decide(new ApprovalDecision{Reason="审批窗口已关闭。"});};
        dialog.Show();
        return dialog;
    }
    FrameworkElement DiffContent(string diff) {
        var box=new System.Windows.Controls.RichTextBox {
            IsReadOnly=true,FontFamily=MonoFont,FontSize=12.5,BorderThickness=new Thickness(0),
            Background=System.Windows.Media.Brushes.Transparent,Foreground=Ink(TextPrimaryHex()),
            Padding=new Thickness(2,4,2,4),VerticalScrollBarVisibility=ScrollBarVisibility.Auto
        };
        box.Document.PagePadding=new Thickness(0);
        foreach(string row in (diff??"").Split('\n').Take(1500)) {
            var line=new System.Windows.Documents.Paragraph(new System.Windows.Documents.Run(row)) {
                Margin=new Thickness(0),Padding=new Thickness(8,1.5,8,1.5)
            };
            if(row.StartsWith("@@")) {
                line.Background=Ink(T("#EEF3FA","#182436"));
                line.Foreground=Ink(AccentTextHex());
            } else if(row.StartsWith("---") || row.StartsWith("+++")) {
                line.Foreground=Ink(TextMutedHex());
                line.FontWeight=FontWeights.SemiBold;
            } else if(row.StartsWith("+")) {
                line.Background=Ink(T("#EAF6EE","#142B20"));
                line.Foreground=Ink(SuccessHex());
            } else if(row.StartsWith("-")) {
                line.Background=Ink(T("#FDEEEB","#31191C"));
                line.Foreground=Ink(ErrorHex());
            } else {
                line.Foreground=Ink(TextPrimaryHex());
            }
            box.Document.Blocks.Add(line);
        }
        return new Border {
            Background=Ink(T("#F8F9F7","#131920")),BorderBrush=Ink(T("#E2E6E1","#2C3034")),
            BorderThickness=new Thickness(1),CornerRadius=new CornerRadius(8),Padding=new Thickness(2),
            Child=box
        };
    }
    static PermissionMode PermissionFor(Chat chat) {
        object value;PermissionMode permission;
        return chat.Options.TryGetValue("permission",out value)&&Enum.TryParse(Convert.ToString(value),out permission)
            &&Enum.IsDefined(typeof(PermissionMode),permission)?permission:PermissionMode.AskBeforeWrite;
    }
    static bool ToolsEnabled(Chat chat) {object disabled;return !chat.Options.TryGetValue("disable_tools",out disabled)||!(disabled is bool)||!(bool)disabled;}
    void AddToolControls(Panel actions) {
        var chat=Chat;
        if(w.Projects.Find(chat.ProjectId)==null&&!w.McpServers.Any(c=>c.Enabled)&&!ContextManager.OnDemand(w,chat).Any()&&!ComfyAvailable())return;
        var permission=new ComboBox {
            ItemsSource=new[]{"只读","写入前询问","允许项目文件编辑"},SelectedIndex=(int)PermissionFor(chat),
            MinWidth=0,MinHeight=28,Padding=new Thickness(5,3,5,3),FontSize=12,
            VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(0,2,6,2)
        };
        Named(permission,"工具权限");permission.SelectionChanged+=(s,e)=>{chat.Options["permission"]=((PermissionMode)permission.SelectedIndex).ToString();Changed(true);};
        actions.Children.Add(permission);
    }
    sealed class WindowObserver : IAgentObserver {
        readonly MainWindow window;readonly ChatRun run;
        public WindowObserver(MainWindow window,ChatRun run){this.window=window;this.run=run;}
        public void OnStepStart(int step){}
        public void OnStepFinish(int step,TurnMetrics metrics){}
        public void OnReasoningDelta(string delta){}
        public void OnContentDelta(string delta){}
        public void OnToolCallStart(ToolCallRequest call){Report(new ToolStep{Id=call.CallId,Name=call.Name,ArgumentsJson=call.ArgumentsJson,Output="运行中…"});}
        public void OnToolCallFinish(ToolCallRequest call,ToolCallResult output){Report(new ToolStep{Id=call.CallId,Name=call.Name,ArgumentsJson=call.ArgumentsJson,Output=output.Content,IsError=output.IsError,DurationMs=output.DurationMs});}
        void Report(ToolStep step){window.Dispatcher.BeginInvoke(new Action(()=>{
            if(window.closing)return;
            int i=run.Steps.FindIndex(s=>s.Id==step.Id);
            if(i<0)run.Steps.Add(step);else run.Steps[i]=step;
            if(window.ViewingPending&&window.pendingChat==run&&window.liveTools!=null)window.ShowToolSteps(window.liveTools,run.Steps);
        }));}
    }
    void ShowToolSteps(StackPanel panel,IEnumerable<ToolStep> steps) {
        panel.Children.Clear();
        foreach(var step in steps) {
            bool running=step.Output=="运行中…";
            string state=step.IsError?"失败":running?"运行中":step.DurationMs+" ms";
            string stateColor=step.IsError?ErrorHex():running?WarnHex():SuccessHex();

            var header=new DockPanel{LastChildFill=true};
            var statePill=new Border {
                Background=System.Windows.Media.Brushes.Transparent,BorderThickness=new Thickness(0),
                Padding=new Thickness(2,1,2,1),Margin=new Thickness(12,0,0,0),VerticalAlignment=VerticalAlignment.Center,
                Child=new TextBlock{Text=state,FontSize=11,FontFamily=MonoFont,Foreground=Ink(stateColor)}
            };
            DockPanel.SetDock(statePill,Dock.Right);header.Children.Add(statePill);
            var left=new DockPanel{VerticalAlignment=VerticalAlignment.Center};
            left.Children.Add(new Ellipse{Width=7,Height=7,Fill=Ink(stateColor),Margin=new Thickness(0,0,7,0),VerticalAlignment=VerticalAlignment.Center});
            var nameLbl=new TextBlock{Text=step.Name,TextTrimming=TextTrimming.CharacterEllipsis,FontFamily=MonoFont,FontSize=12.5,FontWeight=FontWeights.SemiBold,Foreground=Ink(TextHeadingHex()),VerticalAlignment=VerticalAlignment.Center};
            left.Children.Add(nameLbl);
            header.Children.Add(left);

            var contentStack=new StackPanel();
            var argLbl=Label("参数",11.5,TextMutedHex());argLbl.FontWeight=FontWeights.SemiBold;argLbl.Margin=new Thickness(0,0,0,4);
            contentStack.Children.Add(argLbl);
            contentStack.Children.Add(new Border {
                Background=Ink(T("#FFFFFF","#15181B")),BorderBrush=Ink(T("#E2E6E1","#2C3034")),BorderThickness=new Thickness(1),
                CornerRadius=new CornerRadius(7),Padding=new Thickness(9,6,9,6),Margin=new Thickness(0,0,0,8),
                Child=new TextBox{Style=StyleRes("MessageTextBox"),Text=Diagnostics.SafeText(step.ArgumentsJson),FontFamily=MonoFont,FontSize=12,MaxHeight=120,VerticalScrollBarVisibility=ScrollBarVisibility.Auto}
            });
            var outLbl=Label("输出",11.5,TextMutedHex());outLbl.FontWeight=FontWeights.SemiBold;outLbl.Margin=new Thickness(0,0,0,4);
            contentStack.Children.Add(outLbl);
            contentStack.Children.Add(new Border {
                Background=Ink(T("#FFFFFF","#15181B")),BorderBrush=Ink(T("#E2E6E1","#2C3034")),BorderThickness=new Thickness(1),
                CornerRadius=new CornerRadius(7),Padding=new Thickness(9,6,9,6),
                Child=new TextBox{Style=StyleRes("MessageTextBox"),Text=Diagnostics.SafeText(step.Output),FontFamily=MonoFont,FontSize=12,MaxHeight=220,VerticalScrollBarVisibility=ScrollBarVisibility.Auto}
            });

            panel.Children.Add(new Expander{Style=StyleRes("TimelineExpander"),Header=header,Content=contentStack,Margin=new Thickness(0,0,0,6)});
        }
    }
    void AddCheckpointControls(Panel panel,Turn turn) {
        if(!DiskPersistence)return;
        var manager=CheckpointManager.Find(w,Chat,turn.Id);
        if(manager==null)return;
        var actions=new WrapPanel{Margin=new Thickness(0,2,0,8)};
        var viewDiff=ChipBtn("查看改动",()=>{try{
            var win=new Window{Title="回合文件改动",Owner=this,Width=740,Height=520,MinWidth=460,MinHeight=320,WindowStartupLocation=WindowStartupLocation.CenterOwner};
            UiChrome.ApplyWindowTheme(win,darkMode,AccentHex());
            var dp=new DockPanel{Margin=new Thickness(18)};
            var close=Btn("关闭",()=>win.Close());close.HorizontalAlignment=HorizontalAlignment.Right;close.Margin=new Thickness(0,12,0,0);
            DockPanel.SetDock(close,Dock.Bottom);dp.Children.Add(close);
            dp.Children.Add(DiffContent(manager.GetTurnDiff()));
            win.Content=dp;win.Show();
        }catch(Exception error){Notice(error.Message);}});
        viewDiff.Margin=new Thickness(0,0,6,0);
        actions.Children.Add(viewDiff);
        actions.Children.Add(ChipBtn("回滚此回合",async()=>{
            if(MessageBox.Show(this,"恢复此回合修改的文件？",Title,MessageBoxButton.YesNo)!=MessageBoxResult.Yes)return;
            CheckpointConflictException conflict=null;
            try{await manager.RestoreAsync(false,CancellationToken.None);Notice("已回滚文件。");}
            catch(CheckpointConflictException error){conflict=error;}
            catch(Exception error){Notice(error.Message);}
            if(conflict!=null&&MessageBox.Show(this,conflict.Message+"\n仍要回滚？",Title,MessageBoxButton.YesNo)==MessageBoxResult.Yes) {
                try{await manager.RestoreAsync(true,CancellationToken.None);Notice("已回滚文件。");}
                catch(Exception error){Notice(error.Message);}
            }
        }));
        panel.Children.Add(actions);
    }
    void AddInterruptedCheckpointBar(Panel host) {
        if(!DiskPersistence)return;
        foreach(var checkpoint in CheckpointManager.Interrupted(w,Chat))AddInterruptedCheckpoint(host,checkpoint);
    }
    void AddInterruptedCheckpoint(Panel host,CheckpointManager manager) {
        var bar=new DockPanel {Margin=new Thickness(4,0,4,8)};
        var buttons=new StackPanel {Orientation=Orientation.Horizontal,VerticalAlignment=VerticalAlignment.Center};
        var viewDiff=ChipBtn("查看中断改动",()=>{try{
            var win=new Window{Title="中断回合文件改动",Owner=this,Width=740,Height=520,MinWidth=460,MinHeight=320,WindowStartupLocation=WindowStartupLocation.CenterOwner};
            UiChrome.ApplyWindowTheme(win,darkMode,AccentHex());
            var dp=new DockPanel{Margin=new Thickness(18)};
            var close=Btn("关闭",()=>win.Close());close.HorizontalAlignment=HorizontalAlignment.Right;close.Margin=new Thickness(0,12,0,0);
            DockPanel.SetDock(close,Dock.Bottom);dp.Children.Add(close);
            dp.Children.Add(DiffContent(manager.GetTurnDiff()));
            win.Content=dp;win.Show();
        }catch(Exception error){Notice(error.Message);}});
        viewDiff.Margin=new Thickness(0,0,6,0);
        var restore=ChipBtn("回滚中断改动",async()=>{
            if(MessageBox.Show(this,"恢复本轮中断前修改的文件？",Title,MessageBoxButton.YesNo)!=MessageBoxResult.Yes)return;
            bool restored=false;
            CheckpointConflictException conflict=null;
            try{await manager.RestoreAsync(false,CancellationToken.None);restored=true;}
            catch(CheckpointConflictException error){conflict=error;}
            catch(Exception error){Notice(error.Message);}
            if(conflict!=null&&MessageBox.Show(this,conflict.Message+"\n仍要回滚？",Title,MessageBoxButton.YesNo)==MessageBoxResult.Yes) {
                try{await manager.RestoreAsync(true,CancellationToken.None);restored=true;}
                catch(Exception error){Notice(error.Message);}
            }
            if(restored) {
                try {manager.ResolveInterrupted();Render();Notice("已回滚中断回合的文件改动。");}
                catch(Exception error){Notice("文件已回滚，但无法保存检查点状态。"+error.Message);}
            }
        });
        restore.Margin=new Thickness(0,0,6,0);
        var dismiss=GhostBtn("忽略",()=>{
            try{manager.ResolveInterrupted();Render();}catch(Exception error){Notice(error.Message);}
        });
        dismiss.MinHeight=24;dismiss.Padding=new Thickness(6,2,6,2);dismiss.FontSize=12;
        buttons.Children.Add(viewDiff);buttons.Children.Add(restore);buttons.Children.Add(dismiss);
        DockPanel.SetDock(buttons,Dock.Right);bar.Children.Add(buttons);
        var hint=Label("本轮中断前已修改项目文件",12.5,WarnHex());hint.VerticalAlignment=VerticalAlignment.Center;
        bar.Children.Add(hint);
        host.Children.Add(new Border {
            Background=Ink(T("#FEF6E7","#2C2111")),BorderBrush=Ink(T("#F3D49B","#6A4A1B")),BorderThickness=new Thickness(1),
            CornerRadius=new CornerRadius(9),Padding=new Thickness(10,7,10,7),Margin=new Thickness(0,0,0,6),Child=bar
        });
    }
    void OpenAudit(string path) {
        var window=new Window{Title="工具审计",Owner=this,Width=800,Height=560,MinWidth=480,MinHeight=340,WindowStartupLocation=WindowStartupLocation.CenterOwner};
        UiChrome.ApplyWindowTheme(window,darkMode,AccentHex());
        var panel=new DockPanel{Margin=new Thickness(18)};
        var top=new DockPanel{Margin=new Thickness(0,0,0,12)};
        var filter=new ComboBox{ItemsSource=new[]{"全部","仅写入","拒绝与失败"},SelectedIndex=0,MinWidth=140};
        DockPanel.SetDock(filter,Dock.Left);top.Children.Add(filter);
        var countLabel=Label("实时记录最近 500 条事件",12.5,TextMutedHex());
        countLabel.HorizontalAlignment=HorizontalAlignment.Right;countLabel.VerticalAlignment=VerticalAlignment.Center;
        top.Children.Add(countLabel);
        DockPanel.SetDock(top,Dock.Top);panel.Children.Add(top);

        var list=new ListBox{HorizontalContentAlignment=HorizontalAlignment.Stretch};
        panel.Children.Add(list);DateTime stamp=DateTime.MinValue;
        Action update=()=>{try {
            if(!File.Exists(path)){list.ItemsSource=new[]{Label("暂无工具事件。",13,TextMutedHex())};countLabel.Text="暂无事件";return;}
            if(File.GetLastWriteTimeUtc(path)==stamp)return;stamp=File.GetLastWriteTimeUtc(path);
            var prior=path+".1";
            var recent=File.ReadLines(path).Reverse();
            if(File.Exists(prior))recent=recent.Concat(File.ReadLines(prior).Reverse());
            var entries=recent.Take(500).Select(line=>{try{return Store.Json().Deserialize<Dictionary<string,object>>(line);}catch(ArgumentException){return null;}})
                .Where(e=>e!=null&&e.ContainsKey("tool")).Where(e=>filter.SelectedIndex==0||
                    (filter.SelectedIndex==1?new[]{"file_write","file_edit","file_move","file_delete","command_run"}.Contains(Convert.ToString(e["tool"])):
                    new[]{"error","denied"}.Contains(Convert.ToString(e["status"])))).ToArray();
            countLabel.Text=entries.Length+" 条记录";
            list.ItemsSource=entries.Select(e=>{
                string st=Convert.ToString(e["status"]);
                string stHex=st=="ok"?SuccessHex():st=="denied"?WarnHex():ErrorHex();
                var hdr=new DockPanel();
                var ts=Label(Convert.ToString(e["ts"]),11.5,TextMutedHex());ts.FontFamily=MonoFont;ts.VerticalAlignment=VerticalAlignment.Center;
                DockPanel.SetDock(ts,Dock.Right);hdr.Children.Add(ts);
                var left=new DockPanel{VerticalAlignment=VerticalAlignment.Center};
                left.Children.Add(new Ellipse{Width=7,Height=7,Fill=Ink(stHex),Margin=new Thickness(0,0,8,0),VerticalAlignment=VerticalAlignment.Center});
                var toolName=Label(Convert.ToString(e["tool"]),13,TextHeadingHex());toolName.FontFamily=MonoFont;toolName.FontWeight=FontWeights.SemiBold;
                left.Children.Add(toolName);
                var stPill=new Border{
                    Background=Ink(T("#F3F5F2","#24282C")),BorderBrush=Ink(T("#D7DED8","#363C42")),BorderThickness=new Thickness(1),
                    CornerRadius=new CornerRadius(5),Padding=new Thickness(6,1,6,1),Margin=new Thickness(8,0,0,0),VerticalAlignment=VerticalAlignment.Center,
                    Child=Label(st,11,stHex)
                };
                left.Children.Add(stPill);
                hdr.Children.Add(left);
                return new Expander{Header=hdr,Margin=new Thickness(0,2,0,2),Content=new TextBox{Style=StyleRes("MessageTextBox"),FontFamily=MonoFont,FontSize=12,Text=Diagnostics.SafeText(Store.Json().Serialize(e))}};
            }).ToArray();
        }catch(IOException){}catch(UnauthorizedAccessException){}};
        filter.SelectionChanged+=(s,e)=>{stamp=DateTime.MinValue;update();};
        var timer=new DispatcherTimer {Interval=TimeSpan.FromSeconds(2)};timer.Tick+=(s,e)=>update();window.Closed+=(s,e)=>timer.Stop();
        window.Content=panel;update();timer.Start();window.Show();
    }
}
}
