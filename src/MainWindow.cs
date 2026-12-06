using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace L1nyux {
public static class Program {
    [STAThread] public static void Main(string[] args) {
        bool smoke=args.Length>0 && args[0]=="--verify-startup";
        bool first;
        string mutex=@"Local\L1nyux.Harness.Desktop.v1"+(smoke?".Verification":"");
        using(var guard=new Mutex(true,mutex,out first)) {
            if(!first && smoke) { Environment.ExitCode=1; return; }
            if(!first) { MessageBox.Show("Spectra 已在运行。","Spectra"); return; }
            try {
                if(smoke) {
                    if(args.Length!=2)throw new ArgumentException("Supply an empty directory for startup verification.");
                    string data=LocalRuntime.ValidateLocalPath(args[1]);
                    if(Directory.EnumerateFileSystemEntries(data).Any())throw new ArgumentException("The startup verification directory must be empty.");
                    Store.RootOverride=data;
                }
                try {ServicePointManager.SecurityProtocol=SecurityProtocolType.Tls12 | (SecurityProtocolType)12288;}
                catch(NotSupportedException) {ServicePointManager.SecurityProtocol=SecurityProtocolType.Tls12;}
                catch(ArgumentException) {ServicePointManager.SecurityProtocol=SecurityProtocolType.Tls12;}
                var app=new Application();
                var window=new MainWindow(Store.Load,Store.Save,Store.StartupMode(),Store.RememberMode,Store.DarkTheme(),Store.RememberTheme);
                bool rendered=false;
                if(smoke)window.ContentRendered+=(s,e)=>{
                    rendered=true;
                    window.Dispatcher.BeginInvoke(new Action(window.Close),DispatcherPriority.ApplicationIdle);
                };
                int code=app.Run(window);
                if(smoke)Environment.ExitCode=rendered?code:1;
            } catch(Exception e) {
                if(smoke) { Console.Error.WriteLine(e); Environment.ExitCode=1; }
                else MessageBox.Show(e.Message,"Spectra",MessageBoxButton.OK,MessageBoxImage.Error);
            }
        }
    }
}
public sealed partial class MainWindow : Window {
    static readonly FontFamily MonoFont=new FontFamily("Cascadia Code, Consolas, Microsoft YaHei UI");
    static readonly string[] ModeButtons={"LocalButton","OnlineButton","GeminiButton"};
    const int FullModeTransitionMs=240, FocusModeTransitionMs=130;
    readonly Func<Space,Workspace> load;
    readonly Action<Workspace> save;
    readonly Action<Space> remember;
    readonly Action<bool> rememberTheme;
    readonly Grid root,body;
    Workspace w;
    readonly Dictionary<Space,Workspace> workspaces=new Dictionary<Space,Workspace>();
    readonly HashSet<Workspace> unsavedRunResults=new HashSet<Workspace>();
    readonly RunCoordinator runs=new RunCoordinator();
    ChatRun pendingChat {get{var run=runs.Find(w.Mode,Chat.Id);return run!=null&&!run.Comparison?run:null;}}
    bool IsRunning(Chat chat){return runs.Find(w.Mode,chat.Id)!=null;}
    Chat renamingChat;
    string renameDraft;
    bool focusRename;
    bool ViewingPending {get{return pendingChat!=null && pendingChat.Workspace==w && pendingChat.Chat==Chat && page=="chat";}}
    string SendShortcut {get{return w.SendWithShiftEnter?"Shift+Enter":"Enter";}}
    Chat Chat { get {return w.Current();} }
    bool Local { get {return w.Mode==Space.Local;} }
    bool ModelReady { get {return !String.IsNullOrWhiteSpace(Local?ProjectTemplates.LocalPath(w,Chat):ProjectTemplates.ModelName(w,Chat));} }
    CancellationTokenSource operation;
    DispatcherTimer autosave;
    DispatcherTimer streamRefresh;
    readonly DispatcherTimer meterDelay=new DispatcherTimer {Interval=TimeSpan.FromMilliseconds(250)};
    int renderVersion;
    TextBox composer;
    StackPanel liveMarkdown;
    MarkdownView.StreamView streamingReply;
    FrameworkElement liveCard,liveUserBubble;
    string displayedAnswer;
    TextBox liveReasoning;
    Expander liveReasoningSection;
    TextBlock meter,status,activeHistoryLabel,contextVialPct;
    Border contextBarFill,horizonAura,semanticEdgeAura;
    Button send;
    ScrollViewer scroll;
    StackPanel feed;
    string page="chat",lastRenderedPage="chat";
    int lastRenderedMode=-1;
    bool dirty,draftDirtyOnly,closing,darkMode;
    AppearanceSettings appearance;
    bool DiskPersistence {get{return save==(Action<Workspace>)Store.Save;}}

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd,int attr,ref int attrValue,int attrSize);

    public MainWindow(Func<Space,Workspace> loader,Action<Workspace> saver,Space initial=Space.Local,Action<Space> rememberMode=null,bool initialDark=false,Action<bool> rememberThemeAction=null) {
        load=loader; save=saver; remember=rememberMode; rememberTheme=rememberThemeAction; darkMode=initialDark; w=load(initial);
        workspaces[initial]=w;
        appearance=AppearanceSettings.Load();
        VisualEffects.CurrentOptics=appearance.EffectiveOptics();
        UiChrome.ActiveAppearance=appearance;
        Title="Spectra · 光谱工作台"; Width=1140; Height=750; MinWidth=795; MinHeight=555;
        WindowStartupLocation=WindowStartupLocation.CenterScreen;
        UiChrome.ApplyAppIcon(this);
        using(var stream=Assembly.GetExecutingAssembly().GetManifestResourceStream("Theme.xaml")) root=(Grid)XamlReader.Load(stream);
        Content=root; body=Find<Grid>("Body");
        horizonAura=Find<Border>("HorizonAura");
        semanticEdgeAura=Find<Border>("SemanticEdgeAura");
        Find<Grid>("ModeTabs").SizeChanged+=(s,e)=>PositionModeIndicator(0);
        geminiMonitor.Tick+=CheckGeminiRuntime;
        body.SizeChanged+=(s,e)=>UpdateCompactChrome();
        SourceInitialized+=(s,e)=>ApplyNativeTitleBar(darkMode);
        Find<Button>("LocalButton").Click+=(s,e)=>Switch(Space.Local);
        Find<Button>("OnlineButton").Click+=(s,e)=>Switch(Space.Online);
        Find<Button>("GeminiButton").Click+=(s,e)=>OpenGeminiMode();
        Find<Button>("SettingsButton").Click+=(s,e)=>Navigate("settings");
        Find<Button>("ExtensionsButton").Click+=(s,e)=>Navigate("extensions");
        Find<Button>("ThemeButton").Click+=(s,e)=>ToggleTheme();
        var appearanceBtn=Find<Button>("AppearanceButton");
        if(appearanceBtn!=null)appearanceBtn.Click+=(s,e)=>OpenAppearanceWindow();
        Find<Button>("NewButton").Click+=(s,e)=>NewChat();
        PreviewKeyDown+=(s,e)=>{
            if(Keyboard.Modifiers==(ModifierKeys.Control|ModifierKeys.Shift)&&e.Key==Key.T&&operation==null){e.Handled=true;CycleThemePreset();return;}
            if(Keyboard.Modifiers==ModifierKeys.Alt&&(e.Key==Key.Up||e.Key==Key.Down)&&page=="chat"){e.Handled=true;JumpToAdjacentBubble(e.Key==Key.Up?-1:1);return;}
            if(Keyboard.Modifiers!=ModifierKeys.Control)return;
            if(e.Key==Key.N&&operation==null){e.Handled=true;NewChat();}
            if(e.Key==Key.K&&operation==null){e.Handled=true;OpenCommandPalette();}
        };
        var search=Find<TextBox>("HistorySearch");
        search.TextChanged+=(s,e)=>Sidebar();
        search.PreviewKeyDown+=(s,e)=>{
            if(e.Key!=Key.Escape)return;
            e.Handled=true;
            if(search.Text.Length>0)search.Clear();else ToggleWorkspaceSearch();
        };
        Find<Button>("ClearHistorySearch").Click+=(s,e)=>{search.Clear();search.Focus();};
        Find<Button>("SidebarToggle").Click+=(s,e)=>ToggleSidebar();
        Find<Button>("WorkspaceSearchButton").Click+=(s,e)=>ToggleWorkspaceSearch();
        Find<Button>("WorkspaceFilterButton").Click+=(s,e)=>OpenWorkspaceFilter();
        Find<Button>("WorkspaceAddButton").Click+=(s,e)=>QuickAddProject(false);
        SizeChanged+=(s,e)=>UpdateCompactChrome();
        meterDelay.Tick+=(s,e)=>{meterDelay.Stop();UpdateMeter();};
        autosave=new DispatcherTimer {Interval=TimeSpan.FromMilliseconds(800)};
        autosave.Tick+=(s,e)=>{ autosave.Stop(); if(dirty) {if(draftDirtyOnly)TrySaveDraft();else TrySave();} };
        streamRefresh=new DispatcherTimer {Interval=TimeSpan.FromMilliseconds(100)};
        streamRefresh.Tick+=(s,e)=>{streamRefresh.Stop();RefreshLiveMarkdown();};
        Closing+=(s,e)=>{
            if(runs.HasActiveRuns&&IsVisible&&MessageBox.Show(this,"当前仍有正在进行的模型生成，关闭窗口将中止这些任务。确定关闭吗？",Title,MessageBoxButton.YesNo,MessageBoxImage.Warning)!=MessageBoxResult.Yes) {e.Cancel=true; return;}
            if(dirty && !TrySave()) {e.Cancel=true; return;}
            foreach(var workspace in unsavedRunResults.ToArray()) {
                try {save(workspace);unsavedRunResults.Remove(workspace);}
                catch(Exception error){Notice("无法保存生成结果。"+error.Message);e.Cancel=true;return;}
            }
            closing=true;meterDelay.Stop();CancelWorkspaceSearch();CancelUsageLoad();
            autosave.Stop();
            streamRefresh.Stop();
            if(operation!=null) operation.Cancel();
            runs.StopAll();
            foreach(Space mode in Enum.GetValues(typeof(Space)))McpClientPool.Reconcile(mode,new McpServerConfig[0]);
            StopGemini();
            LocalRuntime.Close();
        };
        ApplyTheme(darkMode);
        Render();
    }

    T Find<T>(string name) where T:FrameworkElement {return (T)root.FindName(name);}
    Style StyleRes(string key) {return (Style)root.FindResource(key);}
    static Brush Ink(string hex) {return UiChrome.Ink(hex);}
    string T(string light,string dark) {return darkMode?dark:light;}

    void ApplyNativeTitleBar(bool dark) {
        UiChrome.ApplyNativeTitleBar(this,dark);
    }

    void ToggleTheme() {
        if(operation!=null)return;
        darkMode=!darkMode;
        if(rememberTheme!=null)rememberTheme(darkMode);
        ApplyTheme(darkMode);
        Render();
    }

    void ApplyTheme(bool dark) {
        if(appearance==null)appearance=new AppearanceSettings();
        UiChrome.ActiveAppearance=appearance;
        VisualEffects.CurrentOptics=appearance.EffectiveOptics();
        UiChrome.PopulatePalette(root.Resources,dark,AccentHex(),appearance);
        Background=(Brush)root.Resources["AppBg"];
        Find<TextBlock>("ThemeButtonText").Text=dark?"浅色模式":"深色模式";
        Find<System.Windows.Shapes.Path>("ThemeIcon").Data=Geometry.Parse(dark
            ? "M8,4.2 A3.8,3.8 0 1,0 8,11.8 A3.8,3.8 0 1,0 8,4.2 M8,0.8 V2.4 M8,13.6 V15.2 M0.8,8 H2.4 M13.6,8 H15.2 M2.9,2.9 L4.1,4.1 M11.9,11.9 L13.1,13.1 M13.1,2.9 L11.9,4.1 M4.1,11.9 L2.9,13.1"
            : "M12.5,9.8 A5.5,5.5 0 1,1 6.2,1.5 A4.5,4.5 0 0,0 12.5,9.8 Z");
        ApplyNativeTitleBar(dark);
        UpdateAuraState();
    }

    void UpdateAuraState(int accentTransitionMs=0) {
        bool streaming=runs.HasActiveRuns;
        VisualEffects.UpdateHorizonAura(horizonAura,AccentTextHex(),darkMode,streaming,accentTransitionMs);
        if(semanticEdgeAura!=null) {
            if(streaming)VisualEffects.SetSemanticEdgeAura(semanticEdgeAura,"streaming",AccentTextHex());
            else if(semanticEdgeAura.Visibility==Visibility.Visible && !runs.HasActiveRuns)
                VisualEffects.SetSemanticEdgeAura(semanticEdgeAura,"idle",AccentTextHex());
        }
    }

    void ApplyAppearanceChoice(bool nextDark,string presetKey,string opticsKey) {
        if(operation!=null)return;
        darkMode=nextDark;
        if(nextDark)appearance.DarkPreset=presetKey;
        else appearance.LightPreset=presetKey;
        if(!String.IsNullOrEmpty(opticsKey))appearance.Optics=opticsKey;
        if(rememberTheme!=null)rememberTheme(darkMode);
        AppearanceSettings.Save(appearance);
        ApplyTheme(darkMode);
        Render();
    }

    void CycleThemePreset() {
        string next;
        if(darkMode) {
            next=appearance.EffectiveDarkPreset()=="obsidian"?"warm":"obsidian";
            ApplyAppearanceChoice(true,next,null);
            Notice("已切换深色光学主题："+(next=="warm"?"暖炭玄岩":"深空黑曜"));
        } else {
            next=appearance.EffectiveLightPreset()=="crystal"?"alabaster":"crystal";
            ApplyAppearanceChoice(false,next,null);
            Notice("已切换浅色光学主题："+(next=="alabaster"?"暖白画册":"白昼冷晶"));
        }
    }

    void CycleOpticsLevel() {
        string current=appearance.Optics??"full";
        string next=String.Equals(current,"full",StringComparison.OrdinalIgnoreCase)?"focus"
            :String.Equals(current,"focus",StringComparison.OrdinalIgnoreCase)?"quiet":"full";
        ApplyAppearanceChoice(darkMode,darkMode?appearance.EffectiveDarkPreset():appearance.EffectiveLightPreset(),next);
        Notice("光效档位："+(next=="full"?"完整光效":next=="focus"?"专注编码":"静默省电"));
    }

    void JumpToAdjacentBubble(int direction) {
        if(feed==null || scroll==null || feed.Children.Count==0)return;
        double currentTop=scroll.VerticalOffset;
        double best=-1;
        foreach(UIElement child in feed.Children) {
            var fe=child as FrameworkElement;
            if(fe==null)continue;
            Point pt=fe.TranslatePoint(new Point(0,0),feed);
            if(direction<0 && pt.Y<currentTop-16) best=pt.Y;
            else if(direction>0 && pt.Y>currentTop+16) { best=pt.Y; break; }
        }
        if(best>=0) scroll.ScrollToVerticalOffset(Math.Max(0,best-12));
        else if(direction<0) scroll.ScrollToTop();
        else scroll.ScrollToEnd();
    }

    void OpenAppearanceWindow() {
        var win=new Window {
            Title="外观与光学预设",Owner=this,Width=520,Height=420,MinWidth=400,MinHeight=320,
            WindowStartupLocation=WindowStartupLocation.CenterOwner,ResizeMode=ResizeMode.NoResize,ShowInTaskbar=false
        };
        UiChrome.ApplyWindowTheme(win,darkMode,AccentHex());
        var panel=new StackPanel { Margin=new Thickness(18) };
        BuildAppearanceControls(panel,()=>{win.Close();OpenAppearanceWindow();});
        win.Content=new ScrollViewer { Content=panel, VerticalScrollBarVisibility=ScrollBarVisibility.Auto };
        win.ShowDialog();
    }

    string AccentHex() {return GeminiPage?T("#B45309","#C26A1B"):Local?T("#1B5E44","#1E7A56"):T("#1D4ED8","#2563EB");}
    string AccentTextHex() {return GeminiPage?T("#B45309","#F59E0B"):Local?T("#1B5E44","#34D399"):T("#1D4ED8","#60A5FA");}
    string AccentTintHex() {return GeminiPage?T("#FBF2E6","#2A1F12"):Local?T("#E9F3EE","#162D24"):T("#EAF0FB","#17253B");}
    string AccentBorderHex() {return GeminiPage?T("#EED2AD","#5C3F1E"):Local?T("#C2DEC9","#275240"):T("#C3D5F5","#2A4369");}
    string RailAccentHex() {return GeminiPage?"#F59E0B":Local?"#34D399":"#60A5FA";}
    string TextHeadingHex() {return T("#18201B","#F1F5F9");}
    string TextPrimaryHex() {return T("#1D2420","#E8EEF4");}
    string TextSecondaryHex() {return T("#56635B","#9AA8B6");}
    string TextMutedHex() {return T("#728077","#959EA7");}
    string ErrorHex() {return T("#9B2C1D","#F87171");}
    string SuccessHex() {return T("#17523B","#34D399");}
    string WarnHex() {return T("#8A4B08","#FBBF24");}
    string DividerHex() {return T("#EAEFEA","#2C3034");}

    TextBlock Label(string text,double size=14,string color=null) {
        return new TextBlock {Text=text,FontSize=size,Foreground=Ink(color??T("#25302A","#D8E1EA")),TextWrapping=TextWrapping.Wrap};
    }

    static System.Windows.Shapes.Path VectorIcon(string data,string colorHex,double size=15) {
        return new System.Windows.Shapes.Path {
            Width=size,Height=size,Stretch=Stretch.Uniform,
            Data=Geometry.Parse(data),Stroke=Ink(colorHex),StrokeThickness=1.6,
            StrokeStartLineCap=PenLineCap.Round,StrokeEndLineCap=PenLineCap.Round,StrokeLineJoin=PenLineJoin.Round,
            VerticalAlignment=VerticalAlignment.Center
        };
    }

    Button Btn(string text,Action action,bool primary=false) {
        var b=new Button {Content=text};
        if(primary) {
            string accent=AccentHex();
            b.Style=StyleRes("PrimaryButton");
            b.Background=Ink(accent);
            b.Foreground=Ink("#FFFFFF");
            b.BorderBrush=Ink(accent);
            VisualEffects.AttachTactilePress(b);
        }
        b.Click+=(s,e)=>action();
        return b;
    }

    Button GhostBtn(string text,Action action) {
        var b=new Button {Content=text,Style=StyleRes("GhostButton")};
        b.Click+=(s,e)=>action();
        return b;
    }

    Button ChipBtn(string text,Action action) {
        var b=new Button {Content=text,Style=StyleRes("ChipButton")};
        b.Click+=(s,e)=>action();
        return b;
    }

    Border Card(UIElement child,int padH=20,int padV=16) {
        var surface=root.Resources["SurfaceBg"] as Brush ?? Ink(T("#FFFFFF","#1A1D20"));
        var border=root.Resources["BorderSubtle"] as Brush ?? Ink(T("#E2E6E1","#2C3034"));
        var card=new Border {
            Background=surface,
            BorderBrush=border,
            BorderThickness=new Thickness(1),
            CornerRadius=new CornerRadius(12),
            Padding=new Thickness(padH,padV,padH,padV),
            Margin=new Thickness(0,0,0,12),
            Child=child
        };
        VisualEffects.AttachPrismRim(card,()=>VisualEffects.ParseColor(AccentTextHex(),Colors.Gray),()=>root.Resources["BorderSubtle"] as Brush ?? border);
        return card;
    }

    Border Banner(string text,string kind) {
        string bg=kind=="error"?T("#FDF2F0","#2B1618"):kind=="warn"?T("#FEF6E7","#2C2111"):kind=="success"?T("#EAF4EE","#142A21"):T("#EEF3FB","#162338");
        string border=kind=="error"?T("#F1C5BE","#692B2B"):kind=="warn"?T("#F3D49B","#6A4A1B"):kind=="success"?T("#BFE0CD","#265742"):T("#C5D7F2","#2A4670");
        string fg=kind=="error"?ErrorHex():kind=="warn"?WarnHex():kind=="success"?SuccessHex():T("#1E429F","#60A5FA");
        var row=new DockPanel();
        var dot=new Ellipse {Width=7,Height=7,Fill=Ink(fg),VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(0,0,9,0)};
        DockPanel.SetDock(dot,Dock.Left);row.Children.Add(dot);
        row.Children.Add(Label(text,13,fg));
        return new Border {
            Background=Ink(bg),BorderBrush=Ink(border),BorderThickness=new Thickness(1),
            CornerRadius=new CornerRadius(9),Padding=new Thickness(12,9,12,9),Child=row
        };
    }

    static void Gap(Panel p,int size) {p.Children.Add(new Border {Height=size});}
    static void Add(Grid grid,UIElement item,int row) {Grid.SetRow(item,row);grid.Children.Add(item);}
    static void Row(Grid g,bool stretch=false) {g.RowDefinitions.Add(new RowDefinition {Height=stretch ? new GridLength(1,GridUnitType.Star) : GridLength.Auto});}
    static void Named(FrameworkElement el,string name) {System.Windows.Automation.AutomationProperties.SetName(el,name);}

    bool TrySave() {
        try { w.SyncPresets();save(w);unsavedRunResults.Remove(w);dirty=false;draftDirtyOnly=false;return true; }
        catch(Exception e) {MessageBox.Show(this,"无法保存当前工作区。\n"+e.Message,Title,MessageBoxButton.OK,MessageBoxImage.Error);return false;}
    }
    bool TrySaveDraft() {
        if(!DiskPersistence)return TrySave();
        try {Store.SaveChatDraft(w,Chat);dirty=false;draftDirtyOnly=false;return true;}
        catch(Exception e) {Notice("无法保存当前草稿。"+e.Message);return false;}
    }
    void Changed(bool draftOnly=false) {
        draftDirtyOnly=dirty?draftDirtyOnly && draftOnly:draftOnly;
        dirty=true;autosave.Stop();autosave.Start();RefreshWorkspaceSearch();
    }

    void Switch(Space mode) {
        if(operation!=null || (mode==w.Mode && !GeminiPage) || (dirty && !TrySave()))return;
        try {
            Workspace next;
            if(!workspaces.TryGetValue(mode,out next))workspaces[mode]=next=load(mode);
            if(remember!=null)remember(mode);
            if(Local && !runs.HasLocalRuns)LocalRuntime.Close();
            if(GeminiPage)StopGemini();
            w=next;if(unsavedRunResults.Contains(w))Changed();page="chat";Render();
        }
        catch(Exception e) {MessageBox.Show(this,e.Message,Title);}
    }

    void Navigate(string target) {if(operation==null) {page=target;Render();}}

    void NewChat() {
        if(operation!=null || GeminiPage)return;
        if(dirty && !TrySave())return;
        if(Chat.TurnCount!=0 || Chat.HasInput() || Chat.Retries.Count>0 || !String.IsNullOrWhiteSpace(Chat.CustomTitle) || Chat.Pinned || (pendingChat!=null && pendingChat.Chat==Chat)) {w.NewChat();dirty=true;TrySave();}
        Navigate("chat");
    }

    void DeleteChat(Chat target){SetChatLocation(target,target.Archived,DateTime.UtcNow.ToString("o"));}

    void ToggleChatPin(Chat target) {
        if(!w.Chats.Contains(target))return;
        bool previous=target.Pinned;
        target.Pinned=!previous;dirty=true;
        if(!TrySave()) {target.Pinned=previous;return;}
        Sidebar();
    }

    void BeginChatRename(Chat target) {
        if(!w.Chats.Contains(target))return;
        renamingChat=target;renameDraft=target.CustomTitle??target.Title();focusRename=true;
        Sidebar();
    }

    void FinishChatRename(Chat target,bool saveName) {
        if(renamingChat!=target || !w.Chats.Contains(target))return;
        if(saveName) {
            string previous=target.CustomTitle;
            try {target.Rename(renameDraft);}
            catch(ArgumentException e) {if(status!=null)Notice(e.Message);return;}
            dirty=true;
            if(!TrySave()) {target.CustomTitle=previous;return;}
        }
        renamingChat=null;renameDraft=null;
        Sidebar();
        if(page=="chat")Find<TextBlock>("PageTitle").Text=Chat.Title();
        if(composer!=null)composer.Focus();
    }

    void Busy(bool busy) {
        foreach(var name in new[]{"LocalButton","OnlineButton","GeminiButton","SettingsButton","ExtensionsButton","ThemeButton","History","NewButton","GeminiSidebar","WorkspaceSearchButton","WorkspaceFilterButton","WorkspaceAddButton","ProjectBreadcrumb"})
            Find<FrameworkElement>(name).IsEnabled=!busy;
    }

    void UpdateModeChrome(int duration,bool reposition) {
        for(int i=0;i<ModeButtons.Length;i++) {
            var button=Find<Button>(ModeButtons[i]);
            bool selected=i==lastRenderedMode;
            button.Foreground=Ink(selected?AccentTextHex():T("#4E5B53","#9AA8B6"));
            System.Windows.Automation.AutomationProperties.SetItemStatus(button,selected?"当前模式":"");
        }
        var indicator=Find<Border>("ModeIndicator");
        indicator.Background=VisualEffects.TransitionBrush(indicator.Background,AccentTintHex(),duration);
        indicator.BorderBrush=VisualEffects.TransitionBrush(indicator.BorderBrush,AccentBorderHex(),duration);
        var brand=Find<Border>("BrandTile");
        int brandDuration=VisualEffects.CurrentOptics==OpticsLevel.Full?duration:0;
        brand.Background=VisualEffects.TransitionBrush(brand.Background,AccentHex(),brandDuration);
        if(reposition)PositionModeIndicator(duration);
    }

    void PositionModeIndicator(int duration) {
        double cellWidth=Find<Grid>("ModeTabs").ActualWidth/ModeButtons.Length;
        if(cellWidth<=2)return;
        var indicator=Find<Border>("ModeIndicator");
        var slide=(TranslateTransform)indicator.RenderTransform;
        double target=cellWidth*lastRenderedMode;
        double from=slide.X;
        bool animate=duration>0 && indicator.Visibility==Visibility.Visible && from!=target;
        indicator.Width=cellWidth-2;
        indicator.Visibility=Visibility.Visible;
        slide.X=target;
        slide.BeginAnimation(TranslateTransform.XProperty,animate?VisualEffects.EaseOut(from,target,duration):null);
    }

    void Sidebar() {
        var history=Find<StackPanel>("History");history.Children.Clear();activeHistoryLabel=null;
        bool geminiPage=GeminiPage;
        string accent=AccentHex();
        string accentText=AccentTextHex();
        string railAccent=RailAccentHex();
        UiChrome.PopulateModePalette(root.Resources,darkMode,accent);

        var headerActions=Find<StackPanel>("HeaderActions");
        var headerDivider=Find<Border>("HeaderActionsDivider");
        headerActions.Children.Clear();
        if(!geminiPage && page=="chat") {
            var projBtn=GhostBtn("项目管理",()=>Navigate("online-projects"));
            projBtn.Margin=new Thickness(0,0,6,0);
            var auditBtn=GhostBtn("审计",()=>OpenAudit(AuditLog.PathFor(w.Mode)));
            headerActions.Children.Add(projBtn);
            headerActions.Children.Add(auditBtn);
        }
        var tasks=GhostBtn("任务",OpenTaskCenter);Named(tasks,"任务中心");tasks.ToolTip="任务中心";
        var diagnostics=GhostBtn("诊断",OpenConnectionDiagnostics);Named(diagnostics,"连接诊断");diagnostics.ToolTip="连接诊断";
        headerActions.Children.Add(tasks);headerActions.Children.Add(diagnostics);headerActions.Visibility=Visibility.Visible;headerDivider.Visibility=Visibility.Visible;

        Find<TextBlock>("ModeSubLabel").Text=geminiPage?"Gemini MCP 桥接":Local?"本地离线推理":"HTTPS API 联网";

        var badge=Find<Border>("ModeBadge");
        badge.Background=Ink(AccentTintHex());
        badge.BorderBrush=Ink(AccentBorderHex());
        Find<Ellipse>("ModeBadgeDot").Fill=Ink(accentText);
        var badgeText=Find<TextBlock>("ModeBadgeText");
        badgeText.Foreground=Ink(accentText);
        badgeText.Text=geminiPage?"受控工程桥接":Local?"本机隔离":"独立密钥与项目";

        foreach(var name in new[]{"NewButton","WorkspaceToolbar","HistoryScroll","RailDivider","SettingsButton","ExtensionsButton"})
            Find<FrameworkElement>(name).Visibility=geminiPage?Visibility.Collapsed:Visibility.Visible;

        Find<FrameworkElement>("SearchContainer").Visibility=!geminiPage&&(searchOpen||Find<TextBox>("HistorySearch").Text.Length>0)?Visibility.Visible:Visibility.Collapsed;
        Find<FrameworkElement>("GeminiSidebarScroll").Visibility=geminiPage?Visibility.Visible:Visibility.Collapsed;
        var gside=Find<StackPanel>("GeminiSidebar");
        bool hasQuery=Find<TextBox>("HistorySearch").Text.Length>0;
        Find<TextBlock>("SearchHint").Visibility=geminiPage||hasQuery?Visibility.Collapsed:Visibility.Visible;
        Find<Button>("ClearHistorySearch").Visibility=hasQuery?Visibility.Visible:Visibility.Collapsed;
        gside.Visibility=geminiPage?Visibility.Visible:Visibility.Collapsed;
        gside.Children.Clear();

        if(geminiPage) {
            CancelWorkspaceSearch();
            RenderGeminiSidebar(gside,railAccent);
        } else {
            Find<TextBlock>("HistoryTitle").Text="工作区";
            int enabledExt=w.Extensions.Count(x=>x.Enabled);
            var extBadge=Find<Border>("ExtensionsBadge");
            extBadge.Visibility=enabledExt>0?Visibility.Visible:Visibility.Collapsed;
            Find<TextBlock>("ExtensionsBadgeText").Text=enabledExt.ToString();

            var query=Find<TextBox>("HistorySearch").Text.Trim();
            EnsureWorkspaceSearch(query);
            var filterButton=Find<Button>("WorkspaceFilterButton");
            bool filtered=workspaceFilter!="all";
            ((System.Windows.Shapes.Path)filterButton.Content).Stroke=Ink(filtered?railAccent:"#A8B3BF");
            filterButton.Background=filtered?Ink("#242628"):Brushes.Transparent;
            RenderWorkspaceTree(history,query);

            var setBtn=Find<Button>("SettingsButton");
            bool settingsOpen=page=="settings"||page=="storage";
            setBtn.Background=Ink(settingsOpen?"#282C2F":"Transparent");
            setBtn.BorderBrush=Ink(settingsOpen?"#363B40":"Transparent");

            var extBtn=Find<Button>("ExtensionsButton");
            extBtn.Background=Ink(page=="extensions"?"#282C2F":"Transparent");
            extBtn.BorderBrush=Ink(page=="extensions"?"#363B40":"Transparent");
        }

        UpdateProjectBreadcrumb();
        UpdateCompactChrome();
        Find<TextBlock>("PageTitle").Text=
            page.EndsWith("-projects",StringComparison.Ordinal)?"项目管理":
            page=="storage"||page=="gemini-storage"?"存储与缓存":
            geminiPage?"Gemini 网页桥接":
            page=="import"?(editingExtension==null?"导入扩展":"编辑扩展"):
            page=="chat"?Chat.Title():
            page=="settings"?(Local?"本地模型设置":"API 模型设置"):"插件与 Skill";
    }

    void RenderGeminiSidebar(StackPanel host,string railAccent) {
        bool running=gemini!=null && gemini.Running;
        var projects=GeminiProjects;
        var current=projects.Find(projects.Selected);

        var header=new DockPanel {Margin=new Thickness(4,2,0,8)};
        var add=new Button {Style=StyleRes("RailButton"),Content=VectorIcon("M1,12 V3 H6 L8,5 H15 V9 M9,12 H15 M12,9 V15","#B8C1CB",15),Width=26,MinHeight=26,Padding=new Thickness(5),ToolTip="新建工作区"};
        add.Click+=(s,e)=>QuickAddProject(true);DockPanel.SetDock(add,Dock.Right);header.Children.Add(add);
        var title=Label("工程列表",11.5,"#99A3AD");title.VerticalAlignment=VerticalAlignment.Center;header.Children.Add(title);host.Children.Add(header);
        foreach(var entry in projects.Items) {
            var project=entry;bool selected=current!=null&&current.Id==project.Id;
            var row=new DockPanel();var icon=VectorIcon(FolderGeometry,selected?railAccent:"#A4ADB7",15);icon.Margin=new Thickness(0,0,8,0);DockPanel.SetDock(icon,Dock.Left);row.Children.Add(icon);
            row.Children.Add(new TextBlock {Text=project.Name,TextTrimming=TextTrimming.CharacterEllipsis,FontSize=13,Foreground=Ink(selected?"#F1F5F8":"#B9C3CE")});
            var button=new Button {Style=StyleRes("RailButton"),Content=row,HorizontalContentAlignment=HorizontalAlignment.Stretch,Background=Ink(selected?"#282C2F":"Transparent"),ToolTip=ProjectDetails(project,true),Margin=new Thickness(0,1,0,1)};
            ToolTipService.SetInitialShowDelay(button,350);
            button.Click+=(s,e)=>SelectGeminiProject(project);host.Children.Add(button);
        }
        if(projects.Items.Count==0)host.Children.Add(Label("添加工程以开始桥接",12,"#99A3AD"));
        var statusRow=new DockPanel {Margin=new Thickness(8,16,0,12)};
        var statusDot=new Ellipse {Width=6,Height=6,Fill=Ink(running?"#34D399":"#99A3AD"),Margin=new Thickness(0,0,8,0),VerticalAlignment=VerticalAlignment.Center};
        DockPanel.SetDock(statusDot,Dock.Left);statusRow.Children.Add(statusDot);statusRow.Children.Add(Label(running?"MCP 服务运行中":"MCP 服务未启动",12,"#A6AFB9"));host.Children.Add(statusRow);

        var consoleBtn=new Button {
            Style=StyleRes("RailButton"),
            Content="桥接控制台",
            Background=Ink(page=="gemini"?"#282C2F":"Transparent"),
            BorderBrush=Ink(page=="gemini"?"#363B40":"Transparent"),
            Foreground=Ink(page=="gemini"?"#F3F6F9":"#B9C3CE"),
            Margin=new Thickness(0,0,0,3)
        };
        consoleBtn.Click+=(s,e)=>Navigate("gemini");
        host.Children.Add(consoleBtn);

        var projBtn=new Button {
            Style=StyleRes("RailButton"),
            Content="工程目录管理",
            Background=Ink(page=="gemini-projects"?"#282C2F":"Transparent"),
            BorderBrush=Ink(page=="gemini-projects"?"#363B40":"Transparent"),
            Foreground=Ink(page=="gemini-projects"?"#F3F6F9":"#B9C3CE")
        };
        projBtn.Click+=(s,e)=>Navigate("gemini-projects");
        host.Children.Add(projBtn);


    }

    void Render() {
        int version=++renderVersion;
        bool pageChanged=lastRenderedPage!=page;
        lastRenderedPage=page;
        int mode=GeminiPage?2:Local?0:1;
        int modeDirection=lastRenderedMode<0?0:Math.Sign(mode-lastRenderedMode);
        lastRenderedMode=mode;
        bool animate=IsVisible && VisualEffects.AllowsMotion;
        bool fullOptics=VisualEffects.CurrentOptics==OpticsLevel.Full;
        int modeDuration=modeDirection!=0 && animate?(fullOptics?FullModeTransitionMs:FocusModeTransitionMs):0;
        bool animatePage=animate && (pageChanged || modeDirection!=0);
        if(pageChanged || modeDirection!=0 || !animate) VisualEffects.ResetEntrance(body);
        meterDelay.Stop();
        CancelUsageLoad();
        updateGeminiRequests=null;
        body.Children.Clear();composer=null;streamingReply=null;liveMarkdown=null;liveCard=null;liveUserBubble=null;meter=null;contextVialPct=null;
        status=Find<TextBlock>("PageNotice");status.Text="";status.Visibility=Visibility.Collapsed;
        Sidebar();
        UpdateModeChrome(modeDuration,modeDirection!=0 || !animate);
        UpdateAuraState(fullOptics?modeDuration:0);
        if(page=="gemini")RenderGemini();
        else if(page=="online-projects" || page=="gemini-projects")RenderProjectManager(page=="gemini-projects");
        else if(page=="chat") {
            var target=Chat;
            if(target.Index!=null) {
                LoadVisibleChat(target,version,animatePage,modeDirection);return;
            }
            RenderChat();
        }
        else if(page=="settings")RenderSettings();
        else if(page=="storage"||page=="gemini-storage")RenderStorage();
        else if(page=="import")ImportExtension();
        else RenderExtensions();
        if(animatePage) AnimatePageEntrance(modeDirection);
    }

    void AnimatePageEntrance(int modeDirection) {
        if(!IsVisible || !VisualEffects.AllowsMotion)return;
        if(modeDirection==0) VisualEffects.AnimateEntrance(body,0,6,0,180);
        else if(VisualEffects.CurrentOptics==OpticsLevel.Full) VisualEffects.AnimateEntrance(body,modeDirection*14,0,0.28,FullModeTransitionMs);
        else VisualEffects.AnimateEntrance(body,0,0,0.55,FocusModeTransitionMs);
    }

    async void LoadVisibleChat(Chat target,int version,bool animatePage,int modeDirection) {
        Notice("正在读取对话…");
        string failure=null;
        try {await Task.Run(()=>Store.EnsureLoaded(target)).ConfigureAwait(false);}
        catch(Exception error){failure=error.Message;}
        await Dispatcher.InvokeAsync(()=>{
            if(closing||version!=renderVersion)return;
            if(failure!=null){Notice("无法读取对话。"+failure);return;}
            status.Visibility=Visibility.Collapsed;Sidebar();RenderChat();
            if(animatePage)AnimatePageEntrance(modeDirection);
        });
    }
    void RenderChat() {
        var g=new Grid {Margin=new Thickness(16,0,16,12),MaxWidth=820};
        Row(g,true);Row(g);Row(g);Row(g);
        body.Children.Add(g);

        feed=new StackPanel {Margin=new Thickness(2,18,10,12)};
        scroll=new ScrollViewer {Content=feed,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled};
        Add(g,scroll,0);

        if(Chat.Turns.Count==0 && Chat.Retries.Count==0 && !ViewingPending) {
            var heroProject=w.Projects.Find(Chat.ProjectId);
            var heroWrap=new StackPanel {
                VerticalAlignment=VerticalAlignment.Center,
                HorizontalAlignment=HorizontalAlignment.Stretch,
                Margin=new Thickness(4,4,4,8),
                MaxWidth=740
            };

            var heroHeader=new DockPanel { Margin=new Thickness(2,0,2,12) };
            if(!ModelReady) {
                var choose=Btn(Local?"选择 GGUF 模型":"配置 API",()=>Navigate("settings"),true);
                choose.Padding=new Thickness(14,6,14,6);
                choose.MinHeight=30;
                choose.VerticalAlignment=VerticalAlignment.Center;
                DockPanel.SetDock(choose,Dock.Right);
                heroHeader.Children.Add(choose);
            } else if(heroProject!=null) {
                var pathText=Label(heroProject.Path,11.5,TextSecondaryHex());
                pathText.TextWrapping=TextWrapping.NoWrap;
                pathText.TextTrimming=TextTrimming.CharacterEllipsis;
                pathText.FontFamily=MonoFont;
                var pathChip=new Border {
                    Child=pathText,MaxWidth=260,VerticalAlignment=VerticalAlignment.Center,
                    CornerRadius=new CornerRadius(10),Padding=new Thickness(9,3,9,3),
                    BorderThickness=new Thickness(1),ToolTip=heroProject.Path,Margin=new Thickness(8,0,0,0)
                };
                pathChip.SetResourceReference(Border.BackgroundProperty,"SurfaceSubtleBg");
                pathChip.SetResourceReference(Border.BorderBrushProperty,"BorderSubtle");
                DockPanel.SetDock(pathChip,Dock.Right);
                heroHeader.Children.Add(pathChip);
            }

            var titleRow=new DockPanel { VerticalAlignment=VerticalAlignment.Center };
            string heroGeom=heroProject!=null?FolderGeometry:"M 8,1.5 L 14,13.5 L 11,13.5 L 8,7 L 5,13.5 L 2,13.5 Z";
            var iconBadge=new Border {
                Width=32,Height=32,CornerRadius=new CornerRadius(9),
                Background=Ink(AccentTintHex()),BorderBrush=Ink(AccentBorderHex()),BorderThickness=new Thickness(1),
                Margin=new Thickness(0,0,10,0),VerticalAlignment=VerticalAlignment.Center,
                Child=VectorIcon(heroGeom,AccentTextHex(),16)
            };
            DockPanel.SetDock(iconBadge,Dock.Left);
            titleRow.Children.Add(iconBadge);

            var heading=Label(heroProject!=null?heroProject.Name:"接下来做什么？",heroProject==null?22:20,TextHeadingHex());
            heading.FontWeight=FontWeights.SemiBold;
            heading.TextWrapping=TextWrapping.NoWrap;
            heading.TextTrimming=TextTrimming.CharacterEllipsis;
            heading.VerticalAlignment=VerticalAlignment.Center;
            titleRow.Children.Add(heading);
            heroHeader.Children.Add(titleRow);
            heroWrap.Children.Add(heroHeader);

            heroWrap.Children.Add(BuildUsageDashboard());
            AddWorkspaceHero(heroWrap);

            if(heroProject==null) {
                int skillCount=w.Extensions.Count(x=>x.Kind=="skill" && x.Enabled);
                var modeNote=new List<string>();
                modeNote.Add(Local?"本机离线推理":"HTTPS API 联网");
                if(ModelReady)modeNote.Add("模型 · "+w.Profile.Model);
                if(skillCount>0)modeNote.Add("已启用 "+skillCount+" 项 Skill");
                if(w.Profile.Jailbreak && !String.IsNullOrEmpty(w.Profile.JailbreakProfile))modeNote.Add("越狱预设已启用");
                var hint=Label(String.Join(" · ",modeNote.ToArray()),11.5,TextMutedHex());
                hint.HorizontalAlignment=HorizontalAlignment.Center;
                hint.TextAlignment=TextAlignment.Center;
                hint.Margin=new Thickness(0,2,0,0);
                heroWrap.Children.Add(hint);
            }

            scroll.VerticalContentAlignment=VerticalAlignment.Center;
            feed.Children.Add(heroWrap);
        } else {
            string previousModel=null;
            int shown; if(!shownTurns.TryGetValue(Chat.Id,out shown))shown=40;
            int anchor=HistoryAnchor(Chat);
            bool anchored=anchor>=0&&anchor<Chat.Turns.Count;
            int hidden=anchored?Math.Max(0,anchor-17):Math.Max(0,Chat.Turns.Count-shown);
            if(anchored) {
                var latest=ChipBtn("返回最新消息",()=>{ReturnToLatestHistory();Render();});
                latest.HorizontalAlignment=HorizontalAlignment.Center;latest.Margin=new Thickness(0,0,0,14);feed.Children.Add(latest);
            } else if(hidden>0) {
                var earlier=ChipBtn("加载更早的 "+Math.Min(40,hidden)+" 轮",()=>{shownTurns[Chat.Id]=shown+40;Render();scroll.ScrollToTop();});
                earlier.HorizontalAlignment=HorizontalAlignment.Center;earlier.Margin=new Thickness(0,0,0,14);
                feed.Children.Add(earlier);
            }
            int index=hidden;
            foreach(var t in Chat.Turns.Skip(hidden).Take(anchored?40:shown)) {
                string label=t.Attachments==null || t.Attachments.Count==0?"你":"你 · "+String.Join("、",t.Attachments.Select(a=>a.RelativePath));
                var user=Bubble(label,t.User,false,t);
                var chosen=ReplyVersions.SelectedReply(Chat,t);
                var reply=Bubble(chosen.Model,chosen.Answer,true,chosen,previousModel==null || !String.Equals(previousModel,chosen.Model,StringComparison.OrdinalIgnoreCase),t);
                if(anchored&&index==anchor)FocusSearchHit(searchAnchor.IsReply?reply:user);
                previousModel=chosen.Model??"";
                index++;
            }
        }
        AddRetryCards(feed);
        if(ViewingPending) {
            var pendingTurn=new Turn {Attachments=pendingChat.Attachments};
            Bubble("你",pendingChat.Draft,false,pendingTurn);
            var original=Chat.Turns.LastOrDefault();var previous=original==null?null:ReplyVersions.SelectedReply(Chat,original);
            Bubble(pendingChat.Model,pendingChat.Queued?"排队等待本地引擎…":pendingChat.Answer,true,null,previous==null || !String.Equals(previous.Model,pendingChat.Model,StringComparison.OrdinalIgnoreCase));
            displayedAnswer=null;RefreshLiveMarkdown();
            liveReasoning.Text=pendingChat.Reasoning;
            liveReasoningSection.Visibility=String.IsNullOrEmpty(pendingChat.Reasoning)?Visibility.Collapsed:Visibility.Visible;
        }

        var noticeStack=new StackPanel();
        status=Label("",13,ErrorHex());status.Margin=new Thickness(4,4,4,8);status.Visibility=Visibility.Collapsed;
        noticeStack.Children.Add(status);
        AddInterruptedCheckpointBar(noticeStack);
        Add(g,noticeStack,1);

        var cardSurface=root.Resources["SurfaceBg"] as Brush ?? Ink(T("#FFFFFF","#1A1D20"));
        var cardRestBorder=root.Resources["BorderDefault"] as Brush ?? Ink(T("#CBD4CD","#3A4045"));
        var card=new Border {
            Background=cardSurface,BorderBrush=cardRestBorder,BorderThickness=new Thickness(1),
            CornerRadius=new CornerRadius(14),Padding=new Thickness(14,11,12,10)
        };
        VisualEffects.AttachPrismRim(card,()=>VisualEffects.ParseColor(AccentTextHex(),Colors.Gray),()=>root.Resources["BorderDefault"] as Brush ?? cardRestBorder);
        Add(g,card,2);

        var box=new StackPanel();card.Child=box;
        var inputGrid=new Grid();box.Children.Add(inputGrid);
        composer=new TextBox {
            Style=StyleRes("ComposerTextBox"),
            AcceptsReturn=true,TextWrapping=TextWrapping.Wrap,
            MinHeight=48,MaxHeight=180,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,
            FontSize=14.5,Padding=new Thickness(2,3,2,6),VerticalContentAlignment=VerticalAlignment.Top,
            Text=Chat.Draft??"",CaretBrush=Ink(AccentTextHex())
        };
        EnableAttachmentInput(composer,card);
        Named(composer,"消息");
        inputGrid.Children.Add(composer);

        var placeholder=Label(Local?"输入本地指令或对话内容…":"输入消息，"+SendShortcut+" 发送…",14.5,T("#7A867E","#6F7F8E"));
        placeholder.Margin=new Thickness(4,3,0,0);placeholder.IsHitTestVisible=false;
        inputGrid.Children.Add(placeholder);
        placeholder.Visibility=composer.Text.Length==0?Visibility.Visible:Visibility.Collapsed;

        card.IsKeyboardFocusWithinChanged+=(s,e)=>{
            card.BorderBrush=card.IsKeyboardFocusWithin?Ink(AccentTextHex()):(root.Resources["BorderDefault"] as Brush ?? cardRestBorder);
        };

        var toolbar=new DockPanel {Margin=new Thickness(0,6,0,0)};
        box.Children.Add(toolbar);

        send=Btn("发送",()=>{if(pendingChat!=null)pendingChat.RequestStop();else SendChat();},true);
        send.ToolTip=SendShortcut+" 发送";send.MinWidth=74;send.Padding=new Thickness(16,6,16,6);
        if(pendingChat!=null) {send.Content=pendingChat.Queued?"取消排队":"停止生成";send.Background=Ink("#C23B2B");send.BorderBrush=Ink("#C23B2B");}
        DockPanel.SetDock(send,Dock.Right);toolbar.Children.Add(send);

        var actions=new StackPanel {Orientation=Orientation.Horizontal,VerticalAlignment=VerticalAlignment.Center};
        toolbar.Children.Add(actions);

        Button model=null;
        model=ChipBtn(ModelReady ? ProjectTemplates.ModelName(w,Chat) : "选择模型",()=>{
            if(Local) {
                if(String.Equals(ProjectTemplates.LocalPath(w,Chat),w.Profile.ModelPath,StringComparison.OrdinalIgnoreCase)){Navigate("settings");return;}
                var localMenu=new ContextMenu();
                var useDefault=new MenuItem{Header="使用默认本地模型"};useDefault.Click+=(s,e)=>{ProjectTemplates.ClearModel(Chat);Changed(true);Render();};localMenu.Items.Add(useDefault);
                var config=new MenuItem{Header="本地模型设置…"};config.Click+=(s,e)=>Navigate("settings");localMenu.Items.Add(config);
                model.ContextMenu=localMenu;localMenu.PlacementTarget=model;localMenu.IsOpen=true;return;
            }
            var menu=new ContextMenu();
            w.SyncPresets();
            var selectedPreset=ProjectTemplates.TemplatePreset(w,Chat)??w.ActivePreset();
            foreach(var entry in w.Presets) {
                string id=entry.Id;
                var item=new MenuItem {Header=entry.Name+" · "+entry.Model,IsCheckable=true,IsChecked=selectedPreset!=null&&id==selectedPreset.Id,
                    ToolTip=ModelCapabilities.Description(Space.Online,entry)};
                item.Click+=(s,e)=>{if(PickPresetForChat(id))Render();};
                menu.Items.Add(item);
            }
            menu.Items.Add(new Separator());
            var settings=new MenuItem {Header="管理 API 预设…"};settings.Click+=(s,e)=>Navigate("settings");menu.Items.Add(settings);
            model.ContextMenu=menu;menu.PlacementTarget=model;menu.IsOpen=true;
        });
        model.MaxWidth=210;model.Margin=new Thickness(0,2,6,2);
        model.ToolTip=ModelCapabilities.Description(w.Mode,ProjectTemplates.TemplatePreset(w,Chat)??w.ActivePreset());
        actions.Children.Add(model);

        AddComposerActions(actions,box,toolbar,model);

        // Context vial & inline optical capacity gauge
        var meterPanel=new DockPanel {Margin=new Thickness(4,9,4,0),VerticalAlignment=VerticalAlignment.Center};
        Border barFill;
        TextBlock vialPct;
        var vialCapsule=VisualEffects.BuildContextVial(out barFill,out vialPct,darkMode,AccentTextHex());
        vialCapsule.ToolTip="点击查看本轮上下文与 token 构成拆解";
        vialCapsule.MouseLeftButtonUp+=(s,e)=>OpenContextReview();
        contextBarFill=barFill;
        contextVialPct=vialPct;
        DockPanel.SetDock(vialCapsule,Dock.Left);
        meterPanel.Children.Add(vialCapsule);

        meter=Label("",11,T("#59665E","#8897A6"));meter.FontFamily=MonoFont;meter.VerticalAlignment=VerticalAlignment.Center;meter.TextWrapping=TextWrapping.NoWrap;meter.TextTrimming=TextTrimming.CharacterEllipsis;
        contextWarning=GhostBtn("上下文偏高 · 压缩",()=>CompactCurrentChat());contextWarning.FontSize=11;contextWarning.Padding=new Thickness(3,0,3,0);contextWarning.MinHeight=20;
        contextWarning.Foreground=Ink(WarnHex());contextWarning.Visibility=Visibility.Collapsed;
        DockPanel.SetDock(contextWarning,Dock.Right);meterPanel.Children.Add(contextWarning);
        var shortcut=Label(SendShortcut+" 发送",11,TextMutedHex());shortcut.VerticalAlignment=VerticalAlignment.Center;shortcut.Margin=new Thickness(6,0,0,0);
        DockPanel.SetDock(shortcut,Dock.Right);meterPanel.Children.Add(shortcut);
        var contextCheck=GhostBtn("",OpenContextReview);contextCheck.Content=meter;contextCheck.MinWidth=0;contextCheck.MinHeight=20;
        contextCheck.Padding=new Thickness(3,0,3,0);contextCheck.HorizontalContentAlignment=HorizontalAlignment.Left;
        Named(contextCheck,"检查本轮上下文");meterPanel.Children.Add(contextCheck);
        Add(g,meterPanel,3);

        composer.TextChanged+=(s,e)=>{
            Chat.Draft=composer.Text;Changed(true);
            placeholder.Visibility=composer.Text.Length==0?Visibility.Visible:Visibility.Collapsed;
            string t=Chat.Title();
            Find<TextBlock>("PageTitle").Text=t;
            if(activeHistoryLabel!=null) activeHistoryLabel.Text=t;
            UpdateSendAvailability();
            meterDelay.Stop();meterDelay.Start();
        };
        composer.PreviewKeyDown+=(s,e)=>{
            if(e.Key==Key.Enter)e.Handled=HandleComposerEnter(Keyboard.Modifiers);
        };
        UpdateMeter();
        if(Chat.Turns.Count>0&&HistoryAnchor(Chat)<0)scroll.ScrollToEnd();
    }

    void UpdateMeter() {
        if(meter==null)return;
        int ctx=0;
        ContextBreakdown breakdown=null;
        string contextError=null;
        try {ctx=Engine.Context(ContextManager.Build(w,Chat,ViewingPending?pendingChat.Draft+"\n\n"+Chat.Draft:Chat.Draft,out breakdown));}
        catch(InvalidOperationException e) {contextError=e.Message;}
        var selected=Chat.Turns.Select(t=>ReplyVersions.SelectedReply(Chat,t)).ToArray();
        long input=selected.Sum(t=>t.Input),output=selected.Sum(t=>t.Output);
        var activePreset=Local?null:ProjectTemplates.TemplatePreset(w,Chat)??w.ActivePreset();
        int capacity=Local?w.Profile.Limit:activePreset==null?128000:activePreset.ContextLimit;
        meter.Text=String.Format("上下文 {0}{1} · 累计输入 {2:N0} / 输出 {3:N0} tokens{4}",
            contextError==null?"≈ "+ctx.ToString("N0"):"无法估算"," / "+capacity.ToString("N0"),input,output,selected.Any(t=>t.Estimated)?"（含估算）":"");
        if(Chat.NextRequestExclusions.Count>0)meter.Text="已排除 "+Chat.NextRequestExclusions.Count+" 项 · "+meter.Text;
        var last=selected.LastOrDefault();
        meter.ToolTip=contextError??((ctx==0?"空对话尚未占用上下文。启用的 AGENT.md 和 Skill 将随首条消息自动注入。":"上下文估算包含当前历史、草稿和自动注入的系统指令。")+"累计用量汇总当前对话已完成的请求。"
            +(breakdown==null?"":"\n"+breakdown)+(breakdown!=null&&breakdown.MediaCount>0?"\n媒体与 PDF 共 "+breakdown.MediaCount+" 个，其模型 token 开销未计入估算。":"")+(capacity>0&&ctx>=capacity*0.8?"\n上下文已超过 80%，可压缩历史。":"")
            +(last==null?"":String.Format("\n上次请求 · 输入 {0:N0} / 输出 {1:N0} tokens{2}",last.Input,last.Output,last.Estimated?"（含估算）":"")));
        if(contextBarFill!=null && capacity>0) {
            double ratio=Math.Min(1.0,(double)ctx/capacity);
            VisualEffects.UpdateContextVial(contextBarFill,contextVialPct,ratio,AccentTextHex());
        }
        if(contextWarning!=null)contextWarning.Visibility=capacity>0&&ctx>=capacity*.8?Visibility.Visible:Visibility.Collapsed;
        UpdateSendAvailability();
    }
    void UpdateSendAvailability() {
        var files=ContextManager.DraftFiles(w,Chat).ToList();
        string limit=L1nyux.Chat.AttachmentLimit(files.Count);
        var preset=ProjectTemplates.TemplatePreset(w,Chat)??w.ActivePreset();
        string conflict=ModelCapabilities.Conflict(w.Mode,preset,files,Chat.Draft);
        bool hasInput=!String.IsNullOrWhiteSpace(Chat.Draft)||files.Count>0;
        string warning=limit??conflict;
        if(!hasInput&&Chat.HasInput())warning="本轮附件已全部排除。请在上下文检查中恢复附件，或输入消息。";
        if(warning!=null) {meter.Text=warning;meter.ToolTip=warning;}
        if(pendingChat==null)send.ToolTip=warning==null?SendShortcut+" 发送":(conflict==null?warning:warning+" 点击发送可选择其他预设。");
        send.IsEnabled=pendingChat!=null||(!IsRunning(Chat)&&hasInput&&limit==null);
    }

    RichTextBox Bubble(string author,string text,bool assistant,Turn turn=null,bool showMetadata=true,Turn historyTurn=null) {
        if(!assistant) {
            var userWrap=new StackPanel {MaxWidth=640,Margin=new Thickness(32,0,0,20),HorizontalAlignment=HorizontalAlignment.Right};
            if(turn!=null && turn.Attachments!=null && turn.Attachments.Count>0) {
                var attachRow=new WrapPanel {HorizontalAlignment=HorizontalAlignment.Right,Margin=new Thickness(0,0,0,5)};
                foreach(var att in turn.Attachments) {
                    attachRow.Children.Add(new Border {
                        Background=Ink(T("#FFFFFF","#24282C")),BorderBrush=Ink(T("#D7DED8","#363C42")),BorderThickness=new Thickness(1),
                        CornerRadius=new CornerRadius(7),Padding=new Thickness(8,2,8,2),Margin=new Thickness(4,0,0,3),
                        Child=Label(att.RelativePath,11.5,T("#4E5D53","#B0B6BD"))
                    });
                }
                userWrap.Children.Add(attachRow);
                if(String.IsNullOrWhiteSpace(text)) {
                    if(Chat.Turns.Contains(turn))AddHistoryMenu(userWrap,turn);
                    else if(turn!=null)liveUserBubble=userWrap;
                    feed.Children.Add(userWrap);return null;
                }
            }
            var userCard=new Border {
                Background=Ink(AccentTintHex()),BorderBrush=Ink(AccentBorderHex()),BorderThickness=new Thickness(1),
                CornerRadius=new CornerRadius(14,14,4,14),Padding=new Thickness(14,10,14,10),
                HorizontalAlignment=HorizontalAlignment.Right
            };
            var line=new TextBox {Style=StyleRes("MessageTextBox"),Text=text};
            if(turn!=null) {
                if(Chat.Turns.Contains(turn))AddHistoryMenu(line,turn);
                else liveUserBubble=line;
            }
            userCard.Child=line;
            userWrap.Children.Add(userCard);
            feed.Children.Add(userWrap);
            return null;
        }

        var msgCard=new Border {
            Background=Brushes.Transparent,BorderThickness=new Thickness(0),
            Padding=new Thickness(4,4,4,4),Margin=new Thickness(0,0,0,24)
        };
        var msgStack=new StackPanel();
        msgCard.Child=msgStack;

        var header=new DockPanel {Margin=new Thickness(0,0,0,9),Visibility=showMetadata?Visibility.Visible:Visibility.Collapsed};
        var replyActions=new StackPanel {Orientation=Orientation.Horizontal,Opacity=.45,Margin=new Thickness(0,10,0,0)};
        msgCard.MouseEnter+=(s,e)=>replyActions.Opacity=1;
        msgCard.MouseLeave+=(s,e)=>replyActions.Opacity=msgCard.IsKeyboardFocusWithin?1:.45;
        msgCard.IsKeyboardFocusWithinChanged+=(s,e)=>replyActions.Opacity=msgCard.IsKeyboardFocusWithin||msgCard.IsMouseOver?1:.45;
        if(turn!=null) {
            AddHistoryMenu(msgCard,historyTurn??turn);
            var copyBtn=new Button {Content="复制",Style=StyleRes("GhostButton"),Margin=new Thickness(0,0,6,0)};
            copyBtn.ToolTip="复制整条回复（Markdown）";
            copyBtn.Click+=(s,e)=>{
                try {
                    Clipboard.SetText(text);
                    copyBtn.Content="已复制";
                    var reset=new DispatcherTimer {Interval=TimeSpan.FromSeconds(1.5)};
                    reset.Tick+=(s2,e2)=>{reset.Stop();copyBtn.Content="复制";};
                    reset.Start();
                } catch(Exception){}
            };
            var details=GhostBtn("轨迹/详情",()=>new InspectorWindow(turn,darkMode,AccentHex()){Owner=this}.Show());
            foreach(var action in new[]{copyBtn,details}) {
                action.MinHeight=24;action.Padding=new Thickness(7,2,7,2);action.FontSize=12;
                replyActions.Children.Add(action);
            }
            AddReplyVersionControls(replyActions,historyTurn??turn);
        }
        var meta=new StackPanel {Orientation=Orientation.Horizontal,VerticalAlignment=VerticalAlignment.Center,Visibility=showMetadata?Visibility.Visible:Visibility.Collapsed};
        if(turn==null) meta.Children.Add(VisualEffects.BuildStreamingCrystalDot(AccentTextHex()));
        meta.Children.Add(new Border {
            Background=Ink(AccentTintHex()),CornerRadius=new CornerRadius(6),Padding=new Thickness(8,2,8,2),
            Child=Label(String.IsNullOrWhiteSpace(author)?"模型":author,12,AccentTextHex())
        });
        if(turn!=null && (turn.Input>0 || turn.Output>0)) {
            var stat=Label(String.Format("{0:N0} in / {1:N0} out{2}",turn.Input,turn.Output,turn.Estimated?" · 估算":""),11.5,TextMutedHex());
            stat.FontFamily=MonoFont;stat.Margin=new Thickness(10,0,0,0);stat.VerticalAlignment=VerticalAlignment.Center;
            meta.Children.Add(stat);
        }
        msgCard.SizeChanged+=(s,e)=>{
            foreach(var child in meta.Children.OfType<FrameworkElement>())child.MaxWidth=Math.Max(80,msgCard.ActualWidth*.48);
        };
        header.Children.Add(meta);
        msgStack.Children.Add(header);

        var thoughtText=new TextBox {Style=StyleRes("MessageTextBox"),Text=turn==null?"":turn.Reasoning??"",Foreground=Ink(TextSecondaryHex()),Margin=new Thickness(0,6,0,8)};
        Named(thoughtText,"思考过程正文");
        var thoughtSection=new Expander {Style=StyleRes("TimelineExpander"),Header=Label("思考过程",13,TextSecondaryHex()),Content=thoughtText,IsExpanded=false,Margin=new Thickness(0,0,0,8),
            Foreground=Ink(TextSecondaryHex()),Visibility=String.IsNullOrEmpty(thoughtText.Text)?Visibility.Collapsed:Visibility.Visible};
        Named(thoughtSection,"思考过程");msgStack.Children.Add(thoughtSection);

        if(turn==null) {
            liveReasoning=thoughtText;liveReasoningSection=thoughtSection;
            liveTools=new StackPanel();msgStack.Children.Add(liveTools);
            if(ViewingPending)ShowToolSteps(liveTools,pendingChat.Steps);
            liveMarkdown=new StackPanel();msgStack.Children.Add(liveMarkdown);
            feed.Children.Add(msgCard);
            liveCard=msgCard;
            return null;
        }
        if(turn.ToolSteps!=null&&turn.ToolSteps.Count>0) {
            var tools=new StackPanel();ShowToolSteps(tools,turn.ToolSteps);msgStack.Children.Add(tools);
        }
        AddCheckpointControls(msgStack,historyTurn??turn);

        var reply=RenderReply(text);
        AddHistoryMenu(reply,historyTurn??turn);
        msgStack.Children.Add(reply);
        msgStack.Children.Add(replyActions);
        feed.Children.Add(msgCard);
        return reply;
    }
    RichTextBox RenderReply(string text) {
        var view=MarkdownView.Render(text,Ink(TextPrimaryHex()),Ink(DividerHex()),Ink(AccentTextHex()),Ink(AccentHex()),darkMode);
        Named(view,"回复正文");
        return view;
    }
    void RefreshLiveMarkdown() {
        if(!ViewingPending||liveMarkdown==null)return;
        string value=pendingChat.Queued?"排队等待本地引擎…":pendingChat.Answer;
        if(value==displayedAnswer)return;
        if(liveMarkdown.Children.Count>0) {
            var current=(RichTextBox)liveMarkdown.Children[0];
            if(current.IsMouseCaptureWithin||current.ContextMenu.IsOpen||(current.IsKeyboardFocusWithin&&!current.Selection.IsEmpty))return;
        }
        bool atEnd=scroll.ScrollableHeight-scroll.VerticalOffset<40;
        if(liveMarkdown.Children.Count==0) {
            streamingReply=new MarkdownView.StreamView(Ink(TextPrimaryHex()),Ink(DividerHex()),Ink(AccentTextHex()),Ink(AccentHex()),darkMode);
            var view=streamingReply.View;
            Named(view,"回复正文");
            view.LostMouseCapture+=(s,e)=>streamRefresh.Start();
            view.LostKeyboardFocus+=(s,e)=>streamRefresh.Start();
            view.ContextMenu.Closed+=(s,e)=>streamRefresh.Start();
            view.SelectionChanged+=(s,e)=>{if(view.Selection.IsEmpty)streamRefresh.Start();};
            liveMarkdown.Children.Add(view);
        }
        streamingReply.Update(value);
        displayedAnswer=value;
        if(atEnd)scroll.ScrollToEnd();
    }
    static bool RestoreReplySelection(RichTextBox previous,RichTextBox reply,bool focus) {
        if(previous==null||previous.Selection.IsEmpty)return false;
        var oldStart=previous.Document.ContentStart;
        var newStart=reply.Document.ContentStart;
        var start=newStart.GetPositionAtOffset(oldStart.GetOffsetToPosition(previous.Selection.Start));
        var end=newStart.GetPositionAtOffset(oldStart.GetOffsetToPosition(previous.Selection.End));
        if(start==null||end==null||new TextRange(start,end).Text!=previous.Selection.Text)return false;
        if(focus)reply.Focus();
        reply.Selection.Select(start,end);
        return true;
    }
    void Notice(string message) {status.Text=message;status.Visibility=Visibility.Visible;}
    static string ErrorText(Exception e,bool local) {
        if(!local && (e is HttpRequestException || e is WebException)) return "未能连接 API，请检查 HTTPS 地址和网络。";
        return e.Message;
    }

    bool HandleComposerEnter(ModifierKeys modifiers) {
        if(modifiers!=ModifierKeys.None && modifiers!=ModifierKeys.Shift)return false;
        bool sendGesture=w.SendWithShiftEnter?modifiers==ModifierKeys.Shift:modifiers==ModifierKeys.None;
        if(sendGesture) {
            if(operation==null&&pendingChat==null)SendChat();
            else Notice("模型正在生成，可以继续编辑草稿，完成后再发送。");
        } else {
            int start=composer.SelectionStart;
            composer.SelectedText=Environment.NewLine;
            composer.CaretIndex=start+Environment.NewLine.Length;
        }
        return true;
    }

    void SendChat(){SendRequest(null,null,null);}
    async void SendRequest(RetryItem retry,ProviderPreset alternative,ModelFile localModel) {
        if(operation!=null || IsRunning(Chat) || (retry==null&&!Chat.HasInput()))return;
        if(retry==null&&!ModelReady) {Navigate("settings");return;}
        if(retry!=null&&!CanRetry(Chat,retry))return;
        if(dirty && !draftDirtyOnly && !TrySave())return;
        var chat=Chat;
        string originalDraft=chat.Draft;
        var originalAttachments=chat.Attachments;
        int retryIndex=retry==null?-1:chat.Retries.IndexOf(retry);
        var turnId=Guid.NewGuid().ToString("N");
        Workspace snapshot;
        ChatRun pending;
        PendingRequest recovery;
        try {
            snapshot=Engine.RequestSnapshotForPreset(w,chat,alternative);
            var captured=snapshot.Current();
            if(localModel!=null) {
                if(!String.Equals(snapshot.Profile.ModelPath,localModel.Path,StringComparison.OrdinalIgnoreCase)) {
                    snapshot.Profile.Jailbreak=false;snapshot.Profile.JailbreakProfile=null;
                }
                snapshot.Profile.ModelPath=localModel.Path;snapshot.Profile.Model=localModel.Name;
            }
            if(retry!=null) {
                captured.Draft=retry.Input.User;captured.Attachments=retry.Input.Attachments.ToList();
                captured.NextRequestExclusions.Clear();
                captured.NextRequestExclusions.UnionWith(retry.Request.Exclusions??new string[0]);
            }
            var attachments=ContextManager.DraftFiles(snapshot,captured).ToList();
            string validation=Chat.AttachmentLimit(attachments.Count)??ModelCapabilities.Conflict(snapshot.Mode,snapshot.ActivePreset(),attachments,captured.Draft);
            if(validation==null&&String.IsNullOrWhiteSpace(captured.Draft)&&attachments.Count==0)validation="请输入消息，或保留至少一个本轮附件。";
            if(validation!=null){ShowSendConflict(validation,captured.Draft,attachments,retry);return;}
            pending=new ChatRun {Workspace=w,Chat=chat,Draft=captured.Draft,Model=snapshot.Profile.Model,Attachments=attachments};
            var selectedPreset=snapshot.ActivePreset();
            recovery=new PendingRequest{ProjectId=chat.ProjectId,PresetId=snapshot.ActivePresetId,ModelPath=snapshot.Profile.ModelPath,
                Endpoint=selectedPreset==null?null:selectedPreset.Endpoint,Protocol=selectedPreset==null?null:selectedPreset.Protocol,
                Exclusions=captured.NextRequestExclusions.ToArray(),
                ToolEffectsPossible=retry!=null&&(retry.Request.ToolEffectsPossible||retry.ChangedFiles)};
            chat.Pending=new Turn {Id=turnId,User=pending.Draft,Model=pending.Model,
                Answer=retry==null?null:retry.Input.Answer,Reasoning=retry==null?"":retry.Input.Reasoning,
                Attachments=retry==null?originalAttachments:retry.Input.Attachments};
            chat.Recovery=recovery;
            if(retry==null){
                chat.Draft="";
                var sent=new HashSet<string>(attachments.Select(file=>file.Identity()),StringComparer.OrdinalIgnoreCase);
                chat.Attachments=originalAttachments.Where(file=>!sent.Contains(file.Identity())).ToList();
            }
            else chat.Retries.RemoveAt(retryIndex);
            if(DiskPersistence)Store.SaveChatDraft(w,chat);else save(w);
        } catch(Exception e) {
            chat.Pending=null;chat.Recovery=null;chat.Draft=originalDraft;chat.Attachments=originalAttachments;
            if(retryIndex>=0&&!chat.Retries.Contains(retry))chat.Retries.Insert(retryIndex,retry);
            Changed(true);Notice("消息未发送。无法准备或保存待恢复消息。"+e.Message);return;
        }
        if(retry==null)chat.NextRequestExclusions.Clear();
        ReturnToLatestHistory();
        dirty=false;draftDirtyOnly=false;autosave.Stop();
        runs.Add(pending);var cts=pending.Cancellation;
        string error=null;Turn completed=null;bool failureCard=false,wasStopped=false;
        string partialAnswer="",partialReasoning="";
        ToolContext context=null;
        try {
            if(ToolsEnabled(pending.Chat)&&ContextManager.ToolsAllowed(snapshot,snapshot.Current())) {
                context=new ToolContext {Mode=w.Mode,ChatId=pending.Chat.Id,TurnId=turnId,Permission=PermissionFor(pending.Chat),
                    Project=w.Projects.Find(pending.Chat.ProjectId),ApprovalGate=(item,token)=>AskToolAsync(pending.Workspace,pending.Chat,item,token),
                    BeforeWriteTool=token=>Dispatcher.InvokeAsync(()=>{
                        token.ThrowIfCancellationRequested();
                        if(recovery.ToolEffectsPossible)return;
                        recovery.ToolEffectsPossible=true;
                        try {
                            if(DiskPersistence)Store.SaveChatDraft(pending.Workspace,pending.Chat);else save(pending.Workspace);
                        } catch {
                            recovery.ToolEffectsPossible=false;
                            throw;
                        }
                    }).Task};
                if(DiskPersistence&&context.Project!=null)context.Checkpoints=new CheckpointManager(context);
            }
            Compaction autoSummary=null;
            var request=runs.RunAsync(pending,async()=>{
                var captured=snapshot.Current();object automatic;
                if(captured.NextRequestExclusions.Count==0&&captured.Turns.Count>4&&captured.Options.TryGetValue("auto_compaction",out automatic)&&Object.Equals(automatic,true)
                    &&Engine.Context(Engine.Messages(snapshot,captured,pending.Draft))>=snapshot.Profile.Limit*.8
                    &&(captured.Compaction==null||captured.Compaction.ThroughTurn!=captured.Turns[captured.Turns.Count-5].Id)) {
                    try {
                        autoSummary=await ContextManager.CompactAsync(snapshot,captured,Engine.Transport(snapshot),cts.Token);
                        captured.Compaction=autoSummary;
                    } catch(Exception summaryError) {
                        cts.Token.ThrowIfCancellationRequested();
                        Diagnostics.Log("context.compaction","warn",Diagnostics.SafeText(summaryError.Message));
                    }
                }
                return await Engine.Send(snapshot,captured,pending.Draft,value=>{
                    partialAnswer=value;
                    Dispatcher.BeginInvoke(new Action(()=>{
                        if(closing || value.Length==0)return;
                        pending.Answer=value;
                        if(ViewingPending&&pendingChat==pending&&!streamRefresh.IsEnabled)streamRefresh.Start();
                    }));
                },value=>{
                    partialReasoning=value;
                    Dispatcher.BeginInvoke(new Action(()=>{
                        if(closing || value.Length==0)return;
                        pending.Reasoning=value;
                        if(!ViewingPending || pendingChat!=pending || liveReasoning==null)return;
                        bool bottom=scroll.ScrollableHeight-scroll.VerticalOffset<40;
                        liveReasoning.Text=value;liveReasoningSection.Visibility=Visibility.Visible;if(bottom)scroll.ScrollToEnd();
                    }));
                },context,new WindowObserver(this,pending),cts.Token);
            },()=>{
                if(ViewingPending&&pendingChat==pending&&send!=null){send.Content="停止生成";RefreshLiveMarkdown();}
            });
            Render();composer.Focus();scroll.ScrollToEnd();
            VisualEffects.SetSemanticEdgeAura(semanticEdgeAura,"streaming",AccentTextHex());
            VisualEffects.UpdateHorizonAura(horizonAura,AccentTextHex(),darkMode,true);
            var turn=await request;completed=turn;
            turn.Id=pending.Chat.Pending.Id;
            if(autoSummary!=null) {
                if(DiskPersistence)ContextManager.Save(pending.Workspace,pending.Chat,autoSummary);
                else pending.Chat.Compaction=autoSummary;
            }
            if(DiskPersistence&&context!=null&&context.Checkpoints!=null&&context.Checkpoints.HasChanges)
                Store.AppendChatEvent(pending.Workspace,pending.Chat.Id,new ChatEvent{Type="checkpoint",Id=Guid.NewGuid().ToString("N"),Payload=new Dictionary<string,object>{{"turn_id",turn.Id},{"checkpoint_id",context.Checkpoints.Id},{"project_id",context.Project.Id}}});
            if(DiskPersistence)Store.AppendTurn(pending.Workspace,pending.Chat,turn);
            else pending.Chat.Turns.Add(turn);
        } catch(Exception e) {
            if(completed!=null) {
                if(!pending.Chat.Turns.Any(t=>t.Id==completed.Id))pending.Chat.Turns.Add(completed);
                error="回复已保留，保存时发生错误："+e.Message;
            } else {
                bool cancelled=e is OperationCanceledException&&cts.IsCancellationRequested;
                wasStopped=cancelled&&pending.StopRequested;
                error=cancelled?pending.CancellationMessage:ErrorText(e,pending.Workspace.Mode==Space.Local);
                bool changedFiles=context!=null&&context.Checkpoints!=null&&context.Checkpoints.HasChanges;
                var input=pending.Chat.Pending;
                if(partialAnswer.Length>0||partialReasoning.Length>0) {
                    input.Answer=partialAnswer;input.Reasoning=partialReasoning;
                }
                pending.Chat.AddRetry(input,recovery,error,changedFiles);
                failureCard=true;
            }
        }
        finally {
            pending.Chat.Pending=null;
            pending.Chat.Recovery=null;
            if(w==pending.Workspace)RefreshWorkspaceSearch();
            try {
                if(DiskPersistence && (completed==null || error==null))Store.SaveChatDraft(pending.Workspace,pending.Chat);
                else {save(pending.Workspace);unsavedRunResults.Remove(pending.Workspace);}
                if(w==pending.Workspace && Chat==pending.Chat && draftDirtyOnly) {
                    dirty=false;draftDirtyOnly=false;autosave.Stop();
                }
            } catch(Exception e) {
                failureCard=false;
                unsavedRunResults.Add(pending.Workspace);
                if(w==pending.Workspace)Changed();
                error=(error==null?"":error+"\n")+"无法保存「"+pending.Chat.Title()+"」的生成结果。"+e.Message;
            }
            runs.Finish(pending,error==null?"已完成":wasStopped?"已停止":"失败",error);
            if(!closing) {
                VisualEffects.UpdateHorizonAura(horizonAura,AccentTextHex(),darkMode,runs.HasActiveRuns);
                if(runs.HasActiveRuns) VisualEffects.SetSemanticEdgeAura(semanticEdgeAura,"streaming",AccentTextHex());
                else if(error==null) VisualEffects.SetSemanticEdgeAura(semanticEdgeAura,"done",AccentTextHex());
                else if(!wasStopped) VisualEffects.SetSemanticEdgeAura(semanticEdgeAura,"error",AccentTextHex());
                else VisualEffects.SetSemanticEdgeAura(semanticEdgeAura,"idle",AccentTextHex());
                if(page=="chat"&&w==pending.Workspace&&Chat==pending.Chat) {
                    if(completed!=null&&error==null&&liveCard!=null&&feed.Children.Contains(liveCard)) {
                        var preview=liveMarkdown==null?null:liveMarkdown.Children.OfType<RichTextBox>().FirstOrDefault();
                        bool replyFocused=preview!=null&&preview.IsKeyboardFocusWithin;
                        var priorOriginal=pending.Chat.Turns.Reverse<Turn>().Skip(1).FirstOrDefault();
                        var prior=priorOriginal==null?null:ReplyVersions.SelectedReply(pending.Chat,priorOriginal);
                        var finalReply=Bubble(completed.Model,completed.Answer,true,completed,prior==null||!String.Equals(prior.Model,completed.Model,StringComparison.OrdinalIgnoreCase));
                        bool restored=RestoreReplySelection(preview,finalReply,replyFocused);
                        feed.Children.Remove(liveCard);liveCard=null;
                        if(liveUserBubble!=null){AddHistoryMenu(liveUserBubble,completed);liveUserBubble=null;}
                        send.Content="发送";send.Background=Ink(AccentHex());send.BorderBrush=Ink(AccentHex());
                        UpdateMeter();Sidebar();
                        if(context!=null&&context.Warnings.Count>0)Notice("部分 MCP 服务未能连接："+String.Join("；",context.Warnings));
                        if(!restored)scroll.ScrollToEnd();
                    } else {
                        Render();
                        if(error!=null&&!failureCard)Notice(error);
                        else if(error==null&&context!=null&&context.Warnings.Count>0)Notice("部分 MCP 服务未能连接："+String.Join("；",context.Warnings));
                    }
                }
                else {
                    Sidebar();
                    if(error!=null && unsavedRunResults.Contains(pending.Workspace))Notice(error);
                    else if(error==null && page=="chat" && context!=null && context.Warnings.Count>0)Notice("部分 MCP 服务未能连接："+String.Join("；",context.Warnings));
                }
            }
        }
    }
}
}
