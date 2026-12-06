using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace L1nyux {
public sealed partial class MainWindow {
    Window taskCenter;

    void OpenTaskCenter() {ShowTaskCenter(false);}

    void ShowTaskCenter(bool comfy) {
        if(taskCenter!=null) {
            if(comfy)((TabControl)taskCenter.Content).SelectedIndex=1;
            taskCenter.Activate();return;
        }
        var dialog=new Window{Title="任务中心",Owner=this,Width=610,Height=480,MinWidth=420,MinHeight=300,ShowInTaskbar=false,
            WindowStartupLocation=WindowStartupLocation.CenterOwner};
        taskCenter=dialog;UiChrome.ApplyWindowTheme(dialog,darkMode,AccentHex());
        var layout=new DockPanel{Margin=new Thickness(18)};
        var filters=new ComboBox{ItemsSource=new[]{"全部","进行中","待审批","已结束"},SelectedIndex=0,MinWidth=135,
            HorizontalAlignment=HorizontalAlignment.Left,Margin=new Thickness(0,0,0,10)};
        Named(filters,"任务状态筛选");DockPanel.SetDock(filters,Dock.Top);layout.Children.Add(filters);
        var rows=new StackPanel();layout.Children.Add(new ScrollViewer{Content=rows,VerticalScrollBarVisibility=ScrollBarVisibility.Auto});
        string previous=null;
        Action update=()=>{
            var tasks=runs.Tasks.ToArray();var bridge=gemini;
            var approvals=bridge==null?new List<Dictionary<string,object>>():bridge.UndecidedCommands();
            var codex=GeminiRuntime.ReadCodexSnapshot();
            bool codexLive=bridge!=null&&bridge.OwnsCodexSnapshot(codex);
            var codexTasks=codex==null||codex.tasks==null?new List<GeminiRuntime.CodexTask>():codex.tasks;
            string projectRequest=bridge==null?null:bridge.PendingProject();
            string signature=filters.SelectedIndex+"|"+projectRequest+"|"+String.Join("|",approvals.Select(a=>Convert.ToString(a["id"])))+"|"+
                String.Join("|",tasks.Select(r=>r.Started.Ticks+":"+StateOf(r)+":"+r.Approval+":"+r.Chat.Visible+":"+r.Chat.Title()))+
                "|"+codexLive+"|"+Store.Json().Serialize(codexTasks);
            if(signature==previous)return;
            previous=signature;rows.Children.Clear();
            int filter=filters.SelectedIndex;
            if((filter==0||filter==2)&&projectRequest!=null) {
                var project=GeminiProjects.Find(projectRequest);
                AddTaskRow(rows,"Gemini · 项目切换申请",project==null?"等待选择项目":project.Name,"待审批",new[]{GhostBtn("前往审批",()=>Navigate("gemini"))});
            }
            if(filter==0||filter==2)foreach(var approval in approvals) {
                var item=approval;
                if(new[]{"codex_turn","codex_apply"}.Contains(Convert.ToString(item["kind"])))continue;
                AddTaskRow(rows,Convert.ToString(item["summary"]),"Gemini 网页桥接","待审批",new[]{ChipBtn("审查",()=>ReviewGeminiRequest(bridge,item))});
            }
            foreach(var item in codexTasks) {
                var approval=approvals.FirstOrDefault(a=>Convert.ToString(a["id"])==item.approval_id);
                bool active=CodexInProgress(item.status),waiting=codexLive&&approval!=null;
                bool changePending=item.change_status=="pending"||item.change_status=="recovery_pending";
                if(filter==1&&(!(active||changePending)||!codexLive)||filter==2&&!waiting||filter==3&&(active||changePending))continue;
                var actions=new List<Button>();
                if(waiting)actions.Add(ChipBtn(item.change_status=="pending"?"查看改动":"审查",()=>ReviewGeminiRequest(bridge,approval)));
                if(codexLive&&active&&item.status!="stopping")actions.Add(GhostBtn("停止",()=>{
                    try {if(bridge==gemini)bridge.CancelCodex(item);}
                    catch(Exception error){Notice(error.Message);}
                }));
                if(!String.IsNullOrWhiteSpace(item.result))actions.Add(GhostBtn("摘要",()=>OpenCodexSummary(dialog,item)));
                var project=GeminiProjects.Find(item.project_id);
                string state=CodexChangeState(item.change_status)??CodexState(item.status);
                if(item.status=="completed"&&item.reason=="no_file_change_proposed")state="未建议改动";
                if(!codexLive&&(active||changePending))state="桥接离线 · 上次为"+state;
                else if(codexLive&&item.status=="pending_approval"&&!waiting)state="正在确认审批";
                else if(codexLive&&item.change_status=="pending"&&!waiting)state="正在确认改动审批";
                string detail="第 "+item.round+" 轮"+(project==null?"":" · "+project.Name);
                if(!String.IsNullOrEmpty(item.change_path))detail+=" · "+item.change_path;
                var excerpt=ContextManager.Excerpt(item.change_reason??item.result??item.reason,150);
                if(!String.IsNullOrWhiteSpace(excerpt))detail+=" · "+excerpt;
                AddTaskRow(rows,"Codex · "+(item.title??item.job_id),detail,state,actions);
            }
            foreach(var run in tasks) {
                bool active=run.Finished==default(DateTimeOffset),waiting=run.ApprovalWindow!=null;
                if(filter==1&&!active||filter==2&&!waiting||filter==3&&active)continue;
                var item=run;var actions=new List<Button>();
                if(item.Workspace.Chats.Contains(item.Chat)&&item.Chat.Visible)
                    actions.Add(GhostBtn("打开会话",()=>OpenTaskConversation(item)));
                if(waiting)actions.Add(ChipBtn("审查",()=>{if(item.ApprovalWindow!=null)item.ApprovalWindow.Activate();}));
                if(active)actions.Add(GhostBtn("停止",()=>{if(runs.Find(item.Workspace.Mode,item.Chat.Id)==item)item.RequestStop();}));
                string details=String.Join(" · ",new[]{item.Comparison?"回复版本":item.Workspace.Mode==Space.Local?"本地":"联网",
                    item.Model,item.Started.ToLocalTime().ToString("HH:mm"),ContextManager.Excerpt(item.Approval??item.Outcome,150)}.Where(value=>!String.IsNullOrEmpty(value)));
                AddTaskRow(rows,item.Chat.Title(),details,StateOf(item),actions);
            }
            if(rows.Children.Count==0)rows.Children.Add(Label("此处暂时没有任务。",13,TextSecondaryHex()));
        };
        var timer=new DispatcherTimer{Interval=TimeSpan.FromMilliseconds(650)};
        timer.Tick+=(s,e)=>update();filters.SelectionChanged+=(s,e)=>update();
        var tabs=new TabControl();Named(tabs,"任务类型");
        tabs.Items.Add(new TabItem{Header="对话与审批",Content=layout});
        tabs.Items.Add(BuildComfyTaskTab(dialog));
        dialog.Closed+=(s,e)=>{timer.Stop();taskCenter=null;};
        if(comfy)tabs.SelectedIndex=1;
        dialog.Content=tabs;update();timer.Start();dialog.Show();
    }

    void OpenCodexSummary(Window owner,GeminiRuntime.CodexTask task) {
        var window=new Window{Owner=owner,Title="Codex 任务摘要",Width=640,Height=430,MinWidth=370,MinHeight=220,
            ShowInTaskbar=false,WindowStartupLocation=WindowStartupLocation.CenterOwner};
        UiChrome.ApplyWindowTheme(window,darkMode,AccentHex());
        window.Content=new TextBox {Text=task.result,Margin=new Thickness(18),IsReadOnly=true,TextWrapping=TextWrapping.Wrap,
            VerticalScrollBarVisibility=ScrollBarVisibility.Auto};
        window.Show();
    }
    static bool CodexInProgress(string state) {
        return state=="pending_approval"||state=="queued"||state=="starting"||state=="running"||state=="stopping";
    }
    static string CodexChangeState(string state) {
        switch(state) {
            case "pending": return "改动待审批";
            case "applied": return "改动已应用";
            case "denied": return "改动已拒绝";
            case "conflict": return "改动冲突";
            case "expired": return "改动审批已失效";
            case "recovery_pending": return "改动待恢复";
            case "interrupted": return "改动应用中断";
            default: return null;
        }
    }
    static string CodexState(string state) {
        switch(state) {
            case "pending_approval": return "待审批";
            case "queued": return "已排队";
            case "starting": return "启动中";
            case "running": return "运行中";
            case "stopping": return "停止中";
            case "completed": return "已完成";
            case "interrupted": return "已中断";
            case "canceled": return "已取消";
            case "denied": return "已拒绝";
            case "expired": return "审批已失效";
            case "lost": return "轮次失联";
            case "local_unavailable": return "本机不可用";
            default: return "失败";
        }
    }

    static string StateOf(ChatRun run) {
        if(run.Finished!=default(DateTimeOffset))return run.State;
        if(run.ApprovalWindow!=null)return "待审批";
        if(run.Queued)return "本地排队";
        return run.State??"生成中";
    }
    void OpenTaskConversation(ChatRun run) {
        if(!run.Chat.Visible||!run.Workspace.Chats.Contains(run.Chat)||operation!=null)return;
        if(dirty&&!TrySave())return;
        if(w!=run.Workspace||GeminiPage)Switch(run.Workspace.Mode);
        if(w==run.Workspace&&!GeminiPage)NavigateHistory(run.Chat,null);
    }
    void AddTaskRow(Panel rows,string title,string detail,string state,IEnumerable<Button> actions) {
        var line=new DockPanel{Margin=new Thickness(0,6,0,6)};
        var right=new WrapPanel{VerticalAlignment=VerticalAlignment.Center,MaxWidth=195};
        foreach(var button in actions){button.Margin=new Thickness(4,0,0,0);right.Children.Add(button);}
        DockPanel.SetDock(right,Dock.Right);line.Children.Add(right);
        var copy=new StackPanel();var name=Label(title,13,TextHeadingHex());name.FontWeight=FontWeights.SemiBold;copy.Children.Add(name);
        var summary=Label(state+(String.IsNullOrWhiteSpace(detail)?"":" · "+detail),12,state=="待审批"||state=="失败"?WarnHex():TextSecondaryHex());
        summary.Margin=new Thickness(0,3,0,0);copy.Children.Add(summary);line.Children.Add(copy);rows.Children.Add(line);
        rows.Children.Add(new Border{Height=1,Background=Ink(DividerHex())});
    }
}
}
