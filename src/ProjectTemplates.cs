using System;
using System.Collections.Generic;
using System.Linq;

namespace L1nyux {
public sealed class ProjectTemplate {
    public string Id {get;set;}
    public string Name {get;set;}
    public string Prompt {get;set;}
    public string PresetId {get;set;}
    public string ModelPath {get;set;}
    public string ModelName {get;set;}
    public PermissionMode Permission {get;set;}
    public string[] Skills {get;set;}
    public ProjectTemplate(){Id=Guid.NewGuid().ToString("N");Skills=new string[0];Permission=PermissionMode.AskBeforeWrite;}
}
internal static class ProjectTemplates {
    const string PresetOption="template_preset",PathOption="template_local_path",NameOption="template_model_name",SkillsOption="template_skills";
    static string Setting(Chat chat,string key){object value;return chat.Options.TryGetValue(key,out value)?value as string:null;}
    internal static string SkillId(Extension skill){return (skill.ProjectId??"")+"\n"+skill.Name;}
    internal static bool UsesSkill(Chat chat,Extension skill) {
        object saved;
        if(!chat.Options.TryGetValue(SkillsOption,out saved))return true;
        var selection=saved as System.Collections.IEnumerable;
        return selection!=null&&selection.Cast<object>().Any(value=>Object.Equals(value,SkillId(skill)));
    }
    internal static bool HasSkillSelection(Chat chat){return chat.Options.ContainsKey(SkillsOption);}
    internal static void ClearSkillSelection(Chat chat){chat.Options.Remove(SkillsOption);}
    internal static ProviderPreset TemplatePreset(Workspace w,Chat chat) {
        if(w.Mode!=Space.Online)return null;
        string id=Setting(chat,PresetOption);
        return String.IsNullOrEmpty(id)||w.Presets==null?null:w.Presets.FirstOrDefault(p=>p.Id==id&&!String.IsNullOrWhiteSpace(p.Model));
    }
    internal static string LocalPath(Workspace w,Chat chat) {return Setting(chat,PathOption)??w.Profile.ModelPath;}
    internal static string ModelName(Workspace w,Chat chat) {
        if(w.Mode==Space.Local)return Setting(chat,NameOption)??w.Profile.Model;
        var preset=TemplatePreset(w,chat);return preset==null?w.Profile.Model:preset.Model;
    }
    internal static void ApplyLocalProfile(Workspace w,Chat chat,Profile target) {
        if(w.Mode!=Space.Local)return;
        string path=Setting(chat,PathOption);
        if(String.IsNullOrEmpty(path))return;
        if(!String.Equals(target.ModelPath,path,StringComparison.OrdinalIgnoreCase)){target.Jailbreak=false;target.JailbreakProfile=null;}
        target.ModelPath=path;target.Model=ModelName(w,chat);
    }
    internal static void ClearModel(Chat chat) {
        chat.Options.Remove(PresetOption);chat.Options.Remove(PathOption);chat.Options.Remove(NameOption);
    }
    internal static Chat Create(Workspace w,Project project,ProjectTemplate template) {
        if(project==null||w.Projects.Find(project.Id)!=project)throw new InvalidOperationException("模板所属的项目已移除。");
        var chat=new Chat{Mode=w.Mode,ProjectId=project.Id,Draft=template.Prompt??""};
        if(w.Mode==Space.Online&&!String.IsNullOrEmpty(template.PresetId))chat.Options[PresetOption]=template.PresetId;
        if(w.Mode==Space.Local&&!String.IsNullOrEmpty(template.ModelPath)) {
            chat.Options[PathOption]=template.ModelPath;chat.Options[NameOption]=template.ModelName;
        }
        chat.Options["permission"]=(Enum.IsDefined(typeof(PermissionMode),template.Permission)?template.Permission:PermissionMode.AskBeforeWrite).ToString();
        chat.Options[SkillsOption]=template.Skills??new string[0];
        return chat;
    }
}
}
