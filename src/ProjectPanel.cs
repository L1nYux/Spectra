using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace L1nyux {
public sealed partial class MainWindow {
    ProjectBook geminiProjects;
    ProjectBook GeminiProjects {
        get {
            if(geminiProjects==null)geminiProjects=GeminiRuntime.LoadProjects();
            return geminiProjects;
        }
    }
    bool GeminiPage { get {return page=="gemini" || page=="gemini-projects" || page=="gemini-storage";} }

    void RememberProjects(bool forGemini) {
        if(forGemini) {
            if(gemini!=null && gemini.Running)gemini.SetProjects(GeminiProjects);
            else GeminiRuntime.SaveProjects(GeminiProjects);
        } else {dirty=true;TrySave();}
    }

    ComboBox ProjectPicker(ProjectBook book,string selected,Action<Project> set,bool allowEmpty) {
        var options=new List<Project>(book.Items);
        if(allowEmpty || options.Count==0)options.Insert(0,new Project {Name="未选择项目"});
        var control=new ComboBox {
            ItemsSource=options,DisplayMemberPath="Name",MinWidth=130,MaxWidth=250,MinHeight=28,
            Padding=new Thickness(9,3,9,3),FontSize=12.5,
            SelectedItem=options.FirstOrDefault(p=>p.Id==selected)
        };
        Named(control,"当前对话工作区");
        control.SelectionChanged+=(s,e)=>{
            var p=control.SelectedItem as Project;
            if(p!=null)set(p.Id==null?null:p);
        };
        return control;
    }

    void SelectGeminiProject(Project project) {
        var book=GeminiProjects;
        var prior=book.Selected;
        book.Selected=project==null?null:project.Id;
        try {RememberProjects(true);}
        catch(Exception e) {book.Selected=prior;MessageBox.Show(this,e.Message,Title);}
        Render();
    }

    void AddProjectComposerControls(Panel actions,StackPanel parent) {
        var selector=ProjectPicker(w.Projects,Chat.ProjectId,selected=>{
            string id=selected==null?null:selected.Id;
            if(Chat.ProjectId==id)return;
            Chat.ChangeProject(id);w.Projects.Selected=id;
            RememberProjects(false);Render();
        },true);
        selector.Margin=new Thickness(0,2,6,2);
        actions.Children.Add(selector);

        if(Chat.Attachments.Count==0)return;
        var tray=new WrapPanel {Margin=new Thickness(0,0,0,8)};
        parent.Children.Insert(0,tray);
        foreach(var file in Chat.Attachments) {
            var remove=ChipBtn(file.RelativePath+"  ×",()=>{Chat.Attachments.Remove(file);Changed(true);Render();});
            remove.MaxWidth=240;remove.HorizontalContentAlignment=HorizontalAlignment.Stretch;
            var row=new DockPanel();var icon=VectorIcon("M2,1 H9 L13,5 V15 H2 Z M9,1 V5 H13",AccentTextHex(),12);icon.Margin=new Thickness(0,0,5,0);DockPanel.SetDock(icon,Dock.Left);row.Children.Add(icon);
            var close=VectorIcon("M2,2 L10,10 M10,2 L2,10",AccentTextHex(),10);close.Margin=new Thickness(6,0,0,0);DockPanel.SetDock(close,Dock.Right);row.Children.Add(close);
            row.Children.Add(new TextBlock {Text=file.RelativePath,TextTrimming=TextTrimming.CharacterEllipsis,FontSize=12});remove.Content=row;
            remove.Margin=new Thickness(0,0,6,4);remove.ToolTip=file.ProjectId==null?"移除文件 · "+file.RelativePath:"移除工程文件";
            Named(remove,"移除附件 · "+file.RelativePath);
            remove.Background=Ink(AccentTintHex());remove.BorderBrush=Ink(AccentBorderHex());remove.Foreground=Ink(AccentTextHex());
            tray.Children.Add(remove);
        }
    }

    void AttachFiles(Project project) {
        const int maxFiles=L1nyux.Chat.MaxAttachments;
        if(Chat.Attachments.Count>=maxFiles){Notice("每条消息最多可添加 4 个文件。");return;}
        var dialog=new Microsoft.Win32.OpenFileDialog {
            Title=(project==null?"添加文件":"添加工程文件")+(Local?"（UTF-8 文本，最大 64 KiB）":"（文本 64 KiB，媒体和 PDF 16 MiB）"),
            Filter=Local?"所有文件|*.*":"所有文件|*.*|图片|*.jpg;*.jpeg;*.png;*.gif;*.webp|视频|*.mp4;*.webm;*.mov|音频|*.mp3;*.wav|PDF|*.pdf",
            CheckFileExists=true,Multiselect=true,RestoreDirectory=true
        };
        if(project!=null)dialog.InitialDirectory=project.Path;
        if(dialog.ShowDialog(this)!=true)return;
        AttachPaths(project,dialog.FileNames);
    }

    void AttachPaths(Project project,IEnumerable<string> paths) {
        const int maxFiles=L1nyux.Chat.MaxAttachments;
        var added=new List<ProjectAttachment>();
        try {
            var seen=new HashSet<string>(Chat.Attachments.Select(a=>a.Identity()),StringComparer.OrdinalIgnoreCase);
            foreach(var path in paths) {
                var file=ProjectFiles.Read(project,path,!Local);
                if(!seen.Add(file.Identity()))continue;
                if(seen.Count>maxFiles){Notice("每条消息最多可添加 4 个文件，请重新选择。");return;}
                added.Add(file);
            }
        } catch(Exception e){Notice("无法添加所选文件。"+e.Message);return;}
        if(added.Count==0){Notice("所选文件已经添加。");return;}
        Chat.Attachments.AddRange(added);Changed(true);Render();composer.Focus();
    }

    void AttachDroppedPaths(IEnumerable<string> paths) {
        var list=(paths??Enumerable.Empty<string>()).ToArray();
        var files=list.Where(p=>!Directory.Exists(p)).ToArray();
        if(files.Length==0) {
            if(list.Any(Directory.Exists))Notice("仅支持拖入文件，暂不支持文件夹。");
            return;
        }
        var project=w.Projects.Find(Chat.ProjectId);
        string prefix=null;
        if(project!=null) {
            try {prefix=GeminiRuntime.ValidateProject(project.Path).TrimEnd('\\')+"\\";}
            catch(Exception){project=null;}
        }
        const int maxFiles=L1nyux.Chat.MaxAttachments;
        var added=new List<ProjectAttachment>();
        try {
            var seen=new HashSet<string>(Chat.Attachments.Select(a=>a.Identity()),StringComparer.OrdinalIgnoreCase);
            foreach(var path in files) {
                string full=LocalRuntime.ValidateLocalPath(path);
                Project scope=prefix!=null&&full.StartsWith(prefix,StringComparison.OrdinalIgnoreCase)?project:null;
                var file=ProjectFiles.Read(scope,full,!Local);
                if(!seen.Add(file.Identity()))continue;
                if(seen.Count>maxFiles){Notice("每条消息最多可添加 4 个文件，请重新选择。");return;}
                added.Add(file);
            }
        } catch(Exception e){Notice("无法添加所选文件。"+e.Message);return;}
        if(added.Count==0){Notice("所选文件已经添加。");return;}
        Chat.Attachments.AddRange(added);Changed(true);Render();composer.Focus();
    }

    void EnableAttachmentInput(TextBox input,Border card) {
        card.AllowDrop=true;input.AllowDrop=true;
        DragEventHandler drag=(s,e)=>{
            if(!e.Data.GetDataPresent(DataFormats.FileDrop))return;
            card.BorderBrush=Ink(AccentTextHex());
            e.Effects=(e.AllowedEffects&DragDropEffects.Copy);e.Handled=true;
        };
        card.PreviewDragEnter+=drag;card.PreviewDragOver+=drag;
        card.DragLeave+=(s,e)=>{
            card.BorderBrush=Ink(card.IsKeyboardFocusWithin?AccentTextHex():T("#CBD4CD","#3A4045"));
        };
        card.PreviewDrop+=(s,e)=>{
            card.BorderBrush=Ink(card.IsKeyboardFocusWithin?AccentTextHex():T("#CBD4CD","#3A4045"));
            if(!e.Data.GetDataPresent(DataFormats.FileDrop))return;
            e.Handled=true;
            var files=e.Data.GetData(DataFormats.FileDrop) as string[];
            if(files!=null)AttachDroppedPaths(files);
        };
        DataObject.AddPastingHandler(input,(s,e)=>{
            try {
                if(Clipboard.ContainsText())return;
                if(Clipboard.ContainsImage()) {
                    e.CancelCommand();
                    AttachClipboardImage(Clipboard.GetImage());
                } else if(Clipboard.ContainsFileDropList()) {
                    e.CancelCommand();
                    var dropped=Clipboard.GetFileDropList();
                    if(dropped!=null)AttachDroppedPaths(dropped.Cast<string>());
                }
            }catch(Exception error){Notice("无法粘贴附件。"+error.Message);}
        });
    }

    void AttachClipboardImage(System.Windows.Media.Imaging.BitmapSource bitmap) {
        if(Local){Notice("本地模式仅支持文本附件。");return;}
        if(Chat.Attachments.Count>=L1nyux.Chat.MaxAttachments){Notice("每条消息最多可添加 4 个文件。");return;}
        if(bitmap==null)throw new InvalidDataException("剪贴板图片格式无法读取。");
        if((long)bitmap.PixelWidth*bitmap.PixelHeight>32000000)throw new InvalidDataException("图片像素数超过 3200 万。");
        var encoder=new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
        var file=new ProjectAttachment {RelativePath="剪贴板图片-"+DateTime.Now.ToString("HHmmss")+".png"};
        using(var buffer=new MemoryStream()) {
            encoder.Save(buffer);
            if(buffer.Length>MediaFiles.MaxBytes)throw new InvalidDataException("图片超过 16 MiB。");
            Store.SaveMedia(buffer.ToArray(),file);
        }
        file.LocalFileId="clipboard-"+file.MediaHash;
        if(Chat.Attachments.Any(a=>a.Identity()==file.Identity())){Notice("该图片已经添加。");return;}
        Chat.Attachments.Add(file);Changed(true);Render();composer.Focus();
    }

    void RenderProjectManager(bool forGemini) {
        var panel=PanelPage("项目管理",forGemini?"登记本机工程目录，并在 Gemini 网页桥接页按需切换共享范围。":"登记本机工程目录，在对应 API 对话里选择工作区并按需添加文本文件。",forGemini?"gemini":"chat");
        var book=forGemini?GeminiProjects:w.Projects;
        var feedback=Label("",13,ErrorHex());

        // Card 1: Add new project
        var addStack=new StackPanel();
        CardHeading(addStack,"登记新项目","仅支持本机磁盘上的具体工程文件夹；系统目录与 Harness 数据目录受保护无法登记。");

        var name=new TextBox();
        Field(addStack,"项目名称",name);
        var path=new TextBox {FontFamily=MonoFont};
        var dirRow=new DockPanel();
        var browse=Btn("浏览…",()=>{
            var folder=ChooseFolder(path.Text,"选择项目目录");
            if(folder==null)return;
            path.Text=folder;if(name.Text.Trim()=="")name.Text=Path.GetFileName(folder.TrimEnd('\\'));
        });
        browse.Margin=new Thickness(8,0,0,0);DockPanel.SetDock(browse,Dock.Right);dirRow.Children.Add(browse);dirRow.Children.Add(path);
        Field(addStack,"项目目录",dirRow);Named(path,"项目目录路径");

        var add=Btn("添加项目",()=>{
            try {
                var project=book.Add(name.Text,path.Text);
                if(book.Selected==null)book.Selected=project.Id;
                if(!forGemini && Chat.ProjectId==null)Chat.ProjectId=project.Id;
                RememberProjects(forGemini);Render();
            } catch(Exception e){feedback.Foreground=Ink(ErrorHex());feedback.Text=e.Message;}
        },true);
        add.HorizontalAlignment=HorizontalAlignment.Left;add.Padding=new Thickness(16,7,16,7);
        addStack.Children.Add(add);
        panel.Children.Add(Card(addStack));

        feedback.Margin=new Thickness(0,0,0,12);
        panel.Children.Add(feedback);

        // Card 2: Existing projects
        var listStack=new StackPanel();
        var head=new DockPanel {Margin=new Thickness(0,0,0,12)};
        var countPill=new Border {
            Background=Ink(AccentTintHex()),BorderBrush=Ink(AccentBorderHex()),BorderThickness=new Thickness(1),
            CornerRadius=new CornerRadius(10),Padding=new Thickness(9,2,9,2),VerticalAlignment=VerticalAlignment.Center,
            Child=Label(book.Items.Count+" 个项目",12,AccentTextHex())
        };
        DockPanel.SetDock(countPill,Dock.Right);head.Children.Add(countPill);
        var h=Label("已登记的项目",16,TextHeadingHex());h.FontWeight=FontWeights.SemiBold;head.Children.Add(h);
        listStack.Children.Add(head);

        if(book.Items.Count==0) {
            listStack.Children.Add(Label("尚未登记任何项目，请在上方填写名称和工程目录。",13,TextMutedHex()));
        } else {
            var items=book.Items.ToArray();
            for(int i=0;i<items.Length;i++) {
                var item=items[i];
                if(i>0) listStack.Children.Add(new Border {Height=1,Background=Ink(DividerHex()),Margin=new Thickness(0,12,0,12)});

                var row=new DockPanel {Margin=new Thickness(0,0,0,5)};
                var edit=new TextBox {Text=item.Name,Margin=new Thickness(0,0,8,0)};
                var rename=Btn("保存名称",()=>{
                    try {book.Rename(item,edit.Text);RememberProjects(forGemini);Render();}
                    catch(Exception e){feedback.Foreground=Ink(ErrorHex());feedback.Text=e.Message;}
                });
                var remove=Btn("移除",()=>{
                    book.Items.Remove(item);
                    if(book.Selected==item.Id)book.Selected=null;
                    if(!forGemini)foreach(var chat in w.Chats.Where(c=>c.ProjectId==item.Id))chat.ChangeProject(null);
                    try {RememberProjects(forGemini);Render();}
                    catch(Exception e){feedback.Foreground=Ink(ErrorHex());feedback.Text=e.Message;}
                });
                remove.ToolTip="从项目列表移除";
                remove.Margin=new Thickness(8,0,0,0);DockPanel.SetDock(remove,Dock.Right);row.Children.Add(remove);
                DockPanel.SetDock(rename,Dock.Right);row.Children.Add(rename);row.Children.Add(edit);
                listStack.Children.Add(row);

                var pathLabel=Label(item.Path,12,TextSecondaryHex());pathLabel.FontFamily=MonoFont;
                listStack.Children.Add(pathLabel);
                if(!forGemini){var templates=GhostBtn("项目模板",()=>OpenProjectTemplates(item));templates.HorizontalAlignment=HorizontalAlignment.Left;listStack.Children.Add(templates);}
            }
        }
        panel.Children.Add(Card(listStack));
    }
}
}
