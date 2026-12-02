using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;

namespace L1nyux {
public sealed partial class MainWindow {
    sealed class ContextReviewData {
        internal readonly List<ContextItem> Items=new List<ContextItem>();
        internal string Summary,Error;
    }
    static ContextReviewData BuildReview(Workspace snapshot,HashSet<string> excluded) {
        var data=new ContextReviewData();var chat=snapshot.Current();
        chat.NextRequestExclusions.Clear();chat.NextRequestExclusions.UnionWith(excluded);
        string draft=chat.Draft;
        try {
            var hook=Engine.RequestHooks(snapshot,chat).Run(HookEvent.PreSend,null,draft);
            if(hook.Blocked)data.Error=hook.Text;else draft=hook.Text;
            ContextBreakdown breakdown;
            var messages=ContextManager.Build(snapshot,chat,draft,out breakdown,data.Items);
            var files=ContextManager.DraftFiles(snapshot,chat).ToList();
            data.Error=data.Error??L1nyux.Chat.AttachmentLimit(files.Count)??ModelCapabilities.Conflict(snapshot.Mode,snapshot.ActivePreset(),files,draft);
            object automatic;
            if(data.Error==null&&excluded.Count>0&&chat.Options.TryGetValue("auto_compaction",out automatic)&&Object.Equals(automatic,true))
                data.Error="本轮按所选上下文发送，暂停自动压缩。";
            string model=String.IsNullOrWhiteSpace(snapshot.Profile.Model)?"未选择模型":snapshot.Profile.Model;
            data.Summary=model+"  ·  约 "+Engine.Context(messages).ToString("N0")+" / "+snapshot.Profile.Limit.ToString("N0")+" tokens";
            if(breakdown.MediaCount>0)data.Summary+="  ·  含 "+breakdown.MediaCount+" 份媒体";
        } catch(Exception error){data.Error=Diagnostics.SafeText(error.Message);}
        return data;
    }
    void OpenContextReview() {
        if(page!="chat"||composer==null)return;
        if(pendingChat!=null){Notice("本轮正在生成，完成后可以检查下一轮上下文。");return;}
        var chat=Chat;var workspace=w;
        var excluded=new HashSet<string>(chat.NextRequestExclusions,StringComparer.OrdinalIgnoreCase);
        var dialog=new Window{Title="检查本轮上下文",Owner=this,ShowInTaskbar=false,Width=Math.Min(680,ActualWidth-36),Height=Math.Min(570,ActualHeight-48),
            MinWidth=390,MinHeight=320,WindowStartupLocation=WindowStartupLocation.CenterOwner};
        UiChrome.ApplyWindowTheme(dialog,darkMode,AccentHex());
        var layout=new Grid{Margin=new Thickness(18,15,18,15)};Row(layout);Row(layout);Row(layout);Row(layout,true);Row(layout);
        var summary=Label("正在计算本轮上下文…",14,TextHeadingHex());summary.FontWeight=FontWeights.SemiBold;Add(layout,summary,0);
        var status=Label("",12,WarnHex());status.Margin=new Thickness(0,5,0,0);status.Visibility=Visibility.Collapsed;Add(layout,status,1);
        var choice=new ComboBox{ItemsSource=new[]{"全部","指令","历史","附件"},SelectedIndex=0,MinWidth=125,HorizontalAlignment=HorizontalAlignment.Left,
            Margin=new Thickness(0,10,0,8)};
        Named(choice,"上下文项目类型");Add(layout,choice,2);
        var list=new ListBox{Background=Ink(T("#FFFFFF","#1A1D20")),BorderBrush=Ink(DividerHex()),BorderThickness=new Thickness(1),
            HorizontalContentAlignment=HorizontalAlignment.Stretch,IsTextSearchEnabled=false};
        Named(list,"本轮上下文项目");ScrollViewer.SetHorizontalScrollBarVisibility(list,ScrollBarVisibility.Disabled);
        VirtualizingStackPanel.SetVirtualizationMode(list,VirtualizationMode.Recycling);
        Add(layout,list,3);
        var empty=Label("该分类暂时没有上下文项目。",13,TextSecondaryHex());empty.Margin=new Thickness(10);empty.IsHitTestVisible=false;Add(layout,empty,3);
        var footer=new DockPanel{Margin=new Thickness(0,11,0,0)};
        var buttons=new WrapPanel{HorizontalAlignment=HorizontalAlignment.Right};DockPanel.SetDock(buttons,Dock.Right);footer.Children.Add(buttons);
        var reset=new Button{Style=StyleRes("GhostButton"),Content="恢复全部"};buttons.Children.Add(reset);
        var apply=Btn("应用到本轮",()=>{chat.NextRequestExclusions.Clear();chat.NextRequestExclusions.UnionWith(excluded);dialog.Close();},true);
        apply.Margin=new Thickness(8,0,0,0);apply.IsEnabled=false;buttons.Children.Add(apply);
        var hint=Label("取消勾选仅影响下一次发送。",12,TextSecondaryHex());hint.VerticalAlignment=VerticalAlignment.Center;footer.Children.Add(hint);Add(layout,footer,4);
        ContextReviewData data=null;
        string selected=null;
        Action show=()=>{
            var rows=data==null?new ContextItem[0]:data.Items.Where(item=>choice.SelectedIndex==0||item.Group==(string)choice.SelectedItem).ToArray();
            list.ItemsSource=rows;empty.Visibility=data!=null&&rows.Length==0?Visibility.Visible:Visibility.Collapsed;
            var current=rows.FirstOrDefault(item=>item.Key==selected);
            if(current!=null){list.SelectedItem=current;list.ScrollIntoView(current);}
        };
        int version=0;bool closed=false;
        Func<Task> refresh=async()=>{
            int request=++version;
            ContextReviewData next;
            try {
                var snapshot=Engine.RequestSnapshot(workspace,chat);
                var selection=new HashSet<string>(excluded,StringComparer.OrdinalIgnoreCase);
                next=await Task.Run(()=>BuildReview(snapshot,selection)).ConfigureAwait(false);
            } catch(Exception error){next=new ContextReviewData{Error=Diagnostics.SafeText(error.Message)};}
            await Dispatcher.InvokeAsync(()=>{
                if(closed||request!=version)return;
                data=next;summary.Text=data.Summary??"暂时无法估算本轮上下文";
                status.Text=data.Error??"";status.Visibility=data.Error==null?Visibility.Collapsed:Visibility.Visible;
                apply.IsEnabled=true;reset.IsEnabled=excluded.Count>0;show();
            });
        };
        choice.SelectionChanged+=(s,e)=>show();
        dialog.Loaded+=async(s,e)=>{choice.Focus();await refresh();};
        dialog.Closed+=(s,e)=>closed=true;
        dialog.PreviewKeyDown+=(s,e)=>{if(e.Key==Key.Escape){e.Handled=true;dialog.Close();}};
        reset.Click+=async(s,e)=>{excluded.Clear();await refresh();};
        list.ItemTemplate=ContextReviewTemplate(async(s,e)=>{
            var check=s as CheckBox;var item=check==null?null:check.DataContext as ContextItem;
            if(item==null||!item.Available)return;
            selected=item.Key;
            if(check.IsChecked==true)excluded.Remove(item.Key);else excluded.Add(item.Key);
            await refresh();
        });
        reset.IsEnabled=false;
        dialog.Content=layout;dialog.ShowDialog();UpdateMeter();
    }
    DataTemplate ContextReviewTemplate(RoutedEventHandler toggle) {
        var row=new FrameworkElementFactory(typeof(DockPanel));row.SetValue(FrameworkElement.MarginProperty,new Thickness(7,4,7,4));
        row.SetBinding(FrameworkElement.ToolTipProperty,new Binding("Preview"));
        var check=new FrameworkElementFactory(typeof(CheckBox));check.SetValue(DockPanel.DockProperty,Dock.Left);
        check.SetValue(FrameworkElement.MarginProperty,new Thickness(0,0,8,0));check.SetValue(FrameworkElement.VerticalAlignmentProperty,VerticalAlignment.Center);
        check.SetBinding(ToggleButton.IsCheckedProperty,new Binding("Included"){Mode=BindingMode.OneWay});
        check.SetBinding(UIElement.IsEnabledProperty,new Binding("Available"));
        check.SetBinding(System.Windows.Automation.AutomationProperties.NameProperty,new Binding("Label"));row.AppendChild(check);
        check.AddHandler(ButtonBase.ClickEvent,toggle);
        var text=new FrameworkElementFactory(typeof(StackPanel));row.AppendChild(text);
        var caption=new FrameworkElementFactory(typeof(TextBlock));caption.SetBinding(TextBlock.TextProperty,new Binding("Label"));
        caption.SetValue(TextBlock.ForegroundProperty,Ink(TextHeadingHex()));caption.SetValue(TextBlock.TextTrimmingProperty,TextTrimming.CharacterEllipsis);text.AppendChild(caption);
        var detail=new FrameworkElementFactory(typeof(TextBlock));detail.SetBinding(TextBlock.TextProperty,new Binding("Detail"));
        detail.SetValue(TextBlock.ForegroundProperty,Ink(TextSecondaryHex()));detail.SetValue(TextBlock.FontSizeProperty,12d);
        detail.SetValue(TextBlock.TextTrimmingProperty,TextTrimming.CharacterEllipsis);text.AppendChild(detail);
        return new DataTemplate{VisualTree=row};
    }

