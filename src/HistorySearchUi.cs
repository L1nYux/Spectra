using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace L1nyux {
public sealed partial class MainWindow {
    Workspace searchWorkspace;
    string searchQuery="";
    CancellationTokenSource historySearch;
    Dictionary<string,SearchHit> searchHits=new Dictionary<string,SearchHit>();
    Chat searchAnchorChat;
    SearchHit searchAnchor;
    bool scrollToAnchor;

    void EnsureWorkspaceSearch(string query) {
        if(searchWorkspace==w&&searchQuery==query)return;
        CancelWorkspaceSearch();
        searchWorkspace=w;searchQuery=query;searchHits.Clear();
        if(query.Length>0)StartWorkspaceSearch();
    }
    void CancelWorkspaceSearch(){if(historySearch!=null){historySearch.Cancel();historySearch=null;}searchWorkspace=null;}
    void RefreshWorkspaceSearch() {
        if(searchWorkspace==w&&searchQuery.Length>0&&!GeminiPage)StartWorkspaceSearch();
    }
    async void StartWorkspaceSearch() {
        if(historySearch!=null)historySearch.Cancel();
        var source=new CancellationTokenSource();historySearch=source;
        var workspace=w;string query=searchQuery;
        try {
            await Task.Delay(160,source.Token).ConfigureAwait(false);
            var inputs=await Dispatcher.InvokeAsync(()=>workspace.Chats.Where(chat=>chat.Visible).Select(ConversationSearch.Capture).ToArray(),
                DispatcherPriority.Background,source.Token).Task.ConfigureAwait(false);
            var matches=await Task.Run(()=>ConversationSearch.Find(workspace.Mode,inputs,query,source.Token),source.Token).ConfigureAwait(false);
            await Dispatcher.InvokeAsync(()=>{
                if(closing||w!=workspace||GeminiPage||historySearch!=source)return;
                searchHits=matches;historySearch=null;Sidebar();
            },DispatcherPriority.Background,source.Token).Task.ConfigureAwait(false);
        } catch(OperationCanceledException){} catch(Exception error){Diagnostics.Log("history.search","warn",Diagnostics.SafeText(error.Message));}
        try {
            if(!Dispatcher.HasShutdownStarted) {
                await Dispatcher.InvokeAsync(()=>{
                    if(historySearch!=source)return;
                    historySearch=null;
                    if(!closing&&!GeminiPage&&w==workspace)Sidebar();
                }).Task.ConfigureAwait(false);
            }
        } catch(OperationCanceledException){} finally {source.Dispose();}
    }
    void NavigateHistory(Chat chat,SearchHit hit) {
        if(dirty&&!TrySave())return;
        searchAnchorChat=hit!=null&&hit.TurnIndex>=0?chat:null;
        searchAnchor=searchAnchorChat==null?null:hit;scrollToAnchor=searchAnchor!=null;
        w.Active=chat.Id;Changed();Navigate("chat");
    }
    int HistoryAnchor(Chat chat) {
        if(searchAnchorChat!=chat||searchAnchor==null)return -1;
        return String.IsNullOrEmpty(searchAnchor.TurnId)?searchAnchor.TurnIndex:chat.Turns.FindIndex(turn=>turn.Id==searchAnchor.TurnId);
    }
    void ReturnToLatestHistory(){searchAnchor=null;searchAnchorChat=null;scrollToAnchor=false;}
    void FocusSearchHit(RichTextBox target) {
        if(target==null)return;
        target.BorderThickness=new Thickness(1);target.BorderBrush=Ink(AccentBorderHex());
        if(!scrollToAnchor)return;
        scrollToAnchor=false;
        Dispatcher.BeginInvoke(new Action(()=>{if(target.IsLoaded)target.BringIntoView();}),DispatcherPriority.Loaded);
    }
}
}
