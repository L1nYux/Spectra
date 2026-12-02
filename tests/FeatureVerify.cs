using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using L1nyux;

internal static partial class Verify {
    static Type FeatureType(string name){return typeof(Store).Assembly.GetType("L1nyux."+name,true);}
    static void FeatureRegressions(string directory) {
        var root=typeof(Store).GetField("RootOverride",AuditStatic);object previous=root.GetValue(null);
        root.SetValue(null,Path.Combine(directory,"feature-store"));
        try {
            var workspace=Store.Fresh(Space.Online);var chat=workspace.Current();
            workspace.Profile.Model="bundle-primary";workspace.Profile.ProtectedKey=Store.Encrypt("bundle-fixture-key");
            string projectRoot=Path.Combine(directory,"bundle-project");Directory.CreateDirectory(projectRoot);
            var project=workspace.Projects.Add("Bundle fixture",projectRoot);chat.ProjectId=project.Id;
            WorkspaceBuilderTemplate(workspace,project);
            var image=Path.Combine(projectRoot,"capture.png");File.WriteAllBytes(image,new byte[]{83,82,67,1});
            var attachment=ProjectFiles.Read(project,image,true);
            var original=new Turn{User="compare this",Answer="original reply",Model="bundle-primary",Attachments=new List<ProjectAttachment>{attachment}};
            Store.Save(workspace);Store.AppendTurn(workspace,chat,original);
            var alt=new Turn{Answer="alternate reply fixture",Model="bundle-secondary",Input=20,Output=3};
            typeof(Store).GetMethod("RecordReply",AuditStatic).Invoke(null,new object[]{workspace,chat,original,alt,true});
            typeof(Store).GetMethod("SelectReply",AuditStatic).Invoke(null,new object[]{workspace,chat,original,alt.Id,true});
            Check(Engine.Messages(workspace,chat,"continue").Any(message=>message.content==alt.Answer)&&original.Answer=="original reply",
                "selecting a reply version changes the next request without rewriting the original turn");

            chat.Archived=true;chat.TrashedAtUtc=DateTime.UtcNow.ToString("o");
            typeof(Workspace).GetMethod("SelectVisibleChat",AuditInstance).Invoke(workspace,null);Store.Save(workspace);
            var reloaded=Store.Load(Space.Online);var restored=reloaded.Chats.Single(item=>item.Id==chat.Id);
            Check(reloaded.Current().Id!=chat.Id&&restored.Archived&&!String.IsNullOrEmpty(restored.TrashedAtUtc)&&
                Engine.Messages(reloaded,restored,"check").Any(message=>message.content==alt.Answer),
                "archived and trashed sessions, including their selected reply, survive storage reload");
            typeof(Store).GetMethod("ManageStorage",AuditStatic).Invoke(null,new object[]{true,CancellationToken.None});
            Check(File.Exists(Path.Combine(Store.DirectoryFor(Space.Online),"media",attachment.MediaHash)),"cleanup retains media belonging to a session in the trash");

            var packageType=FeatureType("SessionBundle");
            string bundlePath=Path.Combine(directory,"portable.hchat");
            var package=packageType.GetMethod("Capture",AuditStatic).Invoke(null,new object[]{reloaded,restored});
            packageType.GetMethod("Write",AuditInstance).Invoke(package,new object[]{bundlePath,CancellationToken.None});
            Check(new FileInfo(bundlePath).Length>4&&File.ReadAllBytes(bundlePath).Take(2).SequenceEqual(new byte[]{80,75}),"portable export produces a compressed session archive");
            string damaged=Path.Combine(directory,"damaged.hchat");File.Copy(bundlePath,damaged);
            using(var archive=new ZipArchive(File.Open(damaged,FileMode.Open,FileAccess.ReadWrite),ZipArchiveMode.Update))
            using(var stream=archive.GetEntry("media/"+attachment.MediaHash).Open())stream.WriteByte(21);
            var read=packageType.GetMethod("Read",AuditStatic);
            Reject(()=>read.Invoke(null,new object[]{damaged,Space.Online,CancellationToken.None}),"portable import checks the content hash of each bundled media snapshot");
            typeof(Store).GetMethod("PurgeTrashedChat",AuditStatic).Invoke(null,new object[]{reloaded,restored});
            File.WriteAllText(Path.Combine(Store.DirectoryFor(Space.Online),"meta.json"),"{");
            Check(Store.Load(Space.Online).Chats.All(item=>item.Id!=chat.Id),"permanently removed chats stay hidden even after restoring an older index");
            typeof(Store).GetMethod("ManageStorage",AuditStatic).Invoke(null,new object[]{true,CancellationToken.None});
            Check(!File.Exists(Path.Combine(Store.DirectoryFor(Space.Online),"media",attachment.MediaHash)),"maintenance can reclaim the media after the session leaves the trash permanently");
            string fresh=Path.Combine(directory,"bundle-restore");root.SetValue(null,fresh);
            var receiving=Store.Load(Space.Online);
            var portable=read.Invoke(null,new object[]{bundlePath,Space.Online,CancellationToken.None});
            var imported=(Chat)typeof(Store).GetMethod("InstallBundle",AuditStatic).Invoke(null,new object[]{receiving,portable});
            var roundspace=Store.Load(Space.Online);var roundtrip=roundspace.Current();
            Check(imported.Id!=chat.Id&&roundtrip.Turns.Count==1&&roundtrip.Turns[0].Attachments[0].ProjectId==null&&
                Engine.Messages(receiving,imported,"again").Any(message=>message.content==alt.Answer)&&
                Engine.Messages(roundspace,roundtrip,"read").Any(message=>message.content==alt.Answer),
                "session import creates a separate chat and restores its selected version and portable attachment references");
            var bytes=(byte[])typeof(Store).GetMethod("LoadMedia",AuditStatic).Invoke(null,new object[]{roundtrip.Turns[0].Attachments[0]});
            Check(bytes.SequenceEqual(File.ReadAllBytes(image))&&String.IsNullOrEmpty(receiving.Profile.ProtectedKey),"portable import restores media bytes and leaves API credentials with the destination workspace");
            Reject(()=>read.Invoke(null,new object[]{bundlePath,Space.Local,CancellationToken.None}),"session package rejects a destination in the wrong mode");
        } finally {root.SetValue(null,previous);}
    }
    static void WorkspaceBuilderTemplate(Workspace workspace,Project project) {
        workspace.ActivePreset();
        var preset=new ProviderPreset{Name="Boilerplate B",Model="bundle-secondary",Endpoint="https://example.test/v1"};
        workspace.Presets.Add(preset);
        var chosen=new Extension{Enabled=true,Kind="skill",Name="saved skill",Content="chosen template skill",ProjectId=project.Id};
        workspace.Extensions.Add(chosen);workspace.Extensions.Add(new Extension{Enabled=true,Kind="skill",Name="other",Content="another skill excluded by template"});
        var template=new ProjectTemplate{Name="Review fixture",Prompt="template start",Permission=PermissionMode.ReadOnly,
            PresetId=preset.Id,Skills=new[]{project.Id+"\nsaved skill"}};project.Templates.Add(template);
        var draft=(Chat)FeatureType("ProjectTemplates").GetMethod("Create",AuditStatic).Invoke(null,new object[]{workspace,project,template});
        workspace.Chats.Add(draft);
        var snapshot=(Workspace)typeof(Engine).GetMethod("RequestSnapshot",AuditStatic).Invoke(null,new object[]{workspace,draft});
        var prompt=Engine.Messages(snapshot,snapshot.Current(),draft.Draft);
        Check(draft.Draft=="template start"&&(string)draft.Options["permission"]=="ReadOnly"&&snapshot.Profile.Model==preset.Model&&
            workspace.Profile.Model=="bundle-primary"&&prompt.Any(message=>message.content.Contains(chosen.Content))&&
            !prompt.Any(message=>message.content.Contains("another skill excluded")),
            "project template applies draft, model, permissions and selected skills to just the new chat");
    }

