using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace L1nyux {
public sealed class Project {
    public string Id {get;set;}
    public string Name {get;set;}
    public string Path {get;set;}
    public string CreatedAtUtc {get;set;}
    public List<ProjectTemplate> Templates {get;set;}
    public Project(){Templates=new List<ProjectTemplate>();}
}
public sealed class ProjectBook {
    public List<Project> Items {get;set;}
    public string Selected {get;set;}
    public ProjectBook(){Items=new List<Project>();}
    public Project Find(string id){return Items.FirstOrDefault(p=>p.Id==id);}
    public Project Add(string name,string path) {
        name=(name??"").Trim();
        if(name.Length==0 || name.Length>72 || name.Any(Char.IsControl))throw new ArgumentException("请填写 1 到 72 个字符的项目名称。");
        path=GeminiRuntime.ValidateProject(path);
        if(Items.Any(p=>String.Equals(p.Path,path,StringComparison.OrdinalIgnoreCase)))throw new InvalidOperationException("该目录已登记。");
        if(Items.Any(p=>String.Equals(p.Name,name,StringComparison.OrdinalIgnoreCase)))throw new InvalidOperationException("项目名称已存在。");
        var project=new Project {Id=Guid.NewGuid().ToString("N"),Name=name,Path=path,CreatedAtUtc=DateTime.UtcNow.ToString("o")};
        Items.Add(project);
        return project;
    }
    public void Rename(Project project,string name) {
        name=(name??"").Trim();
        if(name.Length==0 || name.Length>72 || name.Any(Char.IsControl))throw new ArgumentException("请填写 1 到 72 个字符的项目名称。");
        if(Items.Any(p=>p.Id!=project.Id && String.Equals(p.Name,name,StringComparison.OrdinalIgnoreCase)))throw new InvalidOperationException("项目名称已存在。");
        project.Name=name;
    }
}
public sealed class ProjectAttachment {
    public string ProjectId {get;set;}
    public string LocalFileId {get;set;}
    public string RelativePath {get;set;}
    public string Content {get;set;}
    public string MediaHash {get;set;}
    public int MediaBytes {get;set;}
    internal bool InScope(string projectId) {
        return String.IsNullOrEmpty(ProjectId) ? !String.IsNullOrEmpty(LocalFileId) : ProjectId==projectId;
    }
    internal string Identity() {
        return String.IsNullOrEmpty(ProjectId) ? "file\n"+LocalFileId : ProjectId+"\n"+RelativePath;
    }
}
public static class ProjectFiles {
    const int MaxFile=64*1024;
    static readonly string[] restricted={".key",".pem",".pfx",".p12",".ppk",".kdbx",".p7b"};
    public static ProjectAttachment Read(Project project,string absolutePath,bool allowMedia=false) {
        string path=LocalRuntime.ValidateLocalPath(absolutePath);
        string prefix=project==null ? Path.GetPathRoot(path) : GeminiRuntime.ValidateProject(project.Path).TrimEnd('\\')+"\\";
        if(!path.StartsWith(prefix,StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("请选择所选项目内的文件。");
        string relative=path.Substring(prefix.Length);
        if(relative.Split('\\').Any(s=>s.StartsWith(".") || s.StartsWith("credentials",StringComparison.OrdinalIgnoreCase) ||
            s.StartsWith("id_rsa",StringComparison.OrdinalIgnoreCase) || s.StartsWith("id_ed25519",StringComparison.OrdinalIgnoreCase) ||
            s.StartsWith("secrets",StringComparison.OrdinalIgnoreCase)) || restricted.Contains(Path.GetExtension(path),StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException("隐藏文件和凭证文件不可添加。");
        var attachment=project==null ? new ProjectAttachment {RelativePath=Path.GetFileName(path),
            LocalFileId=WorkspaceToolProvider.Hash(System.Text.Encoding.UTF8.GetBytes(path.ToUpperInvariant()))}
            : new ProjectAttachment {ProjectId=project.Id,RelativePath=relative.Replace('\\','/')};
        if(MediaFiles.Mime(path)!=null) {
            if(!allowMedia)throw new InvalidOperationException("本地模式仅支持 UTF-8 文本。请在联网模式或 Gemini 模式添加媒体文件。");
            Store.SaveMedia(path,attachment);
            return attachment;
        }
        var data=new byte[MaxFile+1];int count=0;
        using(var stream=File.OpenRead(path)) {
            int read;
            while(count<data.Length && (read=stream.Read(data,count,data.Length-count))>0)count+=read;
        }
        if(count>MaxFile || Array.IndexOf(data,(byte)0,0,count)>=0)throw new InvalidOperationException("仅支持 64 KiB 以内的 UTF-8 文本。");
        string text;
        try {text=new System.Text.UTF8Encoding(false,true).GetString(data,0,count).TrimStart('\uFEFF');}
        catch(System.Text.DecoderFallbackException){throw new InvalidOperationException("仅支持 64 KiB 以内的 UTF-8 文本。");}
        attachment.Content=text;
        return attachment;
    }
}
}
