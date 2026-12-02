using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace L1nyux {
public sealed partial class MainWindow {
    void ChooseProjectTemplates() {
        if(GeminiPage||operation!=null)return;
        var project=w.Projects.Find(Chat.ProjectId);
        if(project!=null){OpenProjectTemplates(project);return;}
        if(w.Projects.Items.Count==0){Navigate("online-projects");Notice("登记项目后即可保存模板。");return;}
        ShowPalette("项目模板","选择项目",w.Projects.Items.Select(item=>new PaletteItem(item.Name,"项目",()=>OpenProjectTemplates(item))).ToList());
    }
    void OpenProjectTemplates(Project project) {
        var source=w;
        if(project.Templates==null)project.Templates=new List<ProjectTemplate>();
        var dialog=new Window{Title="项目模板 · "+project.Name,Owner=this,Width=585,Height=460,MinWidth=430,MinHeight=310,
            WindowStartupLocation=WindowStartupLocation.CenterOwner,ShowInTaskbar=false};
        UiChrome.ApplyWindowTheme(dialog,darkMode,AccentHex());
        var layout=new DockPanel{Margin=new Thickness(18)};
        var header=new DockPanel{Margin=new Thickness(0,0,0,12)};DockPanel.SetDock(header,Dock.Top);layout.Children.Add(header);
        var rows=new StackPanel();layout.Children.Add(new ScrollViewer{Content=rows,VerticalScrollBarVisibility=ScrollBarVisibility.Auto});
        Action refresh=null;
        Action<ProjectTemplate,ProjectTemplate> upsert=(previous,next)=>{
            if(source!=w||source.Projects.Find(project.Id)!=project)return;
            var original=project.Templates.ToList();
            if(previous!=null)project.Templates.Remove(previous);
            if(next!=null)project.Templates.Add(next);
            if(!TrySave())project.Templates=original;
            refresh();
        };
        var add=Btn("保存新模板",()=>{
            if(source!=w)return;
            var initial=NewTemplateFor(project);
            var template=EditProjectTemplate(dialog,project,initial);
            if(template!=null)upsert(null,template);
        },true);
        DockPanel.SetDock(add,Dock.Right);header.Children.Add(add);
        var label=Label(project.Name,15,TextHeadingHex());label.VerticalAlignment=VerticalAlignment.Center;label.FontWeight=FontWeights.SemiBold;header.Children.Add(label);
        refresh=()=>{
            rows.Children.Clear();
            if(project.Templates.Count==0)rows.Children.Add(Label("保存模型、权限、Skill 和起始提示词，以便下次从模板新建对话。",13,TextSecondaryHex()));
            foreach(var entry in project.Templates.OrderBy(item=>item.Name).ToArray()) {
                var item=entry;
                var line=new DockPanel{Margin=new Thickness(0,5,0,5)};
                var buttons=new WrapPanel{VerticalAlignment=VerticalAlignment.Center,MaxWidth=215};
                var use=ChipBtn("新建对话",()=>{if(source==w&&StartTemplate(project,item))dialog.Close();});
                var edit=GhostBtn("编辑",()=>{if(source==w){var changed=EditProjectTemplate(dialog,project,item);if(changed!=null)upsert(item,changed);}});
                var remove=GhostBtn("删除模板",()=>{
                    if(MessageBox.Show(dialog,"删除模板「"+item.Name+"」？",dialog.Title,MessageBoxButton.YesNo)==MessageBoxResult.Yes)upsert(item,null);
                });
                foreach(var button in new[]{use,edit,remove}){button.Margin=new Thickness(4,1,0,1);buttons.Children.Add(button);}
                DockPanel.SetDock(buttons,Dock.Right);line.Children.Add(buttons);
                var copy=new StackPanel();var name=Label(item.Name,13,TextHeadingHex());name.FontWeight=FontWeights.SemiBold;copy.Children.Add(name);
                string details=ContextManager.Excerpt(item.Prompt,100);
                if(details.Length>0)copy.Children.Add(Label(details,12,TextSecondaryHex()));
                line.Children.Add(copy);rows.Children.Add(line);rows.Children.Add(new Border{Height=1,Background=Ink(DividerHex())});
            }
        };
        dialog.Activated+=(s,e)=>{if(source!=w||GeminiPage)dialog.Close();else refresh();};
        dialog.Content=layout;refresh();dialog.Show();
    }

    ProjectTemplate NewTemplateFor(Project project) {
        bool same=Chat.ProjectId==project.Id;
        var template=new ProjectTemplate{Prompt=same?Chat.Draft:"",Permission=same?PermissionFor(Chat):PermissionMode.AskBeforeWrite,
            Skills=TemplateSkills(project).Where(e=>!same||ProjectTemplates.UsesSkill(Chat,e)).Select(ProjectTemplates.SkillId).ToArray()};
        if(Local){template.ModelPath=ProjectTemplates.LocalPath(w,Chat);template.ModelName=ProjectTemplates.ModelName(w,Chat);}
        else {var preset=ProjectTemplates.TemplatePreset(w,Chat)??w.ActivePreset();template.PresetId=preset==null?null:preset.Id;}
        return template;
    }
    IEnumerable<Extension> TemplateSkills(Project project) {
        return w.Extensions.Where(item=>item.Enabled&&item.Kind=="skill"&&(String.IsNullOrEmpty(item.ProjectId)||item.ProjectId==project.Id));
    }

    ProjectTemplate EditProjectTemplate(Window owner,Project project,ProjectTemplate initial) {
        var dialog=new Window{Title="编辑项目模板",Owner=owner,Width=545,Height=550,MinWidth=400,MinHeight=350,
            WindowStartupLocation=WindowStartupLocation.CenterOwner,ShowInTaskbar=false};
        UiChrome.ApplyWindowTheme(dialog,darkMode,AccentHex());
        var layout=new DockPanel{Margin=new Thickness(18)};var form=new StackPanel();
        var name=new TextBox{Text=initial.Name??"",MaxLength=64};Field(form,"模板名称",name);
        var connection=new ComboBox();var presets=new[]{new ProviderPreset{Id="",Name="使用当前默认预设"}}
            .Concat(w.Presets.Where(preset=>!String.IsNullOrWhiteSpace(preset.Model))).ToList();
        string fileName=initial.ModelName;
        var path=new TextBox{Text=initial.ModelPath??"",FontFamily=MonoFont};
        if(Local) {
            var select=new DockPanel();var browse=GhostBtn("选择 GGUF…",()=>{
                var picker=new Microsoft.Win32.OpenFileDialog{Filter="GGUF (*.gguf)|*.gguf",CheckFileExists=true};
                if(picker.ShowDialog(dialog)==true){path.Text=picker.FileName;fileName=null;}
            });
            DockPanel.SetDock(browse,Dock.Right);select.Children.Add(browse);select.Children.Add(path);Field(form,"本地模型（留空使用当前默认模型）",select);
        } else {
            connection.ItemsSource=presets.Select(preset=>preset.Id==""?preset.Name:preset.Name+" · "+preset.Model).ToArray();
            connection.SelectedIndex=Math.Max(0,presets.FindIndex(preset=>preset.Id==initial.PresetId));Field(form,"API 预设",connection);
        }
        var permission=new ComboBox{ItemsSource=new[]{"只读","写入前询问","允许项目文件编辑"},SelectedIndex=(int)initial.Permission};
        if(permission.SelectedIndex<0)permission.SelectedIndex=1;
        Field(form,"工具权限",permission);
        var prompt=new TextBox{Text=initial.Prompt??"",MaxLength=65536,AcceptsReturn=true,TextWrapping=TextWrapping.Wrap,
            MinHeight=92,MaxHeight=170,VerticalScrollBarVisibility=ScrollBarVisibility.Auto};Field(form,"起始提示词",prompt);
        var skills=new WrapPanel();var enabled=new HashSet<string>(initial.Skills??new string[0],StringComparer.Ordinal);
        foreach(var skill in TemplateSkills(project))skills.Children.Add(new CheckBox{Content=skill.Name,Tag=ProjectTemplates.SkillId(skill),
            IsChecked=enabled.Contains(ProjectTemplates.SkillId(skill)),Margin=new Thickness(0,3,12,5)});
        if(skills.Children.Count>0)Field(form,"使用这些 Skill",skills);
        var feedback=Label("",12,ErrorHex());form.Children.Add(feedback);
        var buttons=new WrapPanel{HorizontalAlignment=HorizontalAlignment.Right,Margin=new Thickness(0,9,0,0)};
        ProjectTemplate result=null;
        buttons.Children.Add(GhostBtn("取消",()=>dialog.Close()));
        buttons.Children.Add(Btn("保存模板",()=>{
            try {
                string title=name.Text.Trim();
                if(String.IsNullOrWhiteSpace(title)||title.Any(Char.IsControl))throw new ArgumentException("请填写有效的模板名称。");
                if(project.Templates.Any(item=>item.Id!=initial.Id&&String.Equals(item.Name,title,StringComparison.OrdinalIgnoreCase)))throw new ArgumentException("此项目已有同名模板。");
                string modelPath=Local&&!String.IsNullOrWhiteSpace(path.Text)?LocalRuntime.ValidateModel(path.Text):null;
                result=new ProjectTemplate{Id=initial.Id,Name=title,Prompt=prompt.Text,ModelPath=modelPath,
                    ModelName=modelPath==null?null:String.Equals(modelPath,initial.ModelPath,StringComparison.OrdinalIgnoreCase)?fileName??Path.GetFileNameWithoutExtension(modelPath):Path.GetFileNameWithoutExtension(modelPath),
                    PresetId=Local?null:presets[connection.SelectedIndex].Id,Permission=(PermissionMode)permission.SelectedIndex,
                    Skills=skills.Children.OfType<CheckBox>().Where(box=>box.IsChecked==true).Select(box=>(string)box.Tag).ToArray()};
                dialog.Close();
            } catch(Exception error){feedback.Text=Diagnostics.SafeText(error.Message);}
        },true));
        DockPanel.SetDock(buttons,Dock.Bottom);layout.Children.Add(buttons);
        layout.Children.Add(new ScrollViewer{Content=form,VerticalScrollBarVisibility=ScrollBarVisibility.Auto});
        dialog.Content=layout;dialog.Loaded+=(s,e)=>name.Focus();dialog.ShowDialog();return result;
    }

    bool StartTemplate(Project project,ProjectTemplate template) {
        if(operation!=null||GeminiPage||dirty&&!TrySave())return false;
        var chat=ProjectTemplates.Create(w,project,template);
        string previous=w.Active;var projectBefore=w.Projects.Selected;
        w.Chats.Insert(0,chat);w.Active=chat.Id;w.Projects.Selected=project.Id;
        if(!TrySave()){w.Chats.Remove(chat);w.Active=previous;w.Projects.Selected=projectBefore;return false;}
        ReturnToLatestHistory();page="chat";RefreshWorkspaceSearch();Render();
        if(composer!=null){composer.Focus();composer.CaretIndex=composer.Text.Length;}
        return true;
    }

    bool PickPresetForChat(string id) {
        var chat=Chat;string old=w.ActivePresetId;
        var options=new Dictionary<string,object>(chat.Options);
        w.SelectPreset(id);ProjectTemplates.ClearModel(chat);
        if(TrySave())return true;
        chat.Options=options;w.SelectPreset(old);return false;
    }
}
}
