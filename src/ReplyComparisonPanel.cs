using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace L1nyux {
internal sealed class ReplyRoute {
    internal ProviderPreset Preset;
    internal Profile LocalProfile;
    internal Space Mode {get{return Preset==null?Space.Local:Space.Online;}}
    public string Label {get{return Preset==null?"本地 · "+LocalProfile.Model:"联网 · "+Preset.Name+" · "+Preset.Model;}}
    internal string Key {get{return Preset==null?LocalProfile.ModelPath:Preset.Id;}}
}
internal static class ReplyComparison {
    internal static Workspace Prepare(Workspace source,Chat session,Turn original,ReplyRoute route) {
        var frozen=Engine.RequestSnapshot(source,session);var chat=frozen.Current();
        int at=session.Turns.IndexOf(original);
        if(at<0||at!=session.Turns.Count-1)throw new InvalidOperationException("请在最后一轮生成回复版本。");
        chat.Turns.RemoveRange(at,chat.Turns.Count-at);chat.Draft=original.User;
        chat.Attachments=Engine.CopyTurn(original).Attachments;
        chat.NextRequestExclusions.Clear();chat.Options["disable_tools"]=true;
        ProjectTemplates.ClearModel(chat);
        chat.Mode=route.Mode;
        var workspace=new Workspace{Mode=route.Mode,Profile=route.LocalProfile==null?new Profile():route.LocalProfile,
            Projects=frozen.Projects,Active=chat.Id,Chats=new List<Chat>{chat},
            Extensions=frozen.Extensions.Where(item=>item.Kind=="skill").ToList()};
        if(route.Preset!=null) {
            workspace.Presets.Add(route.Preset);workspace.SelectPreset(route.Preset.Id);
        }
        workspace.Profile.Jailbreak=false;workspace.Profile.JailbreakProfile=null;
        var files=ContextManager.DraftFiles(workspace,chat).ToList();
        if(files.Count!=chat.Attachments.Count)throw new InvalidOperationException("原回合包含已不在当前项目中的附件，无法用同一输入重试。");
        string problem=ModelCapabilities.Conflict(workspace.Mode,workspace.PresetForCapabilities(),files,chat.Draft);
        if(problem!=null)throw new InvalidOperationException(problem);
        return workspace;
    }
}

public sealed partial class MainWindow {
    sealed class ComparisonColumn {
        internal TextBlock Header,Stats;
        internal TextBox Output;
        internal Button Select;
        internal Turn Reply;
        internal string Error;
        internal volatile string LiveText;
    }

    void AddReplyVersionControls(Panel actions,Turn original) {
        ReplySet group;
        bool hasVersions=Chat.Replies.TryGetValue(original.Id??"",out group)&&group.Alternatives.Count>0;
        bool last=Chat.Turns.LastOrDefault()==original;
        if(!last&&!hasVersions)return;
        if(hasVersions) {
            int index=String.IsNullOrEmpty(group.Selected)?1:group.Alternatives.FindIndex(reply=>reply.Id==group.Selected)+2;
            var versions=GhostBtn("版本 "+index+" / "+(group.Alternatives.Count+1),()=>ShowReplyVersions(original));
            versions.FontSize=12;versions.MinHeight=24;versions.Padding=new Thickness(7,2,7,2);actions.Children.Add(versions);
        }
        if(last) {
            var compare=GhostBtn("对比模型",()=>OpenReplyComparison(original,true));
            compare.FontSize=12;compare.MinHeight=24;compare.Padding=new Thickness(7,2,7,2);actions.Children.Add(compare);
        }
    }

    void ShowReplyVersions(Turn original) {
        var workspace=w;var chat=Chat;ReplySet set;
        if(!chat.Replies.TryGetValue(original.Id,out set))return;
        var dialog=new Window{Title="回复版本",Owner=this,Width=650,Height=490,MinWidth=430,MinHeight=320,ShowInTaskbar=false,
            WindowStartupLocation=WindowStartupLocation.CenterOwner};
        UiChrome.ApplyWindowTheme(dialog,darkMode,AccentHex());
        var layout=new DockPanel{Margin=new Thickness(18)};
        var choices=new ComboBox{Margin=new Thickness(0,0,0,10)};
        var all=new[]{original}.Concat(set.Alternatives).ToArray();
        choices.ItemsSource=all.Select((reply,i)=>"版本 "+(i+1)+" · "+reply.Model).ToArray();
        choices.SelectedIndex=Math.Max(0,Array.IndexOf(all,ReplyVersions.SelectedReply(chat,original)));
        DockPanel.SetDock(choices,Dock.Top);layout.Children.Add(choices);
        var footer=new DockPanel{Margin=new Thickness(0,10,0,0)};
        var apply=Btn("使用此版本",()=>{
            if(UseReplyVersion(workspace,chat,original,all[choices.SelectedIndex]))dialog.Close();
        },true);
        DockPanel.SetDock(apply,Dock.Right);footer.Children.Add(apply);
        var stats=Label("",12,TextSecondaryHex());stats.VerticalAlignment=VerticalAlignment.Center;footer.Children.Add(stats);
        DockPanel.SetDock(footer,Dock.Bottom);layout.Children.Add(footer);
        var output=ComparisonOutput();layout.Children.Add(output);
        Action show=()=>{
            var reply=all[choices.SelectedIndex];output.Text=ReplyText(reply);stats.Text=ReplyStats(reply);
            apply.IsEnabled=chat.Turns.LastOrDefault()==original&&runs.Find(workspace.Mode,chat.Id)==null&&reply!=ReplyVersions.SelectedReply(chat,original);
            if(chat.Turns.LastOrDefault()!=original)apply.ToolTip="可以查看旧版本。要从旧回合采用其他回复，请从该轮分叉。";
        };
        choices.SelectionChanged+=(s,e)=>show();show();dialog.Content=layout;dialog.Show();
    }

    bool UseReplyVersion(Workspace workspace,Chat chat,Turn original,Turn reply) {
        if(closing||operation!=null||chat.Turns.LastOrDefault()!=original||runs.Find(workspace.Mode,chat.Id)!=null)return false;
        try {
            Store.SelectReply(workspace,chat,original,reply==original?null:reply.Id,DiskPersistence);
            if(!DiskPersistence)save(workspace);
            if(w==workspace&&Chat==chat&&!GeminiPage){RefreshWorkspaceSearch();Render();}
            return true;
        } catch(Exception error){MessageBox.Show(this,Diagnostics.SafeText(error.Message),"使用回复版本");return false;}
    }

    void OpenReplyComparison(Turn original,bool pair) {
        var workspace=w;var chat=Chat;
        if(operation!=null||IsRunning(chat)||chat.Turns.LastOrDefault()!=original||!chat.Visible)return;
        if(dirty&&!TrySave())return;
        if(String.IsNullOrEmpty(original.Id))original.Id=Guid.NewGuid().ToString("N");
        var dialog=new Window{Title=pair?"对比模型":"生成新回复版本",Owner=this,Width=pair?950:655,Height=560,
            MinWidth=pair?615:420,MinHeight=380,ShowInTaskbar=false,WindowStartupLocation=WindowStartupLocation.CenterOwner};
        UiChrome.ApplyWindowTheme(dialog,darkMode,AccentHex());
        var layout=new DockPanel{Margin=new Thickness(17)};
        var instruction=Label("使用同一轮消息和较早的对话内容。对比期间工具关闭，联网预设会接收这份上下文。",12,TextSecondaryHex());
        instruction.Margin=new Thickness(0,0,0,10);DockPanel.SetDock(instruction,Dock.Top);layout.Children.Add(instruction);
        var top=new DockPanel{Margin=new Thickness(0,0,0,12)};DockPanel.SetDock(top,Dock.Top);layout.Children.Add(top);
        ChatRun run=null;bool closed=false;
        var state=Label("正在读取模型…",12,TextSecondaryHex());state.Margin=new Thickness(0,0,0,8);DockPanel.SetDock(state,Dock.Top);layout.Children.Add(state);
        var start=Btn(pair?"开始对比":"开始生成",()=>{},true);start.IsEnabled=false;start.Margin=new Thickness(8,0,0,0);DockPanel.SetDock(start,Dock.Right);top.Children.Add(start);
        var cancel=GhostBtn("停止",()=>{if(run!=null&&runs.Find(workspace.Mode,chat.Id)==run)run.RequestStop();});
        cancel.Visibility=Visibility.Collapsed;DockPanel.SetDock(cancel,Dock.Right);top.Children.Add(cancel);
        var choices=new Grid();top.Children.Add(choices);
        var results=new Grid();layout.Children.Add(results);
        var selectors=new List<ComboBox>();var columns=new List<ComparisonColumn>();
        for(int i=0;i<(pair?2:1);i++) {
            choices.ColumnDefinitions.Add(new ColumnDefinition());results.ColumnDefinitions.Add(new ColumnDefinition());
            var selector=new ComboBox{DisplayMemberPath="Label",Margin=new Thickness(0,0,i==0&&pair?8:0,0),MinWidth=130};
            Named(selector,i==0?"第一个模型":"第二个模型");Grid.SetColumn(selector,i);choices.Children.Add(selector);selectors.Add(selector);
            var column=new ComparisonColumn{Header=Label("",14,TextHeadingHex()),Stats=Label("",12,TextSecondaryHex()),Output=ComparisonOutput()};
            var pane=new DockPanel{Margin=new Thickness(i==0?0:8,0,0,0)};
            column.Header.FontWeight=FontWeights.SemiBold;column.Header.Margin=new Thickness(0,0,0,5);
            DockPanel.SetDock(column.Header,Dock.Top);pane.Children.Add(column.Header);
            var footer=new DockPanel{Margin=new Thickness(0,8,0,0)};
            column.Select=ChipBtn("使用此版本",()=>{
                if(column.Reply!=null&&UseReplyVersion(workspace,chat,original,column.Reply))state.Text="已采用「"+column.Reply.Model+"」的回复。";
            });
            column.Select.IsEnabled=false;DockPanel.SetDock(column.Select,Dock.Right);footer.Children.Add(column.Select);
            column.Stats.VerticalAlignment=VerticalAlignment.Center;footer.Children.Add(column.Stats);
            DockPanel.SetDock(footer,Dock.Bottom);pane.Children.Add(footer);pane.Children.Add(column.Output);
            Grid.SetColumn(pane,i);results.Children.Add(pane);columns.Add(column);
        }
        Action availability=()=>{
            var selected=selectors.Select(box=>box.SelectedItem as ReplyRoute).ToArray();
            start.IsEnabled=run==null&&selected.All(route=>route!=null)&&(!pair||selected[0].Mode!=selected[1].Mode||selected[0].Key!=selected[1].Key);
        };
        var previewTimer=new DispatcherTimer{Interval=TimeSpan.FromMilliseconds(120)};
        previewTimer.Tick+=(s,e)=>{
            foreach(var column in columns) {
                string value=column.LiveText;
                if(column.Reply==null&&column.Error==null&&value!=null&&column.Output.Text!=value&&column.Output.SelectionLength==0)column.Output.Text=value;
            }
        };
        foreach(var selector in selectors)selector.SelectionChanged+=(s,e)=>availability();
        start.Click+=async(s,e)=>{
            if(run!=null||!chat.Visible||runs.Find(workspace.Mode,chat.Id)!=null||chat.Turns.LastOrDefault()!=original){state.Text="请在原回合仍为最后一轮时重试。";return;}
            var routes=selectors.Select(box=>(ReplyRoute)box.SelectedItem).ToArray();
            Workspace[] requests;
            try {requests=routes.Select(route=>ReplyComparison.Prepare(workspace,chat,original,route)).ToArray();}
            catch(Exception error){state.Text=Diagnostics.SafeText(error.Message);return;}
            var current=new ChatRun{Workspace=workspace,Chat=chat,Comparison=true,UsesLocal=routes.Any(route=>route.Mode==Space.Local),
                Draft=original.User,Model=String.Join(" / ",requests.Select(request=>request.Profile.Model)),State=pair?"对比中":"生成版本"};
            run=current;runs.Add(current);start.IsEnabled=false;cancel.Visibility=Visibility.Visible;
            foreach(var selector in selectors)selector.IsEnabled=false;
            state.Text=pair?"正在生成两份回复…":"正在生成回复…";
            previewTimer.Start();
            if(w==workspace&&Chat==chat)Render();
            var pending=columns.Select((column,i)=>RunComparisonColumn(current,requests[i],workspace,chat,original,routes[i],column)).ToArray();
            await Task.WhenAll(pending);
            await Dispatcher.InvokeAsync(()=>{
                previewTimer.Stop();
                bool cancelled=current.StopRequested;
                int succeeded=columns.Count(column=>column.Reply!=null);
                string outcome=succeeded+" / "+columns.Count+" 份回复已保存。";
                string reason=String.Join(" · ",columns.Where(column=>column.Error!=null).Select(column=>ContextManager.Excerpt(column.Error,90)));
                runs.Finish(current,cancelled?"已停止":succeeded==columns.Count?"已完成":"失败",outcome+reason);
                if(!closed){state.Text=outcome;cancel.Visibility=Visibility.Collapsed;foreach(var column in columns)column.Select.IsEnabled=column.Reply!=null;}
                if(!closing&&w==workspace&&Chat==chat&&!GeminiPage){RefreshWorkspaceSearch();Render();}
            });
        };
        dialog.Loaded+=async(s,e)=>{
            try {
                var routes=await LoadReplyRoutes(workspace).ConfigureAwait(false);
                await Dispatcher.InvokeAsync(()=>{
                    if(closed)return;
                    for(int i=0;i<selectors.Count;i++){selectors[i].ItemsSource=routes;selectors[i].SelectedIndex=routes.Count>i?i:-1;}
                    state.Text=routes.Count<(pair?2:1)?"请先在模型设置中添加可用模型或 API 预设。":"";
                    availability();
                });
            } catch(Exception error){Dispatcher.Invoke(new Action(()=>{if(!closed)state.Text=Diagnostics.SafeText(error.Message);}));}
        };
        dialog.Closed+=(s,e)=>{closed=true;previewTimer.Stop();};dialog.Content=layout;dialog.Show();
    }

    async Task<List<ReplyRoute>> LoadReplyRoutes(Workspace first) {
        Workspace other;
        var mode=first.Mode==Space.Local?Space.Online:Space.Local;
        if(!workspaces.TryGetValue(mode,out other)) {
            try{workspaces[mode]=other=load(mode);}catch(Exception error){Diagnostics.Log("reply.routes","warn",Diagnostics.SafeText(error.Message));}
        }
        var work=new[]{first,other}.Where(item=>item!=null).ToArray();
        var routes=new List<ReplyRoute>();
        foreach(var space in work.Where(item=>item.Mode==Space.Online)) {
            space.SyncPresets();
            routes.AddRange(space.Presets.Where(preset=>!String.IsNullOrWhiteSpace(preset.Model))
                .OrderByDescending(preset=>preset.Id==space.ActivePresetId)
                .Select(preset=>{
                    var copy=Store.Json().Deserialize<ProviderPreset>(Store.Json().Serialize(preset));
                    copy.Jailbreak=false;copy.JailbreakProfile=null;return new ReplyRoute{Preset=copy};
                }));
        }
        var local=work.FirstOrDefault(item=>item.Mode==Space.Local);
        if(local!=null) {
            string profile=Store.Json().Serialize(local.Profile);
            var models=await Task.Run(()=>ModelCatalog.Scan(Store.Json().Deserialize<Profile>(profile))).ConfigureAwait(false);
            var localRoutes=models.Select(model=>{
                var settings=Store.Json().Deserialize<Profile>(profile);settings.Model=model.Name;settings.ModelPath=model.Path;
                settings.Jailbreak=false;settings.JailbreakProfile=null;return new ReplyRoute{LocalProfile=settings};
            });
            if(first.Mode==Space.Local)routes.InsertRange(0,localRoutes);else routes.AddRange(localRoutes);
        }
        return routes;
    }

    async Task RunComparisonColumn(ChatRun run,Workspace request,Workspace origin,Chat chat,Turn original,ReplyRoute route,ComparisonColumn column) {
        column.Header.Text=route.Label;
        column.Output.Text="等待模型回复…";
        try {
            var token=run.Cancellation.Token;
            var response=await runs.RunModeAsync(route.Mode,run,()=>Engine.Send(request,request.Current(),original.User,text=>column.LiveText=text,token),()=>{}).ConfigureAwait(false);
            await Dispatcher.InvokeAsync(()=>{
                if(closing)return;
                Store.RecordReply(origin,chat,original,response,DiskPersistence);
                if(!DiskPersistence)save(origin);
                column.Reply=response;column.Output.Text=ReplyText(response);column.Stats.Text=ReplyStats(response);
            });
        } catch(Exception error) {
            string message=error is OperationCanceledException&&run.Cancellation.IsCancellationRequested?run.CancellationMessage:Diagnostics.SafeText(error.Message);
            Dispatcher.Invoke(new Action(()=>{
                column.Error=message;
                if(String.IsNullOrEmpty(column.LiveText))column.Output.Text=message;
                else {column.Output.Text=column.LiveText;column.Stats.Text=message;}
            }));
        }
    }

    TextBox ComparisonOutput() {
        return new TextBox{Style=StyleRes("MessageTextBox"),VerticalScrollBarVisibility=ScrollBarVisibility.Auto,TextWrapping=TextWrapping.Wrap,
            Padding=new Thickness(10),BorderThickness=new Thickness(1),BorderBrush=Ink(DividerHex()),Background=Ink(T("#FFFFFF","#191D22"))};
    }
    static string ReplyText(Turn reply){return String.IsNullOrWhiteSpace(reply.Answer)?reply.Reasoning:reply.Answer;}
    static string ReplyStats(Turn reply) {
        return String.Format(CultureInfo.CurrentCulture,"首字 {0:N0} ms · 总计 {1:N0} ms\n{2:N0} 输入 / {3:N0} 输出",reply.Metrics.TtftMs,reply.Metrics.TotalMs,reply.Input,reply.Output);
    }
}
}
