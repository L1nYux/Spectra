using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace L1nyux {
public sealed partial class MainWindow {
    TabItem BuildComfyTaskTab(Window owner) {
        var tab=new TabItem{Header="ComfyUI"};
        var layout=new DockPanel{Margin=new Thickness(14)};
        var header=new StackPanel{Margin=new Thickness(0,0,0,7)};
        DockPanel.SetDock(header,Dock.Top);layout.Children.Add(header);
        var bar=new WrapPanel();header.Children.Add(bar);
        const string all="全部连接";
        var connections=new ComboBox{MinWidth=142,Margin=new Thickness(0,0,8,4)};Named(connections,"ComfyUI 连接筛选");bar.Children.Add(connections);
        var feedback=Label("",12,TextSecondaryHex());feedback.TextWrapping=TextWrapping.Wrap;header.Children.Add(feedback);
        var rows=new StackPanel();layout.Children.Add(new ScrollViewer{Content=rows,VerticalScrollBarVisibility=ScrollBarVisibility.Auto});
        tab.Content=layout;
        var lifetime=new CancellationTokenSource();var token=lifetime.Token;
        var items=new List<ComfyTaskItem>();
        string currentUrl=null,signature=null;
        bool busy=false,closed=false;
        Func<string> chooseUrl=()=>connections.SelectedItem as string==all?currentUrl:connections.SelectedItem as string;
        Action paint=null;
        Func<ComfyTaskItem,string,bool,Task> refresh=null;
        refresh=async(task,url,browse)=>{
            if(closed||(busy&&!browse&&task==null))return;
            while(busy&&!closed)await Task.Delay(100);
            if(closed)return;
            busy=true;
            if(browse)feedback.Text="正在查询队列和历史…";
            try {
                items=await Task.Run(()=>ComfyTaskStore.Read(),token);
                try {currentUrl=ComfyConfig.Load().Url;}catch(Exception error){currentUrl=null;feedback.Text=error.Message;}
                var options=new[]{all}.Concat(items.Select(item=>item.Url).Concat(new[]{currentUrl}).Where(value=>value!=null).Distinct().OrderBy(value=>value)).ToArray();
                if(!connections.Items.Cast<string>().SequenceEqual(options)) {
                    string selected=connections.SelectedItem as string;
                    connections.ItemsSource=options;connections.SelectedItem=options.Contains(selected)?selected:all;
                }
                paint();
                var active=items.Where(item=>item.Active);
                if(task!=null)active=active.Where(item=>item.Submissions.Any(source=>source.Id==task.Id));
                else if(!browse)active=active.Where(item=>item.PollAfter<=DateTime.UtcNow&&(connections.SelectedItem as string==all||item.Url==chooseUrl()));
                var due=active.OrderBy(item=>item.PollAfter).ToArray();
                string target=url??due.Select(item=>item.Url).FirstOrDefault();
                if(target!=null) {
                    var batch=due.Where(item=>item.Url==target).Take(ComfyTaskStore.QueryBatchSize).ToArray();
                    var result=await ComfyTaskStore.Refresh(target,batch,browse,token);
                    if(!closed) {
                        feedback.Text=browse?"已查询 "+target:"";
                        if(browse)ShowComfyQueue(owner,target,result);
                    }
                }
            } catch(OperationCanceledException) { }
            catch(Exception error) {if(!closed)feedback.Text=error.Message;}
            try {
                if(!closed) {
                    items=await Task.Run(()=>ComfyTaskStore.Read(),token);if(!closed)paint();
                }
            } catch(OperationCanceledException) { }
            catch(Exception error) {if(!closed)feedback.Text=error.Message;}
            finally {busy=false;}
        };
        var query=GhostBtn("查队列和历史",async()=>{
            var url=chooseUrl();if(url!=null)await refresh(null,url,true);
        });query.Margin=new Thickness(0,0,6,4);bar.Children.Add(query);
        var interrupt=GhostBtn("全局中断…",async()=>{
            string url=chooseUrl();if(url==null)return;
            string message=await ComfyTaskAction(url,null,"interrupt",null,null,token);
            await refresh(null,null,false);
            feedback.Text=message;
        });interrupt.Margin=new Thickness(0,0,0,4);bar.Children.Add(interrupt);
        interrupt.ToolTip="停止所选连接上当前执行的任务，包括其他客户端的任务。";
        paint=()=>{
            string filter=connections.SelectedItem as string;
            query.IsEnabled=interrupt.IsEnabled=chooseUrl()!=null;
            var visible=items.Where(item=>filter==null||filter==all||item.Url==filter).ToArray();
            string next=filter+"|"+String.Join("|",visible.Select(item=>item.Key+":"+item.Status.State+":"+item.Status.Detail+":"+
                String.Join(",",item.Submissions.Select(source=>source.Id))));
            if(next==signature)return;
            signature=next;
            rows.Children.Clear();
            foreach(var item in visible) {
                string id=item.Status.PromptId;
                string title=id==null?"提交 "+item.Id.Substring(0,8):"任务 "+ContextManager.Excerpt(id,26);
                var source=String.Join("、",item.Submissions.Select(record=>record.Source).Distinct());
                var project=String.Join("、",item.Submissions.Select(record=>record.ProjectName).Where(value=>!String.IsNullOrEmpty(value)).Distinct());
                string detail=item.Url+" · "+source+(project.Length==0?"":" · "+ContextManager.Excerpt(project,56));
                var actions=new List<Button>{GhostBtn(id==null?"查看详情":"详情与输出",()=>ShowComfyTask(owner,item,token))};
                if(item.Status.State=="confirmation")actions.Insert(0,ChipBtn("查队列和历史",async()=>await refresh(item,item.Url,true)));
                if(item.Status.State=="cancel_requested")actions.Insert(0,ChipBtn("刷新状态",async()=>await refresh(item,item.Url,false)));
                if(item.Status.State=="pending")actions.Insert(0,GhostBtn("取消排队…",async()=>{
                    string message=await ComfyTaskAction(item.Url,item,"cancel",null,null,token);
                    await refresh(item,item.Url,false);
                    feedback.Text=message;
                }));
                AddTaskRow(rows,title,detail,ComfyState(item.Status.State),actions);
            }
            if(visible.Length==0) {
                var empty=Label(items.Count==0?"通过本地、API 或 Gemini 提交的 ComfyUI 任务会出现在这里。":"这个连接暂无已记录任务。",13,TextSecondaryHex());
                empty.TextWrapping=TextWrapping.Wrap;rows.Children.Add(empty);
            }
        };
        var timer=new DispatcherTimer{Interval=TimeSpan.FromSeconds(6)};
        timer.Tick+=async(s,e)=>{if(tab.IsSelected)await refresh(null,null,false);};
        tab.AddHandler(System.Windows.Controls.Primitives.Selector.SelectedEvent,new RoutedEventHandler(async(s,e)=>{
            if(e.OriginalSource==tab){timer.Start();await refresh(null,null,false);}
        }));
        tab.AddHandler(System.Windows.Controls.Primitives.Selector.UnselectedEvent,new RoutedEventHandler((s,e)=>{
            if(e.OriginalSource==tab)timer.Stop();
        }));
        connections.SelectionChanged+=(s,e)=>paint();
        owner.Closed+=(s,e)=>{closed=true;timer.Stop();lifetime.Cancel();lifetime.Dispose();};
        return tab;
    }

    static string ComfyState(string state) {
        switch(state) {
            case "pending":return "排队中";
            case "running":return "运行中";
            case "completed":return "已完成";
            case "failed":return "失败";
            case "cancel_requested":return "已请求取消";
            case "canceled":return "已取消";
            case "disconnected":return "连接中断";
            case "confirmation":return "提交结果待确认";
            case "submitted":return "已提交 · 待查询";
            default:return "状态未知";
        }
    }

    void ShowComfyQueue(Window owner,string url,ComfySnapshot snapshot) {
        var dialog=ComfyDetailWindow(owner,"ComfyUI 队列和历史");
        string queue=String.Join("\n",snapshot.Queue.Select(entry=>ComfyState(entry.State)+"  "+entry.PromptId));
        string history=String.Join("\n",snapshot.History);
        dialog.Content=new TextBox{Margin=new Thickness(15),IsReadOnly=true,TextWrapping=TextWrapping.Wrap,
            VerticalScrollBarVisibility=ScrollBarVisibility.Auto,Text=url+"\n\n当前队列（最多 80 项）\n"+(queue.Length==0?"空":queue)+
            "\n\n最近历史（最多 40 项）\n"+(history.Length==0?"空":history)+"\n\n待确认提交只会关联带有同一提交标记的唯一任务。"};
        dialog.Show();
    }

    Window ComfyDetailWindow(Window owner,string title) {
        var dialog=new Window{Owner=owner,Title=title,Width=540,Height=430,MinWidth=350,MinHeight=260,
            ShowInTaskbar=false,WindowStartupLocation=WindowStartupLocation.CenterOwner};
        UiChrome.ApplyWindowTheme(dialog,darkMode,AccentHex());return dialog;
    }

    void ShowComfyTask(Window owner,ComfyTaskItem task,CancellationToken ownerToken) {
        var dialog=ComfyDetailWindow(owner,"ComfyUI 任务详情");
        var lifetime=CancellationTokenSource.CreateLinkedTokenSource(ownerToken);var token=lifetime.Token;
        dialog.Closed+=(s,e)=>{lifetime.Cancel();lifetime.Dispose();};
        var panel=new StackPanel{Margin=new Thickness(15)};
        var overview=Label(ComfyState(task.Status.State)+" · "+task.Url+"\n"+(task.Status.PromptId??task.Id)+"\n"+
            String.Join("\n",task.Submissions.Select(record=>record.Source+" · "+(record.ProjectName??"未绑定项目")).Distinct()),13,TextHeadingHex());
        overview.TextWrapping=TextWrapping.Wrap;panel.Children.Add(overview);
        if(!String.IsNullOrWhiteSpace(task.Status.Detail))panel.Children.Add(new TextBox{Text=task.Status.Detail,IsReadOnly=true,TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,10,0,0),MaxHeight=150,VerticalScrollBarVisibility=ScrollBarVisibility.Auto});
        var outputs=task.Status.Outputs;
        if(outputs!=null&&outputs.Count>0) {
            var output=new ComboBox{ItemsSource=outputs,DisplayMemberPath="Label",SelectedIndex=0,Margin=new Thickness(0,12,0,5)};
            Named(output,"ComfyUI 输出");panel.Children.Add(output);
            var feedback=Label("",12,TextSecondaryHex());feedback.TextWrapping=TextWrapping.Wrap;
            var image=new Image{MaxHeight=255,Stretch=Stretch.Uniform,HorizontalAlignment=HorizontalAlignment.Left,Margin=new Thickness(0,8,0,0)};
            Named(image,"ComfyUI 图片预览");
            var buttons=new WrapPanel();panel.Children.Add(buttons);
            Button preview=null;
            preview=GhostBtn("预览图片",async()=>{
                var file=output.SelectedItem as ComfyTaskOutput;if(file==null)return;
                preview.IsEnabled=output.IsEnabled=false;feedback.Text="正在读取预览…";image.Source=null;
                try {
                    var provider=new ComfyToolProvider(new ComfyConfig{Url=task.Url});
                    string data=await provider.TaskQueryAsync<string>("task_preview",new {filename=file.Filename,subfolder=file.Subfolder},token);
                    if(token.IsCancellationRequested)return;
                    using(var stream=new MemoryStream(Convert.FromBase64String(data))) {
                        var bitmap=new BitmapImage();bitmap.BeginInit();bitmap.StreamSource=stream;bitmap.CacheOption=BitmapCacheOption.OnLoad;
                        bitmap.DecodePixelWidth=900;bitmap.EndInit();bitmap.Freeze();image.Source=bitmap;
                    }
                    feedback.Text="";
                } catch(OperationCanceledException) { }
                catch(Exception error) {feedback.Text="无法预览此文件。"+error.Message;}
                finally {output.IsEnabled=true;preview.IsEnabled=IsComfyImage(output.SelectedItem as ComfyTaskOutput);}
            });
            buttons.Children.Add(preview);
            var destination=new TextBox{Text=outputs[0].Filename,Margin=new Thickness(0,4,0,5)};
            output.SelectionChanged+=(s,e)=>{
                var file=output.SelectedItem as ComfyTaskOutput;if(file==null)return;
                preview.IsEnabled=IsComfyImage(file);image.Source=null;destination.Text=file.Filename;
            };
            preview.IsEnabled=IsComfyImage(outputs[0]);
            var sources=task.Submissions.Where(record=>!String.IsNullOrEmpty(record.ProjectId))
                .GroupBy(record=>record.Source+"\n"+record.ProjectId)
                .Select(group=>group.OrderBy(record=>String.IsNullOrEmpty(record.ProjectIdentity)).First()).ToArray();
            if(sources.Length>0) {
                var project=new ComboBox{ItemsSource=sources.Select(record=>record.Source+" · "+record.ProjectName+
                    (String.IsNullOrEmpty(record.ProjectIdentity)?" · 待确认目录":"")),
                    SelectedIndex=Array.FindIndex(sources,record=>!String.IsNullOrEmpty(record.ProjectIdentity))};
                Named(project,"保存项目");
                Field(panel,"保存项目",project);Field(panel,"保存为项目内相对路径",destination);
                if(project.SelectedIndex<0)feedback.Text="这条旧记录缺少项目目录标识。请选择本次保存的项目。";
                var save=Btn("保存输出…",async()=>{
                    var file=output.SelectedItem as ComfyTaskOutput;if(file==null||project.SelectedIndex<0)return;
                    feedback.Text=await ComfyTaskAction(task.Url,task,"download",file,destination.Text,token,sources[project.SelectedIndex]);
                });
                save.IsEnabled=project.SelectedIndex>=0;
                project.SelectionChanged+=(s,e)=>{
                    save.IsEnabled=project.SelectedIndex>=0;
                    feedback.Text=save.IsEnabled&&String.IsNullOrEmpty(sources[project.SelectedIndex].ProjectIdentity)
                        ?"请在审批时核对本次保存的项目路径。":"";
                };
                panel.Children.Add(save);
            } else panel.Children.Add(Label("提交时关联项目后，才能保存输出到项目。",12,TextSecondaryHex()));
            panel.Children.Add(feedback);panel.Children.Add(image);
        }
        dialog.Content=new ScrollViewer{Content=panel,VerticalScrollBarVisibility=ScrollBarVisibility.Auto};dialog.Show();
    }

    static bool IsComfyImage(ComfyTaskOutput file) {
        return file!=null&&new[]{".png",".jpg",".jpeg",".gif",".bmp",".webp"}.Contains(Path.GetExtension(file.Filename),StringComparer.OrdinalIgnoreCase);
    }

    Project ResolveComfyProject(ComfySubmission record) {
        if(record==null||String.IsNullOrEmpty(record.ProjectId))return null;
        var book=record.Source=="Gemini"?GeminiProjects:ComfyWorkspace(record.Source).Projects;
        var project=book.Find(record.ProjectId);
        if(project==null||!String.Equals(project.Path,record.ProjectPath,StringComparison.OrdinalIgnoreCase))return null;
        if(!String.IsNullOrEmpty(record.ProjectIdentity)&&ComfyTaskStore.ProjectIdentity(project.Path)!=record.ProjectIdentity)return null;
        return project;
    }
    Workspace ComfyWorkspace(string source) {
        var mode=source=="API"?Space.Online:Space.Local;
        Workspace workspace;return workspaces.TryGetValue(mode,out workspace)?workspace:load(mode);
    }
    PermissionMode ComfyWritePermission(ComfySubmission record) {
        if(record==null)return GeminiPage?PermissionMode.AskBeforeWrite:PermissionFor(Chat);
        if(record.Source=="Gemini")return PermissionMode.AskBeforeWrite;
        var chat=ComfyWorkspace(record.Source).Chats.FirstOrDefault(item=>item.Id==record.ChatId);
        return chat==null?PermissionMode.AskBeforeWrite:PermissionFor(chat);
    }

    async Task<string> ComfyTaskAction(string url,ComfyTaskItem task,string action,ComfyTaskOutput file,string destination,CancellationToken token,ComfySubmission record=null) {
        try {
            record=record??(task==null?null:task.Submissions[0]);
            var permission=ComfyWritePermission(record);
            var project=action=="download"?ResolveComfyProject(record):null;
            bool legacy=project!=null&&String.IsNullOrEmpty(record.ProjectIdentity);
            string projectIdentity=project==null?null:legacy?ComfyTaskStore.ProjectIdentity(project.Path):record.ProjectIdentity;
            if(action=="download"&&projectIdentity==null)return "提交时的项目已不可用，或保存目标的项目目录已变更。";
            var context=new ToolContext {Mode=record!=null&&record.Source=="API"?Space.Online:Space.Local,Permission=permission,
                Project=project==null?null:new Project{Id=project.Id,Name=project.Name,Path=project.Path}};
            context.ApprovalGate=(request,approvalToken)=>{
                var answer=new TaskCompletionSource<ApprovalDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
                request.Summary=action=="interrupt"?"ComfyUI · 全局中断":action=="cancel"?"ComfyUI · 取消排队任务":"ComfyUI · 保存输出";
                request.Detail="连接  "+url+"\n"+(action=="interrupt"?"作用范围  此连接上当前执行的任务，包括其他客户端提交的任务。":
                    "任务  "+task.Status.PromptId+(file==null?"":"\n输出  "+file.Label+"\n保存到  "+project.Name+"\n"+
                    Path.Combine(project.Path,destination)+(legacy?"\n这条旧记录缺少项目目录标识。请确认本次保存目标。":"")));
                OpenApproval(request,decision=>answer.TrySetResult(decision),approvalToken);
                return answer.Task;
            };
            context.BeforeWriteTool=approvalToken=>Dispatcher.InvokeAsync(()=>{
                approvalToken.ThrowIfCancellationRequested();
                if(ComfyWritePermission(record)==PermissionMode.ReadOnly)throw new InvalidOperationException("当前权限为只读。");
                if(action=="download") {
                    var current=ResolveComfyProject(record);
                    if(current==null||ComfyTaskStore.ProjectIdentity(current.Path)!=projectIdentity)
                        throw new InvalidOperationException("保存目标的项目目录已变更。");
                }
            }).Task;
            var registry=new ToolRegistry();registry.Add(new ComfyToolProvider(new ComfyConfig{Url=url},projectIdentity));
            var result=await registry.ExecuteAsync(new ToolCallRequest {Name="comfyui_control",ArgumentsJson=Store.Json().Serialize(new {
                action,prompt_id=task==null?null:task.Status.PromptId,filename=file==null?null:file.Filename,
                subfolder=file==null?null:file.Subfolder??"",destination
            })},context,token);
            if(result.IsError)return result.Content;
            if(action=="cancel") {
                var receipt=Store.Json().Deserialize<Dictionary<string,object>>(result.Content);
                if(receipt==null||WorkspaceToolProvider.Arg(receipt,"status")!="cancel_requested"||
                    WorkspaceToolProvider.Arg(receipt,"prompt_id")!=task.Status.PromptId)
                    return "ComfyUI 未确认收到此任务的取消请求。";
                return WorkspaceToolProvider.Arg(receipt,"warning","已向选定连接请求取消这一排队任务。");
            }
            if(action=="interrupt")return "已向选定连接请求全局中断。";
            return "已保存到项目 / "+destination;
        } catch(OperationCanceledException) {return "操作已停止。";}
        catch(Exception error) {return error.Message;}
    }
}
}
