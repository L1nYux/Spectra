using System;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;

namespace L1nyux {
public sealed partial class MainWindow {
    Button contextWarning;
    bool compactingContext;

    void AddComposerActions(StackPanel original,StackPanel box,DockPanel toolbar,Button model) {
        original.Children.Clear();toolbar.Children.Remove(original);
        var more=GhostBtn("",()=>{});more.Content=VectorIcon("M1,7 H3 M7,7 H9 M13,7 H15",TextSecondaryHex(),15);
        Named(more,"上下文与更多");more.ToolTip="上下文与更多";more.Padding=new Thickness(5);more.MinHeight=28;more.Margin=new Thickness(2,0,5,0);
        more.Click+=(s,e)=>OpenComposerMenu(more);DockPanel.SetDock(more,Dock.Right);toolbar.Children.Add(more);

        var actions=new Grid {VerticalAlignment=VerticalAlignment.Center};
        actions.ColumnDefinitions.Add(new ColumnDefinition {Width=new GridLength(30)});
        actions.ColumnDefinitions.Add(new ColumnDefinition {Width=new GridLength(1,GridUnitType.Star),MaxWidth=200});
        actions.ColumnDefinitions.Add(new ColumnDefinition {Width=new GridLength(1.05,GridUnitType.Star),MaxWidth=180});
        actions.ColumnDefinitions.Add(new ColumnDefinition {Width=new GridLength(1.05,GridUnitType.Star),MaxWidth=160});
        toolbar.Children.Add(actions);
        var plus=GhostBtn("",()=>{});plus.Content=VectorIcon("M1,8 H15 M8,1 V15",TextSecondaryHex(),14);
        plus.Padding=new Thickness(6);plus.MinHeight=28;plus.ToolTip="添加文件或运行插件";Named(plus,"快捷添加");
        plus.Click+=(s,e)=>{
            var menu=new ContextMenu();var project=w.Projects.Find(Chat.ProjectId);
            var file=new MenuItem {Header="添加文件…"};file.Click+=(a,b)=>AttachFiles(null);menu.Items.Add(file);
            if(project!=null){var attach=new MenuItem {Header="添加工程文件…"};attach.Click+=(a,b)=>AttachFiles(project);menu.Items.Add(attach);}
            var plugins=w.Extensions.Where(x=>x.Kind=="plugin"&&x.Enabled).ToList();
            if(plugins.Count>0){var commands=new MenuItem {Header="运行插件"};foreach(var plugin in plugins){var ext=plugin;var item=new MenuItem {Header=ext.Name};item.Click+=(a,b)=>{composer.Text=Extensions.Apply(ext,composer.Text);composer.Focus();composer.CaretIndex=composer.Text.Length;};commands.Items.Add(item);}menu.Items.Add(commands);}
            var manage=new MenuItem {Header="管理工作区…"};manage.Click+=(a,b)=>Navigate("online-projects");menu.Items.Add(manage);
            plus.ContextMenu=menu;menu.PlacementTarget=plus;menu.IsOpen=true;
        };actions.Children.Add(plus);

        model.MinWidth=0;model.MaxWidth=Double.PositiveInfinity;model.Padding=new Thickness(6,4,6,4);model.FontSize=12;model.ToolTip=(Local?"本地模型 · ":"切换 API 预设 · ")+Convert.ToString(model.Content);
        var template=new DataTemplate();var text=new FrameworkElementFactory(typeof(TextBlock));text.SetBinding(TextBlock.TextProperty,new Binding("."));text.SetValue(TextBlock.TextTrimmingProperty,TextTrimming.CharacterEllipsis);var modelLayout=new FrameworkElementFactory(typeof(DockPanel));var chevron=new FrameworkElementFactory(typeof(System.Windows.Shapes.Path));
        chevron.SetValue(System.Windows.Shapes.Path.DataProperty,Geometry.Parse("M0,0 L3,3 L6,0"));chevron.SetValue(System.Windows.Shapes.Path.StrokeProperty,Ink(TextMutedHex()));chevron.SetValue(System.Windows.Shapes.Path.StrokeThicknessProperty,1.2);
        chevron.SetValue(FrameworkElement.WidthProperty,7.0);chevron.SetValue(FrameworkElement.HeightProperty,4.0);chevron.SetValue(FrameworkElement.MarginProperty,new Thickness(5,0,0,0));chevron.SetValue(FrameworkElement.VerticalAlignmentProperty,VerticalAlignment.Center);chevron.SetValue(DockPanel.DockProperty,Dock.Right);
        modelLayout.AppendChild(chevron);modelLayout.AppendChild(text);template.VisualTree=modelLayout;model.ContentTemplate=template;
        model.HorizontalContentAlignment=HorizontalAlignment.Stretch;Grid.SetColumn(model,1);actions.Children.Add(model);
        var projectControls=new StackPanel();AddProjectComposerControls(projectControls,box);
        var picker=projectControls.Children.OfType<ComboBox>().Single();projectControls.Children.Remove(picker);
        picker.MinWidth=0;picker.MaxWidth=Double.PositiveInfinity;picker.FontSize=12;
        picker.DisplayMemberPath="";picker.ItemTemplate=CompactSelectionTemplate("Name",false);TextSearch.SetTextPath(picker,"Name");
        picker.ToolTip=w.Projects.Find(Chat.ProjectId)==null?"选择当前对话工作区":w.Projects.Find(Chat.ProjectId).Name;
        Grid.SetColumn(picker,2);actions.Children.Add(picker);

        var toolControls=new StackPanel();AddToolControls(toolControls);
        if(toolControls.Children.Count>0) {
            var permission=(ComboBox)toolControls.Children[0];toolControls.Children.Remove(permission);
            permission.ItemTemplate=CompactSelectionTemplate(".",true);
            permission.ToolTip="工具权限 · "+(ToolsEnabled(Chat)?"工具已启用":"工具已暂停");
            Grid.SetColumn(permission,3);actions.Children.Add(permission);
        } else actions.ColumnDefinitions[3].Width=new GridLength(0);
        send.MinWidth=60;send.Padding=new Thickness(10,6,10,6);
    }

