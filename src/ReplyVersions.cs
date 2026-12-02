using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace L1nyux {
internal sealed class ReplySet {
    public List<Turn> Alternatives {get;set;}
    public string Selected {get;set;}
    public ReplySet(){Alternatives=new List<Turn>();}
}
internal static class ReplyVersions {
    internal static Turn SelectedReply(Chat chat,Turn original) {
        ReplySet group;
        if(chat.Replies.TryGetValue(original.Id??"",out group)&&!String.IsNullOrEmpty(group.Selected))
            return group.Alternatives.FirstOrDefault(answer=>answer.Id==group.Selected)??original;
        return original;
    }
    internal static Turn ContextTurn(Chat chat,Turn original) {
        var selected=SelectedReply(chat,original);
        var copy=Engine.CopyTurn(selected);
        if(selected!=original) {
            copy.Id=original.Id;copy.User=original.User;copy.TimestampUtc=original.TimestampUtc;
            copy.Attachments=Engine.CopyTurn(original).Attachments;
        }
        return copy;
    }
}
public static partial class Store {
    internal static void RecordReply(Workspace workspace,Chat chat,Turn original,Turn reply,bool persist) {
        if(!chat.Turns.Contains(original)||String.IsNullOrEmpty(original.Id))throw new InvalidOperationException("找不到回复对应的已保存回合。");
        var version=Engine.CopyTurn(reply);
        version.Id=Guid.NewGuid().ToString("N");version.TimestampUtc=UtcNow();version.User=null;
        version.Attachments.Clear();
        var ev=new ChatEvent{Type="reply_version",Id=version.Id,Payload=new Dictionary<string,object>{{"turn_id",original.Id},{"reply",version}}};
        if(persist)AppendChatEvent(workspace,chat.Id,ev);else ReplayReply(chat,ev);
        reply.Id=version.Id;
    }
    internal static void SelectReply(Workspace workspace,Chat chat,Turn original,string version,bool persist) {
        ReplySet set;
        if(!chat.Turns.Contains(original)||!chat.Replies.TryGetValue(original.Id,out set)||
            (!String.IsNullOrEmpty(version)&&!set.Alternatives.Any(item=>item.Id==version)))throw new InvalidOperationException("找不到该回复版本。");
        var ev=new ChatEvent{Type="reply_selected",Payload=new Dictionary<string,object>{{"turn_id",original.Id},{"selected",version??""}}};
        if(persist)AppendChatEvent(workspace,chat.Id,ev);else ReplayReply(chat,ev);
    }
    static void ReplayReply(Chat chat,ChatEvent ev,bool apply=true) {
        object key;
        if(!ev.Payload.TryGetValue("turn_id",out key))throw new InvalidDataException("回复版本缺少原回合标识。");
        string id=Convert.ToString(key);
        if(!chat.Turns.Any(turn=>turn.Id==id))throw new InvalidDataException("回复版本关联的原回合不存在。");
        ReplySet set;
        if(ev.Type=="reply_version") {
            object fields;
            if(!ev.Payload.TryGetValue("reply",out fields))throw new InvalidDataException("回复版本缺少内容。");
            var reply=fields as Turn??Json().ConvertToType<Turn>(fields);
            NormalizeTurn(reply);
            if(String.IsNullOrEmpty(reply.Id)||reply.Id==id)throw new InvalidDataException("回复版本标识无效。");
            if(!apply)return;
            if(!chat.Replies.TryGetValue(id,out set))chat.Replies.Add(id,set=new ReplySet());
            if(!set.Alternatives.Any(existing=>existing.Id==reply.Id))set.Alternatives.Add(reply);
        } else {
            object selected;
            if(!chat.Replies.TryGetValue(id,out set)||!ev.Payload.TryGetValue("selected",out selected))throw new InvalidDataException("选择的回复版本不存在。");
            string version=Convert.ToString(selected);
            if(version.Length>0&&!set.Alternatives.Any(reply=>reply.Id==version))throw new InvalidDataException("选择的回复版本不存在。");
            if(apply)set.Selected=version;
        }
    }
}
}
