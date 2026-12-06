using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;

namespace L1nyux {
public sealed partial class MainWindow {
    sealed class PaletteItem {
        public string Title {get;private set;}
        public string Context {get;private set;}
        internal readonly Action Execute;
        internal PaletteItem(string title,string context,Action execute){Title=title;Context=context;Execute=execute;}
    }

    void ShowPalette(string title,string prompt,List<PaletteItem> entries) {
        var dialog=new Window{Title=title,Owner=this,Width=Math.Min(560,ActualWidth-36),Height=Math.Min(420,ActualHeight-44),
            WindowStartupLocation=WindowStartupLocation.CenterOwner,ResizeMode=ResizeMode.NoResize,ShowInTaskbar=false};
        UiChrome.ApplyWindowTheme(dialog,darkMode,AccentHex());
        dialog.Resources["ItemSelectedBg"]=Ink(AccentTintHex());
        dialog.Resources["ItemSelectedBorder"]=Ink(AccentBorderHex());
        var layout=new Grid{Margin=new Thickness(16,14,16,14)};Row(layout);Row(layout);Row(layout,true);Row(layout);
        var label=Label(prompt,13,TextSecondaryHex());label.Margin=new Thickness(0,0,0,6);Add(layout,label,0);
        var search=new TextBox{Margin=new Thickness(0,0,0,10)};Named(search,prompt);Add(layout,search,1);
        var results=new ListBox{Background=Ink(T("#FFFFFF","#1A1D20")),Foreground=Ink(TextHeadingHex()),BorderBrush=Ink(DividerHex()),BorderThickness=new Thickness(1),
            HorizontalContentAlignment=HorizontalAlignment.Stretch,IsTextSearchEnabled=false};
        Named(results,"搜索结果");ScrollViewer.SetHorizontalScrollBarVisibility(results,ScrollBarVisibility.Disabled);
        var template=new DataTemplate();var row=new FrameworkElementFactory(typeof(DockPanel));row.SetValue(FrameworkElement.MarginProperty,new Thickness(8,6,8,6));
        var context=new FrameworkElementFactory(typeof(TextBlock));context.SetBinding(TextBlock.TextProperty,new Binding("Context"));
        context.SetValue(DockPanel.DockProperty,Dock.Right);context.SetValue(TextBlock.ForegroundProperty,Ink(TextSecondaryHex()));
        context.SetValue(TextBlock.FontSizeProperty,12d);context.SetValue(FrameworkElement.MarginProperty,new Thickness(12,1,0,0));row.AppendChild(context);
        var name=new FrameworkElementFactory(typeof(TextBlock));name.SetBinding(TextBlock.TextProperty,new Binding("Title"));
        name.SetValue(TextBlock.TextTrimmingProperty,TextTrimming.CharacterEllipsis);row.AppendChild(name);
        template.VisualTree=row;results.ItemTemplate=template;Add(layout,results,2);
        var hint=Label("↑ ↓ 选择    Enter 执行    Esc 关闭",12,TextSecondaryHex());hint.Margin=new Thickness(0,10,0,0);Add(layout,hint,3);
        var empty=Label("没有匹配的结果",13,TextSecondaryHex());empty.Margin=new Thickness(14);empty.IsHitTestVisible=false;Add(layout,empty,2);
        Action filter=()=>{
            var terms=search.Text.Split((char[])null,StringSplitOptions.RemoveEmptyEntries);
            var matches=entries.Where(item=>terms.All(term=>(item.Title+" "+item.Context).IndexOf(term,StringComparison.OrdinalIgnoreCase)>=0))
                .OrderByDescending(item=>search.Text.Length>0&&item.Title.StartsWith(search.Text,StringComparison.OrdinalIgnoreCase)).ToArray();
            results.ItemsSource=matches;results.SelectedIndex=matches.Length==0?-1:0;
            empty.Visibility=matches.Length==0?Visibility.Visible:Visibility.Collapsed;
        };
        PaletteItem chosen=null;
        Action accept=()=>{chosen=results.SelectedItem as PaletteItem;if(chosen!=null)dialog.Close();};
        search.TextChanged+=(s,e)=>filter();
        dialog.PreviewKeyDown+=(s,e)=>{
            if(e.Key==Key.Escape){e.Handled=true;dialog.Close();return;}
            if(e.Key==Key.Enter){e.Handled=true;accept();return;}
            if(e.Key!=Key.Up&&e.Key!=Key.Down||results.Items.Count==0)return;
            e.Handled=true;int next=results.SelectedIndex+(e.Key==Key.Down?1:-1);
            results.SelectedIndex=Math.Max(0,Math.Min(results.Items.Count-1,next));results.ScrollIntoView(results.SelectedItem);
        };
        results.MouseDoubleClick+=(s,e)=>{
            if(ItemsControl.ContainerFromElement(results,e.OriginalSource as DependencyObject) is ListBoxItem)accept();
        };
        dialog.Loaded+=(s,e)=>search.Focus();filter();dialog.Content=layout;dialog.ShowDialog();
        if(chosen!=null)chosen.Execute();
    }

