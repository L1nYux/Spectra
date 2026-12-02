using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;

namespace L1nyux {
internal sealed class SessionBundle {
    const long ManifestLimit=64L*1024*1024,MediaLimit=4L*1024*1024*1024;
    const string Manifest="conversation.json",MediaPrefix="media/";
    public int Version {get;set;}
    public Space Mode {get;set;}
    public string Title {get;set;}
    public string ProjectName {get;set;}
    public string Draft {get;set;}
    public List<ProjectAttachment> Attachments {get;set;}
    public List<Turn> Turns {get;set;}
    public List<RetryItem> Retries {get;set;}
    public Dictionary<string,ReplySet> Replies {get;set;}
    public Compaction Compaction {get;set;}

    internal static SessionBundle Capture(Workspace w,Chat chat) {
        var project=w.Projects.Find(chat.ProjectId);
        var bundle=new SessionBundle{Version=1,Mode=w.Mode,Title=chat.Title(),ProjectName=project==null?null:project.Name,Draft=chat.Draft,
            Turns=chat.Turns.Select(Engine.CopyTurn).ToList(),Attachments=CopyFiles(chat.Attachments),Compaction=chat.Compaction,
            Retries=chat.Retries.Select(item=>new RetryItem{Input=Engine.CopyTurn(item.Input),Request=new PendingRequest(),Error="由会话包导入的待重试消息。"}).ToList(),
            Replies=chat.Replies.ToDictionary(pair=>pair.Key,pair=>new ReplySet{Selected=pair.Value.Selected,Alternatives=pair.Value.Alternatives.Select(Engine.CopyTurn).ToList()},StringComparer.Ordinal)};
        return bundle;
    }
    static List<ProjectAttachment> CopyFiles(List<ProjectAttachment> source){return Engine.CopyTurn(new Turn{Attachments=source}).Attachments;}
    IEnumerable<ProjectAttachment> Files() {
        return Attachments.Concat(Turns.SelectMany(t=>t.Attachments)).Concat(Retries.SelectMany(item=>item.Input.Attachments))
            .Concat(Replies.Values.SelectMany(set=>set.Alternatives).SelectMany(turn=>turn.Attachments));
    }
    Dictionary<string,ProjectAttachment> Media() {
        var media=new Dictionary<string,ProjectAttachment>(StringComparer.Ordinal);
        long size=0;
        foreach(var file in Files()) {
            if(file==null||String.IsNullOrWhiteSpace(file.RelativePath))throw Invalid("缺少附件名称");
            if(file.MediaHash==null)continue;
            if(Mode!=Space.Online||file.MediaHash.Length!=64||file.MediaHash.Any(c=>!((c>='0'&&c<='9')||(c>='a'&&c<='f')))||
                file.MediaBytes<1||file.MediaBytes>MediaFiles.MaxBytes||MediaFiles.Mime(file.RelativePath)==null)throw Invalid("媒体信息无效");
            ProjectAttachment known;
            if(media.TryGetValue(file.MediaHash,out known)) {
                if(known.MediaBytes!=file.MediaBytes)throw Invalid("同一媒体快照的大小不一致");
            } else {size+=file.MediaBytes;media.Add(file.MediaHash,file);}
            if(size>MediaLimit||media.Count>2048)throw Invalid("媒体快照超过会话包上限");
        }
        return media;
    }
    static InvalidDataException Invalid(string message){return new InvalidDataException("无法读取会话包。"+message+"。");}

