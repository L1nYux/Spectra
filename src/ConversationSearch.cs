using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;

namespace L1nyux {
internal sealed class SearchTurn {
    internal string Id,User,Answer;
    internal int Index;
}
internal sealed class SearchSource {
    internal string Id,Title,Draft;
    internal SearchTurn[] Turns;
}
internal sealed class SearchHit {
    internal string Excerpt,TurnId;
    internal int TurnIndex;
    internal bool IsReply;
}
internal static class ConversationSearch {
    internal static SearchSource Capture(Chat chat) {
        var source=new SearchSource{Id=chat.Id,Title=chat.Title()};
        if(chat.Index==null) {
            source.Draft=chat.Draft;
            source.Turns=chat.Turns.Select((turn,index)=>new SearchTurn{Id=turn.Id,User=turn.User,Answer=ReplyVersions.SelectedReply(chat,turn).Answer,Index=index}).ToArray();
        }
        return source;
    }
    internal static Dictionary<string,SearchHit> Find(Space mode,IEnumerable<SearchSource> sources,string query,CancellationToken token) {
        var results=new Dictionary<string,SearchHit>(StringComparer.Ordinal);
        foreach(var source in sources) {
            token.ThrowIfCancellationRequested();
            SearchHit match=null;
            try {
                if(source.Turns==null)Store.ReadSearchDetails(mode,source);
                foreach(var turn in source.Turns.Reverse()) {
                    token.ThrowIfCancellationRequested();
                    match=Hit(turn.User,query,turn,false)??Hit(turn.Answer,query,turn,true);
                    if(match!=null)break;
                }
                if(match==null)match=Hit(source.Draft,query,null,false);
            } catch(IOException){}catch(InvalidDataException){}catch(UnauthorizedAccessException){}
            catch(ArgumentException){}catch(InvalidOperationException){}
            if(match==null)match=Hit(source.Title,query,null,false);
            if(match!=null)results[source.Id]=match;
        }
        return results;
    }
    static SearchHit Hit(string text,string query,SearchTurn turn,bool reply) {
        int index=text==null?-1:text.IndexOf(query,StringComparison.OrdinalIgnoreCase);
        if(index<0)return null;
        int start=Math.Max(0,index-18),end=Math.Min(text.Length,index+Math.Min(query.Length,55)+44);
        if(start>0&&Char.IsLowSurrogate(text[start]))start--;
        if(end<text.Length&&Char.IsHighSurrogate(text[end-1]))end++;
        string excerpt=(start>0?"…":"")+ContextManager.Excerpt(text.Substring(start,end-start),120)+(end<text.Length?"…":"");
        return new SearchHit{Excerpt=excerpt,TurnId=turn==null?null:turn.Id,TurnIndex=turn==null?-1:turn.Index,IsReply=reply};
    }
}
public static partial class Store {
    internal static void ReadSearchDetails(Space mode,SearchSource source) {
        lock(StorageGate) {
            string path=ChatPath(mode,source.Id,".meta.json");
            if(File.Exists(path)) {
                var draft=Json().Deserialize<ChatDraft>(File.ReadAllText(path));
                if(draft!=null)source.Draft=draft.Draft;
            }
            var events=ReadEvents(ChatPath(mode,source.Id,".events.jsonl")).Events;
            var seen=new HashSet<string>(StringComparer.Ordinal);
            var versions=new Dictionary<string,Dictionary<string,object>>(StringComparer.Ordinal);
            var selection=new Dictionary<string,string>(StringComparer.Ordinal);
            foreach(var ev in events) {
                object fields;
                if(ev.Type=="reply_version"&&ev.Payload.TryGetValue("reply",out fields)) {
                    var value=fields as Dictionary<string,object>;
                    object version;
                    if(value!=null&&value.TryGetValue("Id",out version)&&version is string)versions[(string)version]=value;
                } else if(ev.Type=="reply_selected")selection[SearchValue(ev,"turn_id")]=SearchValue(ev,"selected");
            }
            source.Turns=events.Where(ev=>ev.Type=="turn_complete"&&seen.Add(SearchValue(ev,"TurnId")))
                .Select((ev,index)=>new SearchTurn{Id=SearchValue(ev,"TurnId"),User=SearchValue(ev,"User"),
                    Answer=SearchReply(ev,selection,versions),Index=index}).ToArray();
        }
    }
    static string SearchValue(ChatEvent ev,string key) {
        object value;return ev.Payload.TryGetValue(key,out value)?Convert.ToString(value,CultureInfo.InvariantCulture):null;
    }
    static string SearchReply(ChatEvent ev,Dictionary<string,string> selections,Dictionary<string,Dictionary<string,object>> versions) {
        string id;Dictionary<string,object> version;object answer;
        return selections.TryGetValue(SearchValue(ev,"TurnId"),out id)&&!String.IsNullOrEmpty(id)&&versions.TryGetValue(id,out version)&&version.TryGetValue("Answer",out answer)?
            Convert.ToString(answer,CultureInfo.InvariantCulture):SearchValue(ev,"Answer");
    }
}
}