    DataTemplate CompactSelectionTemplate(string path,bool shield) {
        var template=new DataTemplate();var row=new FrameworkElementFactory(typeof(DockPanel));
        if(shield) {
            var icon=new FrameworkElementFactory(typeof(System.Windows.Shapes.Path));
            icon.SetValue(System.Windows.Shapes.Path.DataProperty,Geometry.Parse("M1,1 L6,0 L11,1 V6 Q11,10 6,13 Q1,10 1,6 Z"));
            icon.SetValue(System.Windows.Shapes.Path.StrokeProperty,Ink(TextSecondaryHex()));icon.SetValue(System.Windows.Shapes.Path.StrokeThicknessProperty,1.1);
            icon.SetValue(System.Windows.Shapes.Path.StretchProperty,Stretch.Uniform);icon.SetValue(FrameworkElement.WidthProperty,10.0);icon.SetValue(FrameworkElement.HeightProperty,12.0);icon.SetValue(FrameworkElement.MarginProperty,new Thickness(0,0,4,0));
            icon.SetValue(FrameworkElement.VerticalAlignmentProperty,VerticalAlignment.Center);row.AppendChild(icon);
        }
        var text=new FrameworkElementFactory(typeof(TextBlock));text.SetBinding(TextBlock.TextProperty,new Binding(path));text.SetValue(TextBlock.TextTrimmingProperty,TextTrimming.CharacterEllipsis);row.AppendChild(text);
        template.VisualTree=row;return template;
    }