    void ShowSendConflict(string message,string draft,List<ProjectAttachment> files,RetryItem retry) {
        if(!Local&&ModelCapabilities.Conflict(w.Mode,ProjectTemplates.TemplatePreset(w,Chat)??w.ActivePreset(),files,draft)!=null) {
            Notice(message);ChooseSendPreset(draft,files,retry);return;
        }
        Notice(message);
    }
    void ChooseSendPreset(string draft,IEnumerable<ProjectAttachment> files,RetryItem retry) {
        var selectedFiles=files.ToList();
        var compatible=w.Presets.Where(p=>!String.IsNullOrWhiteSpace(p.Model)&&ModelCapabilities.Conflict(Space.Online,p,selectedFiles,draft)==null).ToList();
        if(compatible.Count==0){Notice("没有可用的 API 预设。可排除不兼容的附件，或在模型设置中配置其他预设。");return;}
        ShowPalette(retry==null?"切换 API 预设":"换模型重试","搜索 API 预设或模型名",compatible.Select(p=>new PaletteItem(p.Name+" · "+p.Model,
            PresetSummary(p,selectedFiles),()=>{
                if(retry!=null){SendRequest(retry,p,null);return;}
                if(PickPresetForChat(p.Id))Render();
            })).ToList());
    }
    static string PresetSummary(ProviderPreset preset,IEnumerable<ProjectAttachment> files) {
        var selected=new HashSet<string>(files.Select(ModelCapabilities.MediaKind).Where(kind=>kind!=null),StringComparer.Ordinal);
        if(selected.Count==0)selected.Add("text");
        bool hasUnknown=selected.Any(kind=>ModelCapabilities.State(preset,kind)==null);
        return hasUnknown?"相关能力含未知项":"相关能力已标记";
    }
}
}