    internal void Write(string path,CancellationToken token) {
        var media=Media();
        string json=Store.Json().Serialize(this);
        if(Encoding.UTF8.GetByteCount(json)>ManifestLimit)throw Invalid("会话正文超过会话包上限");
        string temporary=Store.FileIoPath(Store.TemporarySibling(path));
        path=Store.FileIoPath(path);
        try {
            using(var output=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None)) {
                using(var archive=new ZipArchive(output,ZipArchiveMode.Create,true)) {
                    using(var writer=new StreamWriter(archive.CreateEntry(Manifest).Open(),new UTF8Encoding(false)))writer.Write(json);
                    foreach(var item in media) {
                        token.ThrowIfCancellationRequested();
                        var bytes=Store.LoadMedia(item.Value);
                        using(var entry=archive.CreateEntry(MediaPrefix+item.Key,CompressionLevel.NoCompression).Open())entry.Write(bytes,0,bytes.Length);
                    }
                }
                output.Flush(true);
            }
            token.ThrowIfCancellationRequested();
            if(File.Exists(path))File.Replace(temporary,path,null);else File.Move(temporary,path);
        } finally {if(File.Exists(temporary))File.Delete(temporary);}
    }

    internal static SessionBundle Read(string path,Space mode,CancellationToken token) {
        using(var input=File.OpenRead(Store.FileIoPath(path)))
        using(var zip=new ZipArchive(input,ZipArchiveMode.Read)) {
            if(input.Length>MediaLimit+ManifestLimit||zip.Entries.Count>2049)throw Invalid("归档过大");
            var entries=new Dictionary<string,ZipArchiveEntry>(StringComparer.Ordinal);
            foreach(var entry in zip.Entries) {
                if(entries.ContainsKey(entry.FullName))throw Invalid("归档包含重复名称");
                entries.Add(entry.FullName,entry);
            }
            ZipArchiveEntry manifest;
            if(!entries.TryGetValue(Manifest,out manifest)||manifest.Length<1||manifest.Length>ManifestLimit)throw Invalid("找不到有效的会话清单");
            var bytes=ReadEntry(manifest,(int)manifest.Length);
            var bundle=Store.Json().Deserialize<SessionBundle>(new UTF8Encoding(false,true).GetString(bytes));
            if(bundle==null||bundle.Version!=1||bundle.Mode!=mode)throw Invalid("版本不受支持，或会话包与当前模式不同");
            bundle.Validate();
            var media=bundle.Media();
            if(entries.Count!=media.Count+1)throw Invalid("归档包含无法识别的文件");
            foreach(var file in media) {
                token.ThrowIfCancellationRequested();
                ZipArchiveEntry entry;
                if(!entries.TryGetValue(MediaPrefix+file.Key,out entry)||entry.Length!=file.Value.MediaBytes)throw Invalid("媒体快照缺失或大小不符");
                if(WorkspaceToolProvider.Hash(ReadEntry(entry,(int)entry.Length))!=file.Key)throw Invalid("媒体快照校验失败");
            }
            foreach(var file in media) {
                token.ThrowIfCancellationRequested();
                var entry=entries[MediaPrefix+file.Key];
                Store.SaveMedia(ReadEntry(entry,(int)entry.Length),file.Value);
            }
            return bundle;
        }
    }
    static byte[] ReadEntry(ZipArchiveEntry entry,int length) {
        using(var reader=new BinaryReader(entry.Open())) {
            byte[] bytes=reader.ReadBytes(length);
            if(bytes.Length!=length||reader.BaseStream.ReadByte()!=-1)throw Invalid("归档内容长度不符");
            return bytes;
        }
    }
    void Validate() {
        if(Turns==null||Attachments==null||Retries==null||Replies==null||Turns.Count>100000)throw Invalid("会话结构无效");
        var ids=new HashSet<string>(StringComparer.Ordinal);
        foreach(var turn in Turns)if(!ValidTurn(turn)||!ids.Add(turn.Id))throw Invalid("回合标识或内容无效");
        if(Compaction!=null&&(!ids.Contains(Compaction.ThroughTurn)||String.IsNullOrWhiteSpace(Compaction.Summary)))throw Invalid("压缩摘要缺少有效原回合");
        var versionIds=new HashSet<string>(ids,StringComparer.Ordinal);
        foreach(var group in Replies) {
            var set=group.Value;
            if(!ids.Contains(group.Key)||set==null||set.Alternatives==null||set.Alternatives.Any(turn=>!ValidTurn(turn)))throw Invalid("回复版本缺少有效原回合");
            if(set.Alternatives.Any(turn=>!versionIds.Add(turn.Id)))throw Invalid("回复版本标识重复");
            if(!String.IsNullOrEmpty(set.Selected)&&!set.Alternatives.Any(reply=>reply.Id==set.Selected))throw Invalid("所选回复版本不存在");
        }
        if(Retries.Any(item=>item==null||!ValidTurn(item.Input)))throw Invalid("待重试记录无效");
    }
    static bool ValidTurn(Turn turn){return turn!=null&&!String.IsNullOrWhiteSpace(turn.Id)&&turn.Id.Length<=100&&turn.Attachments!=null;}