    void OpenComposerMenu(Button button) {
        var menu=new ContextMenu();var chat=Chat;
        bool available=w.Projects.Find(chat.ProjectId)!=null||w.McpServers.Any(c=>c.Enabled)||ContextManager.HasOnDemandSkills(w,chat)||ComfyAvailable();
        bool modelSupportsTools=!ModelCapabilities.Unsupported(ProjectTemplates.TemplatePreset(w,chat)??w.PresetForCapabilities(),"tools");
        var tools=new MenuItem {Header=modelSupportsTools?"启用工具":"当前预设不支持工具",IsCheckable=true,
            IsChecked=modelSupportsTools&&ToolsEnabled(chat),IsEnabled=available&&modelSupportsTools};
        tools.Click+=(s,e)=>{chat.Options["disable_tools"]=!tools.IsChecked;Changed(true);Render();};menu.Items.Add(tools);
        if(w.Projects.Find(chat.ProjectId)!=null) {
            object disabled;var agents=new MenuItem {Header="注入 AGENTS.md",IsCheckable=true,IsChecked=!chat.Options.TryGetValue("disable_project_agents",out disabled)||!Convert.ToBoolean(disabled)};
            agents.Click+=(s,e)=>{chat.Options["disable_project_agents"]=!agents.IsChecked;Changed(true);UpdateMeter();};menu.Items.Add(agents);
        }
        object autoValue;var auto=new MenuItem {Header="自动压缩历史",IsCheckable=true,IsChecked=chat.Options.TryGetValue("auto_compaction",out autoValue)&&Object.Equals(autoValue,true)};
        auto.Click+=(s,e)=>{chat.Options["auto_compaction"]=auto.IsChecked;Changed(true);};menu.Items.Add(auto);
        var compact=new MenuItem {Header="立即压缩历史",IsEnabled=chat.Turns.Count>4&&pendingChat==null&&!compactingContext};compact.Click+=(s,e)=>CompactCurrentChat();menu.Items.Add(compact);
        var inspect=new MenuItem {Header="检查本轮上下文",IsEnabled=pendingChat==null};inspect.Click+=(s,e)=>OpenContextReview();menu.Items.Add(inspect);
        menu.Items.Add(new Separator());var export=new MenuItem {Header="导出对话（Markdown / JSONL）"};export.Click+=(s,e)=>ExportChat();menu.Items.Add(export);
        var exportBundle=new MenuItem{Header="导出会话包",IsEnabled=!IsRunning(chat)};exportBundle.Click+=(s,e)=>ExportConversationBundle();menu.Items.Add(exportBundle);
        var library=new MenuItem{Header="归档与回收站"};library.Click+=(s,e)=>OpenConversationLibrary();menu.Items.Add(library);
        var templates=new MenuItem{Header="项目模板"};templates.Click+=(s,e)=>ChooseProjectTemplates();menu.Items.Add(templates);
        if(ProjectTemplates.HasSkillSelection(chat)) {
            var skills=new MenuItem{Header="使用工作区已启用的全部 Skill"};
            skills.Click+=(s,e)=>{ProjectTemplates.ClearSkillSelection(chat);Changed(true);UpdateMeter();};menu.Items.Add(skills);
        }
        button.ContextMenu=menu;menu.PlacementTarget=button;menu.IsOpen=true;
    }

    async void CompactCurrentChat() {
        if(compactingContext||pendingChat!=null)return;
        if(Chat.Turns.Count<=4){Notice("历史较短，暂时无需压缩。");return;}
        var workspace=w;var chat=Chat;compactingContext=true;
        try {
            var snapshot=Engine.RequestSnapshot(workspace,chat);
            using(var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(2))) {
                var summary=await ContextManager.CompactAsync(snapshot,snapshot.Current(),Engine.Transport(snapshot),timeout.Token);
                if(DiskPersistence)ContextManager.Save(workspace,chat,summary);else chat.Compaction=summary;
            }
            if(w==workspace&&Chat==chat){UpdateMeter();Notice("已压缩早期上下文，原始历史已保留。");}
        }catch(Exception error){if(w==workspace&&Chat==chat)Notice(error.Message);}finally{compactingContext=false;}
    }

    void AddWorkspaceHero(StackPanel hero) {
        var project=w.Projects.Find(Chat.ProjectId);if(project==null)return;
        var prompts=new WrapPanel {HorizontalAlignment=HorizontalAlignment.Center};
        foreach(var prompt in new[]{"梳理项目结构","检查潜在问题","解释核心流程"}) {
            string value=prompt;var button=ChipBtn(value,()=>{composer.Text=value;composer.Focus();composer.CaretIndex=composer.Text.Length;});button.Margin=new Thickness(3);prompts.Children.Add(button);
        }
        hero.Children.Add(prompts);
    }
}
}
