using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace L1nyux {
public sealed partial class MainWindow {
    const string FolderGeometry="M1,4 H6 L8,6 H15 V14 H1 Z M1,4 V2 H6 L8,4 H15 V6";
    const string MoreGeometry="M 2,7 H4 V9 H2 Z M 7,7 H9 V9 H7 Z M 12,7 H14 V9 H12 Z";
    readonly Dictionary<string,bool> expandedWorkspaces=new Dictionary<string,bool>();
    readonly HashSet<string> allWorkspaceSessions=new HashSet<string>();
    string lastWorkspaceChat;
    string workspaceFilter="all";
    bool recentWorkspaceSort=true,explicitWorkspaceSort,searchOpen,sidebarCollapsed;
    double savedRailWidth=264;
    string WorkspaceKey(string id) {return w.Mode+":"+(id??"ungrouped");}

    void ToggleSidebar() {
        var column=root.ColumnDefinitions[0];sidebarCollapsed=!sidebarCollapsed;
        if(sidebarCollapsed) {savedRailWidth=column.ActualWidth;column.MinWidth=0;column.MaxWidth=0;column.Width=new GridLength(0);}
        else {column.MaxWidth=360;column.MinWidth=220;column.Width=new GridLength(Math.Max(220,Math.Min(360,savedRailWidth)));}
        Find<FrameworkElement>("NavigationRail").Visibility=sidebarCollapsed?Visibility.Collapsed:Visibility.Visible;
        Find<FrameworkElement>("RailSplitter").Visibility=sidebarCollapsed?Visibility.Collapsed:Visibility.Visible;
        UpdateCompactChrome();
    }
    void UpdateCompactChrome() {
        double width=body.ActualWidth>0?body.ActualWidth:ActualWidth-264;
        bool compact=width<650;
        Find<Button>("LocalButton").Content=compact?"本地":"本地模式";
        Find<Button>("OnlineButton").Content=compact?"联网":"联网模式";
        Find<Button>("GeminiButton").Content=compact?"Gemini":"Gemini 网页";
        foreach(var button in Find<StackPanel>("HeaderActions").Children.OfType<Button>()) {
            button.Padding=new Thickness(compact?5:9,4,compact?5:9,4);button.FontSize=compact?12:13;button.MinHeight=28;
        }
        Find<FrameworkElement>("HeaderActionsDivider").Visibility=compact?Visibility.Collapsed:Find<StackPanel>("HeaderActions").Visibility;
        var breadcrumb=Find<Button>("ProjectBreadcrumb");breadcrumb.MaxWidth=compact?85:160;
        breadcrumb.Visibility=width>=470&&page=="chat"&&w.Projects.Find(Chat.ProjectId)!=null?Visibility.Visible:Visibility.Collapsed;
    }
    void OpenWorkspaceSearch() {
        if(sidebarCollapsed)ToggleSidebar();searchOpen=true;
        Find<FrameworkElement>("SearchContainer").Visibility=Visibility.Visible;
        Find<TextBox>("HistorySearch").Focus();
    }
    void ToggleWorkspaceSearch() {
        if(!searchOpen||Find<TextBox>("HistorySearch").Text.Length>0){OpenWorkspaceSearch();return;}
        searchOpen=false;Find<FrameworkElement>("SearchContainer").Visibility=Visibility.Collapsed;
        Find<Button>("WorkspaceSearchButton").Focus();
    }
    void OpenWorkspaceFilter() {
        var menu=new ContextMenu();
        string[] labels={"全部会话","仅置顶","仅运行中"};string[] keys={"all","pinned","running"};
        for(int i=0;i<labels.Length;i++) {
            string key=keys[i];var item=new MenuItem {Header=labels[i],IsCheckable=true,IsChecked=workspaceFilter==key};
            item.Click+=(s,e)=>{workspaceFilter=key;Sidebar();};menu.Items.Add(item);
        }
        menu.Items.Add(new Separator());
        foreach(bool recent in new[]{true,false}) {
            bool value=recent;var item=new MenuItem {Header=recent?"最近活跃":"默认顺序",IsCheckable=true,IsChecked=recentWorkspaceSort==recent};
            item.Click+=(s,e)=>{recentWorkspaceSort=value;explicitWorkspaceSort=true;Sidebar();};menu.Items.Add(item);
        }
        menu.Items.Add(new Separator());var manage=new MenuItem {Header="项目管理…"};manage.Click+=(s,e)=>Navigate("online-projects");menu.Items.Add(manage);
        var button=Find<Button>("WorkspaceFilterButton");button.ContextMenu=menu;menu.PlacementTarget=button;menu.IsOpen=true;
    }
    void QuickAddProject(bool forGemini) {
        var folder=ChooseFolder("","选择工作区文件夹");if(folder==null)return;
        try {
            var book=forGemini?GeminiProjects:w.Projects;
            var project=book.Add(Path.GetFileName(folder.TrimEnd('\\','/')),folder);
            book.Selected=project.Id;
            if(!forGemini)expandedWorkspaces[WorkspaceKey(project.Id)]=true;
            RememberProjects(forGemini);Render();
        } catch(Exception error){MessageBox.Show(this,error.Message,Title);}
    }
    void NewProjectChat(Project project) {
        if(dirty&&!TrySave())return;
        w.Projects.Selected=project==null?null:project.Id;w.NewChat();
        expandedWorkspaces[WorkspaceKey(Chat.ProjectId)]=true;Changed();TrySave();Navigate("chat");
    }
    void AddMoveTarget(MenuItem menu,Chat chat,Project project) {
        string id=project==null?null:project.Id;
        var item=new MenuItem {Header=project==null?"常规对话":project.Name,IsCheckable=true,IsChecked=chat.ProjectId==id};
        item.Click+=(s,e)=>{
            if(chat.ProjectId==id){item.IsChecked=true;return;}
            chat.ChangeProject(id);
            if(chat==Chat)w.Projects.Selected=chat.ProjectId;
            expandedWorkspaces[WorkspaceKey(chat.ProjectId)]=true;Changed();TrySave();Render();
        };menu.Items.Add(item);
    }
    static DateTime ChatActivity(Chat chat) {
        DateTime value;
        if(DateTime.TryParse(chat.UpdatedAtUtc,CultureInfo.InvariantCulture,DateTimeStyles.RoundtripKind,out value))return value.ToUniversalTime();
        if(chat.Index!=null)return DateTime.MinValue;
        var last=chat.Turns.LastOrDefault();
        if(last!=null&&DateTime.TryParse(last.TimestampUtc,CultureInfo.InvariantCulture,DateTimeStyles.RoundtripKind,out value))return value.ToUniversalTime();
        return DateTime.MinValue;
    }
    static string RelativeChatTime(Chat chat) {
        var date=ChatActivity(chat);if(date==DateTime.MinValue)return "刚刚";
        var elapsed=DateTime.UtcNow-date;
        if(elapsed.TotalMinutes<1)return "刚刚";
        if(elapsed.TotalHours<1)return ((int)elapsed.TotalMinutes)+"分钟";
        if(elapsed.TotalDays<1)return ((int)elapsed.TotalHours)+"小时";
        return ((int)elapsed.TotalDays)+"天";
    }
    ToolTip ProjectDetails(Project project,bool forGemini) {
        var stack=new StackPanel {MaxWidth=320};
        var name=Label(project.Name,14,"#F4F4F5");name.FontWeight=FontWeights.SemiBold;stack.Children.Add(name);
        var path=Label(project.Path,12,"#B2B7BD");path.FontFamily=MonoFont;path.Margin=new Thickness(0,6,0,6);stack.Children.Add(path);
        DateTime date;string detail=null;
        if(DateTime.TryParse(project.CreatedAtUtc,CultureInfo.InvariantCulture,DateTimeStyles.RoundtripKind,out date))detail="创建于 "+date.ToLocalTime().ToString("yyyy年M月d日 HH:mm");
        else try {if(Directory.Exists(project.Path))detail="创建于 "+Directory.GetCreationTime(project.Path).ToString("yyyy年M月d日 HH:mm");}catch(Exception){}
        if(!forGemini)detail=(detail==null?"":detail+" · ")+w.Chats.Count(c=>c.ProjectId==project.Id)+" 个会话";
        stack.Children.Add(Label(detail??"Gemini 工程",11.5,"#99A3AD"));
        var tooltip=new ToolTip {Content=stack,Placement=PlacementMode.Right,HorizontalOffset=10,Background=Ink("#202224"),Foreground=Ink("#F4F4F5"),BorderBrush=Ink("#3B3E42"),BorderThickness=new Thickness(1),Padding=new Thickness(14),HasDropShadow=true};
        var template=new ControlTemplate(typeof(ToolTip));var border=new FrameworkElementFactory(typeof(Border));
        border.SetValue(Border.CornerRadiusProperty,new CornerRadius(10));border.SetValue(Border.BackgroundProperty,Ink("#202224"));border.SetValue(Border.BorderBrushProperty,Ink("#3B3E42"));border.SetValue(Border.BorderThicknessProperty,new Thickness(1));border.SetValue(Border.PaddingProperty,new Thickness(14));border.AppendChild(new FrameworkElementFactory(typeof(ContentPresenter)));template.VisualTree=border;tooltip.Template=template;
        tooltip.Loaded+=(s,e)=>tooltip.BeginAnimation(OpacityProperty,new DoubleAnimation(.85,1,new Duration(TimeSpan.FromMilliseconds(140))));
        return tooltip;
    }
    ContextMenu ProjectMenu(Project project) {
        var menu=new ContextMenu();
        var create=new MenuItem {Header="在此项目新建对话"};create.Click+=(s,e)=>NewProjectChat(project);menu.Items.Add(create);
        var rename=new MenuItem {Header="重命名项目"};rename.Click+=(s,e)=>ShowProjectRename(project);menu.Items.Add(rename);
        var open=new MenuItem {Header="在资源管理器中打开"};open.Click+=(s,e)=>{try {System.Diagnostics.Process.Start("explorer.exe","\""+project.Path+"\"");}catch(Exception error){MessageBox.Show(this,error.Message,Title);}};menu.Items.Add(open);
        var manage=new MenuItem {Header="管理项目…"};manage.Click+=(s,e)=>Navigate("online-projects");menu.Items.Add(manage);
        menu.Items.Add(new Separator());var remove=new MenuItem {Header="移除项目"};remove.Click+=(s,e)=>{
            w.Projects.Items.Remove(project);if(w.Projects.Selected==project.Id)w.Projects.Selected=null;
            foreach(var chat in w.Chats.Where(c=>c.ProjectId==project.Id))chat.ChangeProject(null);
            RememberProjects(false);Render();
        };menu.Items.Add(remove);return menu;
    }
    void ShowProjectRename(Project project) {
        Navigate("online-projects");
        Dispatcher.BeginInvoke(new Action(()=>{body.UpdateLayout();var editor=FindProjectEditor(body,project.Name);if(editor!=null){editor.BringIntoView();editor.Focus();editor.SelectAll();}}),DispatcherPriority.Input);
    }
    static TextBox FindProjectEditor(DependencyObject node,string name) {
        var box=node as TextBox;if(box!=null&&box.Text==name)return box;
        for(int i=0;i<VisualTreeHelper.GetChildrenCount(node);i++){var found=FindProjectEditor(VisualTreeHelper.GetChild(node,i),name);if(found!=null)return found;}return null;
    }
    void UpdateProjectBreadcrumb() {
        var button=Find<Button>("ProjectBreadcrumb");var project=page=="chat"?w.Projects.Find(Chat.ProjectId):null;
        button.Visibility=project==null?Visibility.Collapsed:Visibility.Visible;
        if(project==null)return;
        var row=new DockPanel();var icon=VectorIcon(FolderGeometry,AccentTextHex(),13);icon.Margin=new Thickness(0,0,5,0);DockPanel.SetDock(icon,Dock.Left);row.Children.Add(icon);
        var slash=new TextBlock {Text=" /",FontSize=12,Foreground=Ink(TextMutedHex())};
        DockPanel.SetDock(slash,Dock.Right);row.Children.Add(slash);
        row.Children.Add(new TextBlock {Text=project.Name,TextTrimming=TextTrimming.CharacterEllipsis,FontSize=12,Foreground=Ink(TextSecondaryHex())});button.Content=row;
        button.ToolTip=ProjectDetails(project,false);button.ContextMenu=ProjectMenu(project);
        button.Click-=OpenBreadcrumbMenu;button.Click+=OpenBreadcrumbMenu;
    }
    void OpenBreadcrumbMenu(object sender,RoutedEventArgs e){var button=(Button)sender;button.ContextMenu.PlacementTarget=button;button.ContextMenu.IsOpen=true;}

    void RenderWorkspaceTree(StackPanel history,string query) {
        string active=WorkspaceKey(Chat.ProjectId)+":"+Chat.Id;
        if(lastWorkspaceChat!=active){expandedWorkspaces[WorkspaceKey(Chat.ProjectId)]=true;lastWorkspaceChat=active;}
        if(query.Length>0&&searchHits.Count==0&&!w.Projects.Items.Any(p=>p.Name.IndexOf(query,StringComparison.OrdinalIgnoreCase)>=0)) {
            var state=Label(historySearch==null?"没有匹配的会话":"正在搜索…",12,"#B9C3CE");
            state.Margin=new Thickness(9,6,0,6);history.Children.Add(state);return;
        }
        IEnumerable<Chat> matches=w.Chats.Where(c=>c.Visible&&(query.Length==0||searchHits.ContainsKey(c.Id))&&(workspaceFilter=="all"||workspaceFilter=="pinned"&&c.Pinned||workspaceFilter=="running"&&IsRunning(c)));
        if(w.Projects.Items.Count==0) {
            var ordered=matches.OrderByDescending(c=>c.Pinned);
            if(explicitWorkspaceSort&&recentWorkspaceSort)ordered=ordered.ThenByDescending(ChatActivity);
            foreach(var chat in ordered)history.Children.Add(HistoryRow(chat,query));
        } else {
            var projects=w.Projects.Items.AsEnumerable();
            if(recentWorkspaceSort)projects=projects.OrderByDescending(p=>w.Chats.Where(c=>c.ProjectId==p.Id).Select(ChatActivity).DefaultIfEmpty(DateTime.MinValue).Max());
            foreach(var project in projects) {
                var chats=matches.Where(c=>c.ProjectId==project.Id).ToList();
                if(chats.Count==0&&(workspaceFilter!="all"||query.Length>0&&project.Name.IndexOf(query,StringComparison.OrdinalIgnoreCase)<0))continue;
                RenderWorkspaceGroup(history,project,chats,query);
            }
            var general=matches.Where(c=>w.Projects.Find(c.ProjectId)==null).ToList();
            if(general.Count>0)RenderWorkspaceGroup(history,null,general,query);
        }
        if(history.Children.Count==0)history.Children.Add(Label(query.Length>0?"没有匹配的会话":"暂无符合筛选条件的会话",12,"#99A3AD"));
    }
    void RenderWorkspaceGroup(StackPanel history,Project project,List<Chat> chats,string query) {
        string id=project==null?null:project.Id;string key=WorkspaceKey(id);bool expanded;
        expandedWorkspaces.TryGetValue(key,out expanded);if(query.Length>0)expanded=true;
        bool open=expanded;
        var group=new StackPanel {Margin=new Thickness(0,2,0,6)};history.Children.Add(group);
        var row=new Grid();group.Children.Add(row);
        var content=new DockPanel {Margin=new Thickness(0,0,4,0)};
        var icon=new Grid {Width=16,Height=16,Margin=new Thickness(0,0,8,0)};DockPanel.SetDock(icon,Dock.Left);content.Children.Add(icon);
        string color=open||Chat.ProjectId==id?RailAccentHex():"#A4ADB7";
        var folder=VectorIcon(FolderGeometry,color,15);icon.Children.Add(folder);
        var arrow=VectorIcon(open?"M2,5 L8,11 L14,5":"M5,2 L11,8 L5,14",color,12);arrow.Visibility=Visibility.Hidden;icon.Children.Add(arrow);
        content.Children.Add(new TextBlock {Text=project==null?"常规对话":project.Name,TextTrimming=TextTrimming.CharacterEllipsis,FontSize=13,Foreground=Ink("#D6DADF"),VerticalAlignment=VerticalAlignment.Center});
        var button=new Button {Style=StyleRes("RailButton"),Content=content,HorizontalContentAlignment=HorizontalAlignment.Stretch,Padding=new Thickness(8,7,8,7),BorderThickness=new Thickness(0)};
        Named(button,"工作区 · "+(project==null?"常规对话":project.Name));button.Tag=project;
        button.Click+=(s,e)=>{expandedWorkspaces[key]=!open;Sidebar();};row.Children.Add(button);
        var actions=new StackPanel {Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right,Opacity=0,IsHitTestVisible=false};row.Children.Add(actions);
        if(project!=null) {
            button.ToolTip=ProjectDetails(project,false);ToolTipService.SetInitialShowDelay(button,350);
            var menu=ProjectMenu(project);button.ContextMenu=menu;
            var more=new Button {Style=StyleRes("RailButton"),Content=VectorIcon(MoreGeometry,"#B8C1CB",14),Width=24,Height=24,MinHeight=24,Padding=new Thickness(4),VerticalAlignment=VerticalAlignment.Center,ToolTip="项目操作"};
            more.Click+=(s,e)=>{menu.PlacementTarget=more;menu.IsOpen=true;};actions.Children.Add(more);
        }
        var create=new Button {Style=StyleRes("RailButton"),Content=VectorIcon("M8,1 A7,7 0 1,0 8,15 A7,7 0 1,0 8,1 M4,8 H12 M8,4 V12","#B8C1CB",14),Width=24,Height=24,MinHeight=24,Padding=new Thickness(4),VerticalAlignment=VerticalAlignment.Center,ToolTip="在此项目新建对话"};
        create.Click+=(s,e)=>NewProjectChat(project);actions.Children.Add(create);
        Action hover=()=>{
            bool show=row.IsMouseOver||row.IsKeyboardFocusWithin;
            button.Background=Ink(show?"#242628":"Transparent");actions.Opacity=show?1:0;actions.IsHitTestVisible=show;
            content.Margin=new Thickness(0,0,show?52:4,0);
            folder.Visibility=show?Visibility.Hidden:Visibility.Visible;arrow.Visibility=show?Visibility.Visible:Visibility.Hidden;
        };
        row.MouseEnter+=(s,e)=>hover();row.MouseLeave+=(s,e)=>hover();row.IsKeyboardFocusWithinChanged+=(s,e)=>hover();
        if(!open)return;
        var ordered=chats.OrderByDescending(c=>c.Pinned);if(recentWorkspaceSort)ordered=ordered.ThenByDescending(ChatActivity);
        var all=ordered.ToList();bool showAll=allWorkspaceSessions.Contains(key)||query.Length>0;
        var mandatory=all.Where(c=>c.Id==w.Active||IsRunning(c)||c.Pinned).ToList();
        var visible=showAll?all:mandatory.Concat(all).Distinct().Take(Math.Max(5,mandatory.Count)).ToList();
        foreach(var chat in visible) {var session=HistoryRow(chat,query);session.Margin=new Thickness(16,1,0,1);group.Children.Add(session);}
        if(all.Count>visible.Count||allWorkspaceSessions.Contains(key)) {
            var more=new Button {Style=StyleRes("RailButton"),Content=showAll?"收起会话":"展开其余 "+(all.Count-visible.Count)+" 个会话",Foreground=Ink("#A2ABB5"),FontSize=11.5,Padding=new Thickness(9,5,6,5),Margin=new Thickness(32,0,0,0),MinHeight=26};
            more.Click+=(s,e)=>{if(!allWorkspaceSessions.Remove(key))allWorkspaceSessions.Add(key);Sidebar();};group.Children.Add(more);
        }
    }
    Border HistoryRow(Chat c,string query) {
        string railAccent=RailAccentHex();
        bool isActive=c.Id==w.Active && page=="chat";
        var row=new Grid();
        var normal=Ink(isActive?"#282C2F":IsRunning(c)?"#202528":"Transparent");
        var card=new Border {Child=row,Background=normal,CornerRadius=new CornerRadius(8),Margin=new Thickness(0,1,0,1)};
        row.ColumnDefinitions.Add(new ColumnDefinition {Width=new GridLength(1,GridUnitType.Star)});
        row.ColumnDefinitions.Add(new ColumnDefinition {Width=GridLength.Auto});

        var titleLabel=new TextBlock {
            Text=c.Title(),TextTrimming=TextTrimming.CharacterEllipsis,
            Foreground=Ink(isActive||IsRunning(c)?"#F3F6F9":"#B9C3CE"),
            FontWeight=isActive||IsRunning(c)?FontWeights.SemiBold:FontWeights.Normal,
            FontSize=13,VerticalAlignment=VerticalAlignment.Center
        };
        if(isActive) activeHistoryLabel=titleLabel;

        var itemPanel=new DockPanel {VerticalAlignment=VerticalAlignment.Center};
        var state=new Grid {Width=18,Margin=new Thickness(0,0,5,0)};
        DockPanel.SetDock(state,Dock.Left);itemPanel.Children.Add(state);
        if(IsRunning(c)) {
            var ring=VectorIcon("M8,1 A7,7 0 1,1 1,8",railAccent,12);
            ring.RenderTransformOrigin=new Point(.5,.5);var rotation=new RotateTransform();ring.RenderTransform=rotation;
            ring.Loaded+=(s,e)=>rotation.BeginAnimation(RotateTransform.AngleProperty,new DoubleAnimation(0,360,new Duration(TimeSpan.FromSeconds(1.2))){RepeatBehavior=RepeatBehavior.Forever});
            ring.Unloaded+=(s,e)=>rotation.BeginAnimation(RotateTransform.AngleProperty,null);
            state.Children.Add(ring);
        }
        if(c.Pinned&&!IsRunning(c)) {
            var pin=VectorIcon("M 5,2 H11 M 6,2 V7 L3,10 H13 L10,7 V2 M 8,10 V15",isActive?railAccent:"#A9B6C4",12);
            pin.Margin=new Thickness(0,0,6,0);pin.ToolTip="已置顶";
            state.Children.Add(pin);
        }
        SearchHit hit=null;
        if(query.Length>0&&searchHits.TryGetValue(c.Id,out hit)) {
            var text=new StackPanel();text.Children.Add(titleLabel);
            var snippet=Label(hit.Excerpt,11,"#B9C3CE");snippet.TextWrapping=TextWrapping.NoWrap;snippet.TextTrimming=TextTrimming.CharacterEllipsis;
            snippet.Margin=new Thickness(0,2,0,0);text.Children.Add(snippet);itemPanel.Children.Add(text);
        } else itemPanel.Children.Add(titleLabel);

        var b=new Button {
            Style=StyleRes("HistoryMainButton"),
            Content=itemPanel,
            ToolTip=hit==null?c.Title():c.Title()+"\n"+hit.Excerpt,
            Padding=new Thickness(10,7,8,7),
            MinHeight=32,
            HorizontalContentAlignment=HorizontalAlignment.Stretch,
            Background=Brushes.Transparent,
            BorderBrush=Brushes.Transparent
        };
        if(query.Length>0)titleLabel.Foreground=Ink(railAccent);
        var target=c;
        b.Tag=target;
        b.Click+=(s,e)=>NavigateHistory(target,hit);
        if(renamingChat==target) {
            var editor=new TextBox {Text=renameDraft??"",MaxLength=80,FontSize=13,MinWidth=0,Padding=new Thickness(5,5,5,5),
                Background=Ink("#171D24"),Foreground=Ink("#F3F6F9"),BorderBrush=Ink("#4B5D72"),
                ToolTip="Enter 保存，Esc 取消；留空恢复自动命名"};
            Named(editor,"对话名称");
            editor.TextChanged+=(s,e)=>{if(renamingChat==target)renameDraft=editor.Text;};
            editor.PreviewKeyDown+=(s,e)=>{
                if(e.Key==Key.Enter || e.Key==Key.Escape) {e.Handled=true;FinishChatRename(target,e.Key==Key.Enter);}
            };
            row.Children.Add(editor);
            var confirm=new Button {Style=StyleRes("RailButton"),Content=VectorIcon("M 3,8 L6,11 L13,4","#34D399",14),
                ToolTip="保存名称",Padding=new Thickness(6,4,6,4),MinHeight=32,Margin=new Thickness(2,0,0,0)};
            Named(confirm,"保存对话名称");confirm.Click+=(s,e)=>FinishChatRename(target,true);
            Grid.SetColumn(confirm,1);row.Children.Add(confirm);
            if(focusRename) {
                focusRename=false;
                Dispatcher.BeginInvoke(new Action(()=>{if(renamingChat==target && editor.IsLoaded) {editor.Focus();editor.SelectAll();}}),DispatcherPriority.Input);
            }
        } else {
            row.Children.Add(b);
            var menu=new ContextMenu();
            var pinItem=new MenuItem {Header=target.Pinned?"取消置顶":"置顶"};
            pinItem.Click+=(s,e)=>ToggleChatPin(target);menu.Items.Add(pinItem);
            var renameItem=new MenuItem {Header="重命名"};
            renameItem.Click+=(s,e)=>BeginChatRename(target);menu.Items.Add(renameItem);
            var move=new MenuItem {Header="移动到项目"};
            AddMoveTarget(move,target,null);
            foreach(var project in w.Projects.Items)AddMoveTarget(move,target,project);
            menu.Items.Add(move);
            menu.Items.Add(new Separator());
            var archive=new MenuItem{Header="归档对话",IsEnabled=!IsRunning(target)};
            archive.Click+=(s,e)=>SetChatLocation(target,true,null);menu.Items.Add(archive);
            var deleteItem=new MenuItem {Header="移至回收站",IsEnabled=!IsRunning(target)};
            deleteItem.Click+=(s,e)=>DeleteChat(target);menu.Items.Add(deleteItem);
            b.ContextMenu=menu;
            var more=new Button {Style=StyleRes("RailButton"),Content=VectorIcon(MoreGeometry,"#A9B6C4",14),
                ToolTip="对话操作",Padding=new Thickness(6,4,6,4),MinHeight=32,Margin=new Thickness(2,0,0,0),Tag=target};
            Named(more,"对话操作 · "+target.Title());
            more.Click+=(s,e)=>{menu.PlacementTarget=more;menu.IsOpen=true;};
            var trailing=new Grid {Width=44};
            var time=new TextBlock {Text=RelativeChatTime(c),FontSize=10.5,Foreground=Ink("#99A3AD"),VerticalAlignment=VerticalAlignment.Center,HorizontalAlignment=HorizontalAlignment.Right,Margin=new Thickness(0,0,3,0)};
            trailing.Children.Add(time);more.Opacity=0;more.IsHitTestVisible=false;trailing.Children.Add(more);
            Action refresh=()=>{
                bool show=card.IsMouseOver||card.IsKeyboardFocusWithin||menu.IsOpen;
                more.Opacity=show?1:0;more.IsHitTestVisible=show;time.Visibility=show?Visibility.Hidden:Visibility.Visible;
                card.Background=show&&!isActive&&!IsRunning(c)?Ink("#242628"):normal;
            };
            card.MouseEnter+=(s,e)=>refresh();card.MouseLeave+=(s,e)=>refresh();card.IsKeyboardFocusWithinChanged+=(s,e)=>refresh();
            menu.Opened+=(s,e)=>refresh();menu.Closed+=(s,e)=>refresh();
            Grid.SetColumn(trailing,1);row.Children.Add(trailing);
        }

        return card;
    }
}
}
