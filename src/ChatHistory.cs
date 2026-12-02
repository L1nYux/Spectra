using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
namespace L1nyux {
public sealed partial class MainWindow {
    readonly Dictionary<string,int> shownTurns=new Dictionary<string,int>();
    void AddHistoryMenu(FrameworkElement element,Turn turn) {
        var source=Chat;
        var menu=element.ContextMenu??new ContextMenu();
        if(menu.Items.Count>0)menu.Items.Add(new Separator());
        var fork=new MenuItem{Header="从此轮分叉为新对话"};
        fork.Click+=(s,e)=>Fork(source,turn,false,null);menu.Items.Add(fork);
        var redo=new MenuItem{Header="在新分支重新生成"};
        redo.Click+=(s,e)=>Fork(source,turn,true,turn.User);menu.Items.Add(redo);
        if(source.Turns.LastOrDefault()==turn) {
            var version=new MenuItem{Header="生成新回复版本",IsEnabled=!IsRunning(source)};
            version.Click+=(s,e)=>OpenReplyComparison(turn,false);menu.Items.Add(version);
        }
        var edit=new MenuItem{Header="编辑后在新分支重发"};
        edit.Click+=(s,e)=>{
            var dialog=new Window{Title="编辑并重发",Owner=this,Width=620,Height=380,MinWidth=420,MinHeight=260,WindowStartupLocation=WindowStartupLocation.CenterOwner};
            UiChrome.ApplyWindowTheme(dialog,darkMode,AccentHex());
            var panel=new DockPanel{Margin=new Thickness(18)};
            var intro=Label("修改消息内容并从此轮分叉为新对话重新发送，原对话历史保持不变。",13,TextSecondaryHex());
            intro.Margin=new Thickness(0,0,0,10);DockPanel.SetDock(intro,Dock.Top);panel.Children.Add(intro);
            var buttons=new StackPanel{Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right,Margin=new Thickness(0,12,0,0)};
            var cancel=Btn("取消",()=>dialog.Close());cancel.Margin=new Thickness(0,0,8,0);
            var value=new TextBox{Text=turn.User,AcceptsReturn=true,TextWrapping=TextWrapping.Wrap,VerticalContentAlignment=VerticalAlignment.Top,VerticalScrollBarVisibility=ScrollBarVisibility.Auto};
            var sendBtn=Btn("创建分支并发送",()=>{if(String.IsNullOrWhiteSpace(value.Text)&&!turn.Attachments.Any(a=>a.InScope(source.ProjectId)))return;dialog.Close();Fork(source,turn,true,value.Text);},true);
            buttons.Children.Add(cancel);buttons.Children.Add(sendBtn);
            DockPanel.SetDock(buttons,Dock.Bottom);panel.Children.Add(buttons);panel.Children.Add(value);dialog.Content=panel;dialog.ShowDialog();
        };
        menu.Items.Add(edit);element.ContextMenu=menu;
    }
    void Fork(Chat source,Turn pivot,bool replay,string text) {
        if(!w.Chats.Contains(source))return;
        int index=source.Turns.IndexOf(pivot);if(index<0)return;
        var branch=new Chat{Mode=w.Mode,ProjectId=source.ProjectId,CustomTitle=source.Title()+" · 分支",
            Turns=source.Turns.Take(index+(replay?0:1)).Select(t=>ReplyVersions.ContextTurn(source,t)).ToList(),
            Options=Store.Json().Deserialize<Dictionary<string,object>>(Store.Json().Serialize(source.Options))};
        if(replay) {
            branch.Draft=text;
            branch.Attachments=Store.Json().Deserialize<List<ProjectAttachment>>(Store.Json().Serialize(pivot.Attachments));
            branch.Attachments.RemoveAll(a=>!a.InScope(source.ProjectId));
        }
        w.Chats.Insert(0,branch);w.Active=branch.Id;dirty=true;
        if(!TrySave())return;
        if(source.Compaction!=null&&branch.Turns.Any(t=>t.Id==source.Compaction.ThroughTurn)) {
            if(DiskPersistence)ContextManager.Save(w,branch,source.Compaction);else branch.Compaction=source.Compaction;
        }
        Render();if(replay)SendChat();
    }
    IEnumerable<string> ExportEvents() {
        var turns=Chat.Turns.ToDictionary(t=>t.Id);
        foreach(var ev in Store.LoadChatEvents(w.Mode,Chat.Id)) {
            if(ev.Type=="turn_complete"&&ev.Payload.Remove("TraceStored")) {
                Turn turn;
                if(turns.TryGetValue(Convert.ToString(ev.Payload["TurnId"]),out turn)) {
                    try{var trace=turn.Trace;if(trace!=null)ev.Payload["Trace"]=trace;}
                    catch(System.IO.IOException){}
                    catch(UnauthorizedAccessException){}
                }
            }
            yield return Store.Json().Serialize(ev);
        }
    }
    void ExportChat() {
        var dialog=new Microsoft.Win32.SaveFileDialog {Title="导出对话",FileName="conversation",Filter="Markdown (*.md)|*.md|JSON Lines (*.jsonl)|*.jsonl|Harness 会话包 (*.hchat)|*.hchat",AddExtension=true};
        if(dialog.ShowDialog(this)!=true)return;
        if(dialog.FilterIndex==3){WriteConversationBundle(dialog.FileName);return;}
        try {
            string text;
            if(dialog.FilterIndex==2)text=DiskPersistence?
                String.Join("\n",ExportEvents())+"\n":
                String.Join("\n",Chat.Turns.Select(t=>Store.Json().Serialize(new {Type="turn_complete",Id=t.Id,Payload=t})))+"\n";
            else {
                var content=new StringBuilder("# "+Chat.Title()+"\n\n");
                foreach(var turn in Chat.Turns) {
                    var reply=ReplyVersions.SelectedReply(Chat,turn);
                    content.Append("## 你\n\n").Append(turn.User).Append("\n\n## ").Append(reply.Model).Append("\n\n").Append(reply.Answer).Append("\n\n");
                    foreach(var step in reply.ToolSteps)content.Append("- 工具 ").Append(step.Name).Append(step.IsError?"（失败）":"（完成）").Append('\n');
                }
                text=content.ToString();
            }
            WorkspaceToolProvider.AtomicBytes(dialog.FileName,new UTF8Encoding(false).GetBytes(text));Notice("对话已导出。");
        }catch(Exception error){Notice(error.Message);}
    }
}
}