    sealed class ComparisonFixture : HttpMessageHandler {
        public readonly TaskCompletionSource<bool> Gate=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly List<string> Bodies=new List<string>();
        public int Count {get{lock(Bodies)return Bodies.Count;}}
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token) {
            string body=await request.Content.ReadAsStringAsync().ConfigureAwait(false);
            lock(Bodies)Bodies.Add(body);
            await Gate.Task.ConfigureAwait(false);token.ThrowIfCancellationRequested();
            string answer=body.Contains("demo-second")?"SECOND reply":"FIRST reply";
            return new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(Frame(new {choices=new[]{new {delta=new {content=answer},finish_reason="stop"}}})+"data: [DONE]\n\n")};
        }
    }
    static void FeaturesUI(string directory) {
        var root=typeof(Store).GetField("RootOverride",AuditStatic);object previous=root.GetValue(null);
        var field=typeof(Engine).GetField("client",AuditStatic);object priorClient=field.GetValue(null);
        root.SetValue(null,Path.Combine(directory,"features-ui-store"));
        var previousContext=SynchronizationContext.Current;SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        MainWindow window=null;var handler=new ComparisonFixture();
        try {
            var source=Store.Fresh(Space.Online);var chat=source.Current();
            var first=source.ActivePreset();first.Model="demo-first";first.Name="模型一";
            var second=new ProviderPreset{Model="demo-second",Name="模型二"};source.Presets.Add(second);
            string folder=Path.Combine(directory,"template-fixture");Directory.CreateDirectory(folder);
            var project=source.Projects.Add("界面功能验证",folder);source.Projects.Selected=project.Id;chat.ProjectId=project.Id;
            chat.CustomTitle="四项功能验收对话";
            Store.Save(source);Store.AppendTurn(source,chat,new Turn{User="same fixture prompt",Answer="initial output",Model=first.Model});
            field.SetValue(null,new HttpClient(handler));
            window=new MainWindow(Store.Load,Store.Save,Space.Online);window.ShowInTaskbar=false;window.Show();Tick();
            Func<Window,string,Button> get=(host,label)=>Tree(host).OfType<Button>().First(b=>Equals(b.Content,label));
            Func<string,Window> shown=text=>Application.Current.Windows.Cast<Window>().FirstOrDefault(item=>item.IsVisible&&item.Title.StartsWith(text,StringComparison.Ordinal));
            Click(get(window,"对比模型"));var compare=shown("对比模型");
            Until(()=>get(compare,"开始对比").IsEnabled);Click(get(compare,"开始对比"));Until(()=>handler.Count==2);
            Click(get(window,"任务"));var tasks=shown("任务中心");
            Check(Tree(tasks).OfType<TextBlock>().Any(text=>text.Text.Contains("对比中")),"task center displays a live comparison across its two model requests");
            Snapshot(tasks,Path.Combine(directory,"features-tasks.png"));
            handler.Gate.TrySetResult(true);
            Until(()=>Tree(compare).OfType<Button>().Count(button=>Equals(button.Content,"使用此版本")&&button.IsEnabled)==2);
            Check(handler.Bodies.All(body=>body.Contains("same fixture prompt")&&!body.Contains("initial output")&&!body.Contains("\"tools\"")),
                "two models receive the same original input without tool execution or the previous answer");
            Snapshot(compare,Path.Combine(directory,"features-compare.png"));
            Until(()=>Tree(tasks).OfType<TextBlock>().Any(text=>text.Text.Contains("已完成")));
            var choose=Tree(compare).OfType<Button>().Where(button=>Equals(button.Content,"使用此版本")).Last();Click(choose);
            Check(Tree(window).OfType<RichTextBox>().Any(box=>new System.Windows.Documents.TextRange(box.Document.ContentStart,box.Document.ContentEnd).Text.Contains("SECOND reply")),
                "using the compared version updates the visible conversation");
            compare.Close();tasks.Close();Tick();

            var history=(StackPanel)((Grid)window.Content).FindName("History");
            Func<Button> row=()=>Tree(history).OfType<Button>().FirstOrDefault(b=>b.Tag is Chat&&((Chat)b.Tag).Id==chat.Id&&b.ContextMenu!=null);
            Action<string> menu=title=>row().ContextMenu.Items.OfType<MenuItem>().Single(item=>Equals(item.Header,title)).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            menu("归档对话");Tick();Check(row()==null,"archiving removes the conversation from the normal sidebar");
            var libraryMethod=typeof(MainWindow).GetMethod("OpenConversationLibrary",AuditInstance);
            libraryMethod.Invoke(window,null);var library=shown("归档与回收站");
            Snapshot(library,Path.Combine(directory,"features-library.png"));
            Click(get(library,"取消归档"));Check(row()!=null,"canceling archive restores the original conversation");
            menu("移至回收站");Tick();Check(row()==null,"deletion puts the conversation in the recoverable trash");
            libraryMethod.Invoke(window,null);library=shown("归档与回收站");
            Tree(library).OfType<ComboBox>().Single().SelectedIndex=1;Tick();Click(get(library,"恢复"));
            Check(row()!=null,"recovering a trashed conversation restores its normal entry");

            typeof(MainWindow).GetMethod("ChooseProjectTemplates",AuditInstance).Invoke(window,null);var templates=shown("项目模板");
            Exception editorFailure=null;
            Dispatcher.CurrentDispatcher.BeginInvoke(new Action(()=>{
                var editor=shown("编辑项目模板");
                try {
                    Tree(editor).OfType<TextBox>().Single(box=>System.Windows.Automation.AutomationProperties.GetName(box)=="模板名称").Text="只读审查";
                    Tree(editor).OfType<TextBox>().Single(box=>System.Windows.Automation.AutomationProperties.GetName(box)=="起始提示词").Text="请先梳理项目结构。";
                    Tree(editor).OfType<ComboBox>().Single(box=>System.Windows.Automation.AutomationProperties.GetName(box)=="工具权限").SelectedIndex=0;
                    Click(get(editor,"保存模板"));
                } catch(Exception error){editorFailure=error;if(editor!=null)editor.Close();}
            }),DispatcherPriority.Background);
            Click(get(templates,"保存新模板"));if(editorFailure!=null)throw editorFailure;
            Snapshot(templates,Path.Combine(directory,"features-templates.png"));Click(get(templates,"新建对话"));
            Check(Tree(window).OfType<TextBox>().Any(box=>System.Windows.Automation.AutomationProperties.GetName(box)=="消息"&&box.Text=="请先梳理项目结构。")&&
                Store.Load(Space.Online).Current().ProjectId==project.Id,"the template editor persists a template and starts a project chat with an editable draft");
        } finally {
            handler.Gate.TrySetResult(true);if(window!=null)window.Close();field.SetValue(null,priorClient);root.SetValue(null,previous);
            SynchronizationContext.SetSynchronizationContext(previousContext);
        }
    }
}
