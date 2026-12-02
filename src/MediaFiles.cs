using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace L1nyux {
internal static class MediaFiles {
    internal const int MaxBytes=16*1024*1024;
    static readonly Dictionary<string,string> types=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase) {
        {".jpg","image/jpeg"},{".jpeg","image/jpeg"},{".png","image/png"},{".gif","image/gif"},{".webp","image/webp"},
        {".mp4","video/mp4"},{".webm","video/webm"},{".mov","video/quicktime"},
        {".mp3","audio/mpeg"},{".wav","audio/wav"},{".pdf","application/pdf"}
    };
    internal static string Mime(string name) {
        string mime;return types.TryGetValue(Path.GetExtension(name),out mime)?mime:null;
    }
    internal static object Part(ProjectAttachment file) {
        string mime=Mime(file.RelativePath);
        if(mime==null)throw new InvalidDataException("附件类型无法识别："+file.RelativePath);
        string data=Convert.ToBase64String(Store.LoadMedia(file));
        if(mime.StartsWith("audio/",StringComparison.Ordinal))return new {type="input_audio",input_audio=new {data=data,format=mime=="audio/wav"?"wav":"mp3"}};
        string url="data:"+mime+";base64,"+data;
        if(mime.StartsWith("image/",StringComparison.Ordinal))return new {type="image_url",image_url=new {url=url}};
        if(mime.StartsWith("video/",StringComparison.Ordinal))return new {type="video_url",video_url=new {url=url}};
        return new {type="file",file=new {filename=Path.GetFileName(file.RelativePath),file_data=url}};
    }
}
public static partial class Store {
    static string MediaPath(string hash) {
        if(hash==null||hash.Length!=64||!hash.All(c=>(c>='0'&&c<='9')||(c>='a'&&c<='f')))throw new InvalidDataException("附件标识无效。");
        string path=Path.Combine(DirectoryFor(Space.Online),"media",hash);
        CheckStoragePath(path);return path;
    }
    internal static void SaveMedia(string source,ProjectAttachment file) {
        byte[] bytes;
        using(var stream=File.OpenRead(source)) {
            if(stream.Length==0||stream.Length>MediaFiles.MaxBytes)throw new InvalidDataException("图片、视频、音频和 PDF 须为非空文件，每个最大 16 MiB。");
            using(var reader=new BinaryReader(stream))bytes=reader.ReadBytes((int)stream.Length);
        }
        SaveMedia(bytes,file);
    }
    internal static void SaveMedia(byte[] bytes,ProjectAttachment file) {
        if(bytes.Length==0||bytes.Length>MediaFiles.MaxBytes)throw new InvalidDataException("媒体大小须在 1 字节至 16 MiB 之间。");
        string hash=WorkspaceToolProvider.Hash(bytes);
        lock(StorageGate) {
            string dest=MediaPath(hash);
            Directory.CreateDirectory(FileIoPath(Path.GetDirectoryName(dest)));
            if(!File.Exists(FileIoPath(dest)))WorkspaceToolProvider.AtomicBytes(dest,bytes);
        }
        file.MediaHash=hash;file.MediaBytes=bytes.Length;
    }
    static void KeepMedia(HashSet<string> used,IEnumerable<ProjectAttachment> attachments) {
        if(attachments!=null)foreach(var a in attachments)if(a!=null&&a.MediaHash!=null)used.Add(a.MediaHash);
    }
    static void KeepEventMedia(HashSet<string> used,ChatEvent ev) {
        object files;
        if(ev.Type=="turn_complete"&&ev.Payload.TryGetValue("Attachments",out files)&&files!=null)
            KeepMedia(used,Json().ConvertToType<List<ProjectAttachment>>(files));
    }
    internal static long CleanMedia() {
        lock(StorageGate) {
            long reclaimed=0;
            foreach(var path in OrphanMedia(RetainedChatIds(Space.Online))) {
                CheckStoragePath(path);long size=new FileInfo(path).Length;
                File.Delete(path);reclaimed+=size;
            }
            return reclaimed;
        }
    }
    static IEnumerable<string> OrphanMedia(HashSet<string> ids) {
        string root=DirectoryFor(Space.Online),directory=Path.Combine(root,"media");
        if(!Directory.Exists(directory))yield break;
        CheckStoragePath(directory);
        if(!File.Exists(Path.Combine(root,"meta.json"))&&File.Exists(Path.Combine(root,"workspace.json")))yield break;
        var candidates=Directory.EnumerateFiles(directory).Where(path=>IsHexName(Path.GetFileName(path),64)).ToArray();
        if(candidates.Length==0)yield break;
        var used=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var id in ids) {
            foreach(string suffix in new[]{".meta.json",".meta.json.bak"}) {
                string path=ChatPath(Space.Online,id,suffix);
                if(!File.Exists(path))continue;
                var draft=Json().Deserialize<ChatDraft>(File.ReadAllText(path));
                KeepMedia(used,draft.Attachments);
                if(draft.Pending!=null)KeepMedia(used,draft.Pending.Attachments);
                if(draft.Retries!=null)foreach(var item in draft.Retries)if(item!=null&&item.Input!=null)KeepMedia(used,item.Input.Attachments);
            }
            string events=ChatPath(Space.Online,id,".events.jsonl");
            if(File.Exists(events))foreach(var ev in ReadEvents(events).Events)KeepEventMedia(used,ev);
        }
        foreach(var path in candidates)if(!used.Contains(Path.GetFileName(path)))yield return path;
    }
    internal static byte[] LoadMedia(ProjectAttachment file) {
        string path=FileIoPath(MediaPath(file.MediaHash));
        if(!File.Exists(path))throw new InvalidDataException("找不到附件快照："+file.RelativePath+"。请重新添加文件。");
        using(var stream=File.OpenRead(path)) {
            CheckStorageHandle(stream);
            if(stream.Length!=file.MediaBytes||stream.Length==0||stream.Length>MediaFiles.MaxBytes)throw new InvalidDataException("附件快照大小无效："+file.RelativePath);
            using(var reader=new BinaryReader(stream)) {
                var bytes=reader.ReadBytes((int)stream.Length);
                if(WorkspaceToolProvider.Hash(bytes)!=file.MediaHash)throw new InvalidDataException("附件快照校验失败："+file.RelativePath);
                return bytes;
            }
        }
    }
}
}
