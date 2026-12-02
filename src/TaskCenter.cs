using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace L1nyux {
public sealed partial class MainWindow {
    Window taskCenter;

    void OpenTaskCenter() {
        if(taskCenter!=null){taskCenter.Activate();return;}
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
            string projectRequest=bridge==null?null:bridge.PendingProject();
            string signature=filters.SelectedIndex+"|"+projectRequest+"|"+String.Join("|",approvals.Select(a=>Convert.ToString(a["id"])))+"|"+
                String.Join("|",tasks.Select(r=>r.Started.Ticks+":"+StateOf(r)+":"+r.Approval+":"+r.Chat.Visible+":"+r.Chat.Title()));
            if(signature==previous)return;
            previous=signature;rows.Children.Clear();
            int filter=filters.SelectedIndex;
            if((filter==0||filter==2)&&projectRequest!=null) {
                var project=GeminiProjects.Find(projectRequest);
                AddTaskRow(rows,"Gemini · 项目切换申请",project==null?"等待选择项目":project.Name,"待审批",new[]{GhostBtn("前往审批",()=>Navigate("gemini"))});
            }
            if(filter==0||filter==2)foreach(var approval in approvals) {
                var item=approval;
                AddTaskRow(rows,Convert.ToString(item["summary"]),"Gemini 网页桥接","待审批",new[]{ChipBtn("审查",()=>ReviewGeminiRequest(bridge,item))});
            }
            foreach(var run in tasks) {
                bool active=run.Finished==default(DateTimeOffset),waiting=run.ApprovalWindow!=null;
                if(filter==1&&!active||filter==2&&!waiting||filter==3&&active)continue;
                var item=run;var actions=new List<Button>();
                if(item.Workspace.Chats.Contains(item.Chat)&&item.Chat.Visible)
                    actions.Add(GhostBtn("打开会话",()=>OpenTaskConversation(item)));
                if(waiting)actions.Add(ChipBtn("审查",()=>{if(item.ApprovalWindow!=null)item.ApprovalWindow.Activate();}));
                if(active)actions.Add(GhostBtn("停止",()=>{if(runs.Find(item.Workspace.Mode,item.Chat.Id)==item)item.Cancellation.Cancel();}));
                string details=String.Join(" · ",new[]{item.Comparison?"回复版本":item.Workspace.Mode==Space.Local?"本地":"联网",
                    item.Model,item.Started.ToLocalTime().ToString("HH:mm"),ContextManager.Excerpt(item.Approval??item.Outcome,150)}.Where(value=>!String.IsNullOrEmpty(value)));
                AddTaskRow(rows,item.Chat.Title(),details,StateOf(item),actions);
            }
            if(rows.Children.Count==0)rows.Children.Add(Label("此处暂时没有任务。",13,TextSecondaryHex()));
        };
        var timer=new DispatcherTimer{Interval=TimeSpan.FromMilliseconds(650)};
        timer.Tick+=(s,e)=>update();filters.SelectionChanged+=(s,e)=>update();
        dialog.Closed+=(s,e)=>{timer.Stop();taskCenter=null;};
        dialog.Content=layout;update();timer.Start();dialog.Show();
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