    internal Chat CreateChat() {
        foreach(var file in Files()) {
            file.LocalFileId=WorkspaceToolProvider.Hash(Encoding.UTF8.GetBytes(file.Identity()+"\n"+file.RelativePath));
            file.ProjectId=null;file.RelativePath=file.RelativePath.Replace('\\','/').Split('/').Last();
            if(String.IsNullOrWhiteSpace(file.RelativePath)||file.RelativePath.IndexOfAny(Path.GetInvalidFileNameChars())>=0)throw Invalid("附件名称无效");
        }
        foreach(var retry in Retries){retry.Request=new PendingRequest();retry.ChangedFiles=false;retry.Error="由会话包导入的待重试消息。";}
        foreach(var turn in Turns.Concat(Replies.Values.SelectMany(set=>set.Alternatives)).Concat(Retries.Select(item=>item.Input)))turn.Trace=null;
        var chat=new Chat{Mode=Mode,Draft=Draft??"",Attachments=Attachments,Turns=Turns,Retries=Retries,Compaction=Compaction};
        chat.Rename(ContextManager.Excerpt(Title,76));
        chat.Options["permission"]=PermissionMode.ReadOnly.ToString();chat.Options["disable_tools"]=true;
        return chat;
    }
}
public static partial class Store {
    internal static Chat InstallBundle(Workspace w,SessionBundle bundle) {
        if(w.Mode!=bundle.Mode)throw new InvalidDataException("会话包与当前模式不同。");
        lock(StorageGate) {
            var chat=bundle.CreateChat();string previous=w.Active;
            w.Chats.Insert(0,chat);w.Active=chat.Id;
            try {
                foreach(var turn in chat.Turns)AppendEvent(w.Mode,chat.Id,TurnEvent(turn));
                if(chat.Compaction!=null)AppendEvent(w.Mode,chat.Id,new ChatEvent{Type="compaction",Payload=new Dictionary<string,object>{
                    {"through_turn",chat.Compaction.ThroughTurn},{"summary",chat.Compaction.Summary}}});
                foreach(var group in bundle.Replies) {
                    var turn=chat.Turns.Single(item=>item.Id==group.Key);
                    foreach(var reply in group.Value.Alternatives) {
                        var ev=new ChatEvent{Type="reply_version",Payload=new Dictionary<string,object>{{"turn_id",turn.Id},{"reply",reply}}};
                        AppendEvent(w.Mode,chat.Id,ev);ReplayReply(chat,ev);
                    }
                    if(!String.IsNullOrEmpty(group.Value.Selected)) {
                        var ev=new ChatEvent{Type="reply_selected",Payload=new Dictionary<string,object>{{"turn_id",turn.Id},{"selected",group.Value.Selected}}};
                        AppendEvent(w.Mode,chat.Id,ev);ReplayReply(chat,ev);
                    }
                }
                WriteDraft(w.Mode,chat,false);SaveWorkspaceMeta(w);return chat;
            } catch {w.Chats.Remove(chat);w.Active=previous;throw;}
        }
    }
}
}
