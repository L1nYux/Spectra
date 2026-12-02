using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace L1nyux {
public sealed partial class MainWindow {
    void SetChatLocation(Chat target,bool archived,string trashedAt,bool open=false) {
        if(operation!=null||GeminiPage||!w.Chats.Contains(target)||IsRunning(target))return;
        if(dirty&&!TrySave())return;
        var originalChats=w.Chats.ToList();var originalActive=w.Active;
        bool originalArchive=target.Archived;string originalTrash=target.TrashedAtUtc;
        target.Archived=archived;target.TrashedAtUtc=trashedAt;
        if(open&&target.Visible)w.Active=target.Id;
        w.SelectVisibleChat();
        if(!TrySave()) {
            target.Archived=originalArchive;target.TrashedAtUtc=originalTrash;w.Chats=originalChats;w.Active=originalActive;return;
        }
        ReturnToLatestHistory();RefreshWorkspaceSearch();Render();
        if(!String.IsNullOrEmpty(trashedAt))Notice("已移至回收站。");
        else if(archived)Notice("已归档。");
        else Notice("对话已恢复。");
    }

    void OpenConversationLibrary() {
        if(GeminiPage||operation!=null)return;
        var source=w;
        var dialog=new Window{Owner=this,Title="归档与回收站",Width=560,Height=430,MinWidth=420,MinHeight=300,
            WindowStartupLocation=WindowStartupLocation.CenterOwner,ShowInTaskbar=false};
        UiChrome.ApplyWindowTheme(dialog,darkMode,AccentHex());
        var layout=new DockPanel{Margin=new Thickness(18)};
        var top=new DockPanel{Margin=new Thickness(0,0,0,12)};
        var import=GhostBtn("导入会话包",()=>{dialog.Close();ImportConversation();});DockPanel.SetDock(import,Dock.Right);top.Children.Add(import);
        var tabs=new ComboBox{ItemsSource=new[]{"归档","回收站"},SelectedIndex=0,MinWidth=140,HorizontalAlignment=HorizontalAlignment.Left};
        Named(tabs,"会话库分类");top.Children.Add(tabs);DockPanel.SetDock(top,Dock.Top);layout.Children.Add(top);
        var rows=new StackPanel();layout.Children.Add(new ScrollViewer{Content=rows,VerticalScrollBarVisibility=ScrollBarVisibility.Auto});
        Action refresh=null;
        refresh=()=>{
            rows.Children.Clear();bool trash=tabs.SelectedIndex==1;
            var chats=source.Chats.Where(chat=>trash?!String.IsNullOrEmpty(chat.TrashedAtUtc):chat.Archived&&String.IsNullOrEmpty(chat.TrashedAtUtc))
                .OrderByDescending(chat=>trash?chat.TrashedAtUtc:chat.UpdatedAtUtc).ToArray();
            if(chats.Length==0){rows.Children.Add(Label(trash?"回收站为空。":"还没有归档的对话。",13,TextSecondaryHex()));return;}
            foreach(var item in chats) {
                var line=new DockPanel{Margin=new Thickness(0,4,0,4)};
                var restore=ChipBtn(trash?"恢复":"取消归档",()=>{
                    if(source!=w)return;
                    bool remainsArchived=trash&&item.Archived;
                    SetChatLocation(item,remainsArchived,null,!remainsArchived);
                    if(!remainsArchived&&item.Visible)dialog.Close();
                    else refresh();
                });
                DockPanel.SetDock(restore,Dock.Right);line.Children.Add(restore);
                if(!trash) {
                    var discard=GhostBtn("移至回收站",()=>{if(source==w){DeleteChat(item);refresh();}});
                    DockPanel.SetDock(discard,Dock.Right);line.Children.Add(discard);
                } else {
                    var purge=GhostBtn("永久移除",()=>{
                        if(source!=w||operation!=null||dirty&&!TrySave())return;
                        if(MessageBox.Show(dialog,"永久移除此对话？之后可在存储管理中清理它占用的文件。",dialog.Title,MessageBoxButton.YesNo,
                            MessageBoxImage.Warning,MessageBoxResult.No)!=MessageBoxResult.Yes)return;
                        try {Store.PurgeTrashedChat(source,item);refresh();Sidebar();}
                        catch(Exception error){refresh();MessageBox.Show(dialog,Diagnostics.SafeText(error.Message),dialog.Title);}
                    });
                    purge.IsEnabled=DiskPersistence;DockPanel.SetDock(purge,Dock.Right);line.Children.Add(purge);
                }
                var name=Label(item.Title(),13,TextHeadingHex());name.TextWrapping=TextWrapping.NoWrap;name.TextTrimming=TextTrimming.CharacterEllipsis;
                name.VerticalAlignment=VerticalAlignment.Center;name.ToolTip=item.Title();line.Children.Add(name);
                rows.Children.Add(line);
                rows.Children.Add(new Border{Height=1,Background=Ink(DividerHex())});
            }
        };
        tabs.SelectionChanged+=(s,e)=>refresh();
        dialog.Activated+=(s,e)=>{if(source!=w||GeminiPage)dialog.Close();else refresh();};
        dialog.PreviewKeyDown+=(s,e)=>{if(e.Key==System.Windows.Input.Key.Escape)dialog.Close();};
        dialog.Content=layout;refresh();dialog.Show();
    }

    void ExportConversationBundle() {
        if(GeminiPage||operation!=null||IsRunning(Chat))return;
        var dialog=new Microsoft.Win32.SaveFileDialog{Title="导出会话包",FileName="conversation",Filter="Harness 会话包 (*.hchat)|*.hchat",AddExtension=true};
        if(dialog.ShowDialog(this)==true)WriteConversationBundle(dialog.FileName);
    }
    async void WriteConversationBundle(string file) {
        if(operation!=null||IsRunning(Chat))return;
        if(dirty&&!TrySave())return;
        var source=w;var chat=Chat;
        using(var cancel=new CancellationTokenSource()) {
            operation=cancel;
            try {
                if(DiskPersistence)Store.Save(source);
                if(chat.Turns.Any(turn=>String.IsNullOrEmpty(turn.Id)))foreach(var turn in chat.Turns.Where(turn=>String.IsNullOrEmpty(turn.Id)))turn.Id=Guid.NewGuid().ToString("N");
                var bundle=SessionBundle.Capture(source,chat);
                Notice("正在导出会话包…");
                await Task.Run(()=>bundle.Write(file,cancel.Token)).ConfigureAwait(false);
                await Dispatcher.InvokeAsync(()=>{if(!closing)Notice("会话包已导出。");});
            } catch(OperationCanceledException){} catch(Exception error) {
                Dispatcher.Invoke(new Action(()=>{if(!closing)Notice(Diagnostics.SafeText(error.Message));}));
            } finally {Dispatcher.Invoke(new Action(()=>operation=null));}
        }
    }
    async void ImportConversation() {
        if(GeminiPage||operation!=null)return;
        if(dirty&&!TrySave())return;
        var picker=new Microsoft.Win32.OpenFileDialog{Title="导入会话包",Filter="Harness 会话包 (*.hchat)|*.hchat",CheckFileExists=true};
        if(picker.ShowDialog(this)!=true)return;
        using(var cancel=new CancellationTokenSource()) {
            var source=w;operation=cancel;Notice("正在校验会话包…");
            try {
                var bundle=await Task.Run(()=>SessionBundle.Read(picker.FileName,source.Mode,cancel.Token)).ConfigureAwait(false);
                await Dispatcher.InvokeAsync(()=>{
                    if(closing||cancel.IsCancellationRequested)return;
                    Store.InstallBundle(source,bundle);
                    ReturnToLatestHistory();RefreshWorkspaceSearch();page="chat";Render();Notice("已导入会话包。");
                });
            } catch(OperationCanceledException){}catch(Exception error) {
                Dispatcher.Invoke(new Action(()=>{if(!closing)Notice(Diagnostics.SafeText(error.Message));}));
            } finally {Dispatcher.Invoke(new Action(()=>operation=null));}
        }
    }
}
public static partial class Store {
    static HashSet<string> PurgedChats(Space mode) {
        string directory=Path.Combine(DirectoryFor(mode),"purged");
        CheckStoragePath(directory);
        var ids=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if(Directory.Exists(directory))foreach(var file in Directory.EnumerateFiles(directory,"*.txt")) {
            if(!String.Equals(Path.GetExtension(file),".txt",StringComparison.OrdinalIgnoreCase))continue;
            CheckStoragePath(file);ids.Add(Path.GetFileNameWithoutExtension(file));
        }
        return ids;
    }
    internal static void PurgeTrashedChat(Workspace w,Chat chat) {
        lock(StorageGate) {
            CheckChat(w,chat);
            if(String.IsNullOrEmpty(chat.TrashedAtUtc)||w.Active==chat.Id)throw new InvalidOperationException("只能永久移除回收站中的会话。");
            // The marker also excludes this chat when recovering from an older index.
            CheckChatId(chat.Id);WriteFile(Path.Combine(DirectoryFor(w.Mode),"purged",chat.Id+".txt"),UtcNow());
            w.Chats.Remove(chat);
            SaveWorkspaceMeta(w);
        }
    }
}
}