    void OpenCommandPalette() {
        var entries=new List<PaletteItem>();
        Action<string,Action> add=(name,execute)=>entries.Add(new PaletteItem(name,"命令",execute));
        add("切换到本地模式",()=>Switch(Space.Local));add("切换到联网模式",()=>Switch(Space.Online));
        if(!GeminiPage)add("切换到 Gemini 网页工程",OpenGeminiMode);
        add("打开存储与缓存",()=>Navigate(GeminiPage?"gemini-storage":"storage"));
        add("打开任务中心",OpenTaskCenter);
        add("连接诊断",OpenConnectionDiagnostics);
        add("外观与光学主题设置",OpenAppearanceWindow);
        add("切换光效档位（完整 / 专注 / 静默）",CycleOpticsLevel);
        if(GeminiPage) {
            add("Gemini 项目管理",()=>Navigate("gemini-projects"));
            if(gemini!=null&&gemini.AuditPath!=null)add("打开 Gemini 工具审计",()=>OpenAudit(gemini.AuditPath));
            foreach(var project in GeminiProjects.Items)entries.Add(new PaletteItem(project.Name,"Gemini 项目",()=>SelectGeminiProject(project)));
        } else {
            add("新建对话",NewChat);add("搜索对话历史",OpenWorkspaceSearch);add("打开设置",()=>Navigate("settings"));add("打开扩展",()=>Navigate("extensions"));
            add("打开工具审计",()=>OpenAudit(AuditLog.PathFor(w.Mode)));add("导出当前对话",ExportChat);
            add("归档与回收站",OpenConversationLibrary);add("导入会话包",ImportConversation);add("导出会话包",ExportConversationBundle);
            add("项目模板",ChooseProjectTemplates);
            add("压缩当前对话",CompactCurrentChat);add("项目管理",()=>Navigate("online-projects"));
            if(Local) add("切换本地 GGUF 模型",ChoosePaletteModel);
            else foreach(var preset in w.Presets) {
                entries.Add(new PaletteItem(preset.Name+" · "+preset.Model,"API 预设",()=>{
                    if(PickPresetForChat(preset.Id))Navigate("chat");
                }));
            }
            Action<Project> select=project=>{
                if(IsRunning(Chat)){Notice("请在此对话生成结束后切换项目。");return;}
                Chat.ChangeProject(project==null?null:project.Id);w.Projects.Selected=Chat.ProjectId;
                RememberProjects(false);Navigate("chat");
            };
            entries.Add(new PaletteItem("常规对话","切换项目",()=>select(null)));
            foreach(var project in w.Projects.Items)entries.Add(new PaletteItem(project.Name,"切换项目",()=>select(project)));
            foreach(var plugin in w.Extensions.Where(item=>item.Enabled&&item.Kind=="plugin")) {
                entries.Add(new PaletteItem(plugin.Name,"运行插件",()=>{
                    Chat.Draft=Extensions.Apply(plugin,Chat.Draft);Changed(true);Navigate("chat");
                    if(composer!=null){composer.Focus();composer.CaretIndex=composer.Text.Length;}
                }));
            }
        }
        foreach(var workspace in workspaces.Values.ToArray())foreach(var chat in workspace.Chats.Where(chat=>chat.Visible)) {
            var project=workspace.Projects.Find(chat.ProjectId);
            string context=(workspace.Mode==Space.Local?"本地对话":"联网对话")+(project==null?"":" · "+project.Name);
            entries.Add(new PaletteItem(chat.Title(),context,()=>{
                if(dirty&&!TrySave())return;
                if(GeminiPage||workspace!=w)Switch(workspace.Mode);
                if(workspace!=w||GeminiPage)return;
                w.Active=chat.Id;Changed();Navigate("chat");
            }));
        }
        ShowPalette("命令面板","搜索命令、对话、项目或模型",entries);
    }

    async void ChoosePaletteModel() {
        var workspace=w;var profile=workspace.Profile;
        Notice("正在查找本地 GGUF 模型…");
        try {
            var models=await Task.Run(()=>ModelCatalog.Scan(profile));
            if(workspace!=w||GeminiPage||closing)return;
            if(models.Count==0){Navigate("settings");Notice("未发现 GGUF 模型，请选择模型文件。");return;}
            Notice("");
            ShowPalette("切换本地模型","搜索 GGUF 模型",models.Select(model=>new PaletteItem(model.Name,
                (model.Bytes/1073741824d).ToString("0.##")+" GiB",()=>{
                    try {
                        SaveLocalChoice(model.Path,profile.Limit.ToString(),profile.ModelDirectory,model.Name,
                            profile.Jailbreak&&String.Equals(profile.ModelPath,model.Path,StringComparison.OrdinalIgnoreCase),
                            String.Equals(profile.ModelPath,model.Path,StringComparison.OrdinalIgnoreCase)?profile.JailbreakProfile:null,p=>{});
                        Navigate("chat");
                    } catch(Exception error){Notice(error.Message);}
                })).ToList());
        } catch(Exception error){if(workspace==w&&!closing)Notice(error.Message);}
    }
}
}
