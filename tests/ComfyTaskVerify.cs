using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using L1nyux;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Map=System.Collections.Generic.Dictionary<string,object>;

internal static partial class Verify {
    static string ComfyTestGraph(string mode) {
        return Store.Json().Serialize(new {action="run",workflow=new Dictionary<string,object>{{"1",new {class_type="TestImage",inputs=new {text=mode}}}}});
    }
    static ToolCallResult ComfyTestCall(string url,ToolContext context,string tool,string arguments) {
        var registry=new ToolRegistry();registry.Add(new ComfyToolProvider(new ComfyConfig{Url=url}));
        using(var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(45)))
            return registry.ExecuteAsync(new ToolCallRequest{Name=tool,ArgumentsJson=arguments},context,timeout.Token).GetAwaiter().GetResult();
    }
    static string ComfyTestId(ToolCallResult result) {
        Check(!result.IsError,"approved submit returns a ComfyUI task ID");
        return (string)Store.Json().Deserialize<Map>(result.Content)["prompt_id"];
    }
    static string ComfyTaskPath() {return Path.Combine(Path.GetDirectoryName(Store.DirectoryFor(Space.Local)),"comfy-tasks","submissions");}
    static Map[] ComfyTaskJournals() {
        return Directory.GetFiles(ComfyTaskPath(),"*.json").Select(path=>Store.Json().Deserialize<Map>(File.ReadAllText(path))).ToArray();
    }
    static object ComfyMember(object value,string property) {
        return value.GetType().GetProperty(property,BindingFlags.Instance|BindingFlags.NonPublic|BindingFlags.Public).GetValue(value,null);
    }
    static object[] ComfyStoredTasks() {
        var store=typeof(Store).Assembly.GetType("L1nyux.ComfyTaskStore");
        return ((IEnumerable)store.GetMethod("Read",BindingFlags.NonPublic|BindingFlags.Static).Invoke(null,null)).Cast<object>().ToArray();
    }
    static object ComfyStoredObservation(string url,string promptId) {
        var item=ComfyStoredTasks().SingleOrDefault(task=>Equals(ComfyMember(task,"Key"),url+"\n"+promptId));
        return item==null?null:item.GetType().GetField("Status",BindingFlags.Instance|BindingFlags.NonPublic).GetValue(item);
    }
    static string ComfyStoredState(string url,string promptId) {
        var observation=ComfyStoredObservation(url,promptId);
        return observation==null?null:(string)ComfyMember(observation,"State");
    }
    static void ComfyWait(Func<bool> done,string title) {
        var watch=Stopwatch.StartNew();
        while(!done()&&watch.Elapsed<TimeSpan.FromSeconds(40)){Tick();Thread.Sleep(20);}
        Check(done(),title);
    }
    static void ComfyTaskChecks(string directory,string url,string alternate,bool live) {
        var project=new Project{Id="comfy-task-project",Name="Comfy task project",Path=Path.Combine(directory,"project")};
        Directory.CreateDirectory(project.Path);
        var local=Store.Fresh(Space.Local);local.Projects.Items.Add(project);
        var online=Store.Fresh(Space.Online);online.Projects.Items.Add(project);
        var ctx=new ToolContext{Mode=Space.Local,Project=project,ChatId=local.Current().Id,ApprovalGate=(a,t)=>
            System.Threading.Tasks.Task.FromResult(new ApprovalDecision{Approved=true})};
        var api=new ToolContext{Mode=Space.Online,Project=project,ChatId=online.Current().Id,ApprovalGate=ctx.ApprovalGate};
        new ComfyConfig{Url=url}.Save();
        if(live) {
            var queue=ComfyTestCall(url,ctx,"comfyui_query","{\"action\":\"queue\"}");
            Check(!queue.IsError,"real local ComfyUI is reachable through the packaged shared adapter");
            var data=Store.Json().Deserialize<Map>(queue.Content);
            if(((IEnumerable)data["running"]).Cast<object>().Any()||((IEnumerable)data["pending"]).Cast<object>().Any()) {
                Console.WriteLine("BLOCKED ComfyUI is busy; no live workflow was submitted.");return;
            }
            var id=ComfyTestId(ComfyTestCall(url,ctx,"comfyui_control",Store.Json().Serialize(new {action="run",workflow=new Dictionary<string,object> {
                {"1",new {class_type="EmptyImage",inputs=new {width=16,height=16,batch_size=1,color=3431318}}},
                {"2",new {class_type="SaveImage",inputs=new {images=new object[]{"1",0},filename_prefix="spectra_task_center_smoke_"+Guid.NewGuid().ToString("N").Substring(0,8)}}}
            }})));
            ComfyTaskWindow(directory,url,id,local,online,true);
            return;
        }
        string completed=ComfyTestId(ComfyTestCall(url,ctx,"comfyui_control",ComfyTestGraph("fixture-complete")));
        string failed=ComfyTestId(ComfyTestCall(url,api,"comfyui_control",ComfyTestGraph("fixture-failure")));
        var ambiguous=ComfyTestCall(url,api,"comfyui_control",ComfyTestGraph("fixture-timeout"));
        Check(ambiguous.IsError&&ambiguous.Content.Contains("confirmation"),"lost POST response is reported as awaiting confirmation");
        string queued=ComfyTestId(ComfyTestCall(url,ctx,"comfyui_control",ComfyTestGraph("fixture-held")));
        string running=ComfyTestId(ComfyTestCall(url,ctx,"comfyui_control",ComfyTestGraph("fixture-running")));
        string confirmable=ComfyTestId(ComfyTestCall(url,ctx,"comfyui_control",ComfyTestGraph("fixture-cancel-history")));
        string other=ComfyTestId(ComfyTestCall(alternate,api,"comfyui_control",ComfyTestGraph("fixture-complete")));
        string localCancel=ComfyTestId(ComfyTestCall(url,ctx,"comfyui_control",ComfyTestGraph("fixture-held")));
        string apiCancel=ComfyTestId(ComfyTestCall(alternate,api,"comfyui_control",ComfyTestGraph("fixture-held")));
        string legacy=ComfyTestId(ComfyTestCall(alternate,api,"comfyui_control",ComfyTestGraph("fixture-complete")));
        var journals=ComfyTaskJournals();
        Check(journals.Length==10&&journals.Any(item=>Equals(item["Source"],"Local"))&&journals.Any(item=>Equals(item["Source"],"API"))&&
            journals.All(item=>Equals(item["ProjectId"],project.Id)&&!String.IsNullOrEmpty(item["ProjectIdentity"] as string)),
            "both native tool routes durably record the connection, source and project directory identity");
        var legacyRecord=journals.Single(item=>Equals(item["Url"],alternate)&&Equals(item["PromptId"],legacy));
        legacyRecord.Remove("ProjectIdentity");
        File.WriteAllText(Path.Combine(ComfyTaskPath(),legacyRecord["Id"]+".json"),Store.Json().Serialize(legacyRecord));
        var duplicate=new Map(journals.First(item=>item.ContainsKey("PromptId")&&Equals(item["PromptId"],completed)&&Equals(item["Url"],url)));
        duplicate["Id"]=Guid.NewGuid().ToString("N");duplicate["Source"]="Gemini";
        duplicate["CreatedUtc"]=DateTime.UtcNow.AddMinutes(1).ToString("o");
        File.WriteAllText(Path.Combine(ComfyTaskPath(),duplicate["Id"]+".json"),Store.Json().Serialize(duplicate));
        Check(other==completed&&ComfyStoredTasks().Length==10,"prompt IDs deduplicate within a connection and stay distinct across connections");
        foreach(var target in new[]{new{Url=url,Context=ctx,Id=localCancel},new{Url=alternate,Context=api,Id=apiCancel}}) {
            var result=ComfyTestCall(target.Url,target.Context,"comfyui_control",Store.Json().Serialize(new {action="cancel",prompt_id=target.Id}));
            Check(!result.IsError&&ComfyStoredState(target.Url,target.Id)=="cancel_requested",
                "the model tool persists its cancellation receipt before any panel query in "+target.Context.Mode);
        }
        new ComfyConfig{Url=alternate}.Save();
        ComfyTaskWindow(directory,url,completed,local,online,false,failed,queued,running,alternate,confirmable,localCancel,apiCancel,legacy);
        using(var child=Process.Start(new ProcessStartInfo(Assembly.GetExecutingAssembly().Location,
            "comfy-task-reopen "+url+" "+completed+" "+running+" "+queued+" "+confirmable){UseShellExecute=false,CreateNoWindow=true})) {
            Check(child.WaitForExit(15000)&&child.ExitCode==0,"fresh process restores previously queried tasks from the persisted records");
        }
    }
    static void ComfyTaskReopen(string url,string id,string running,string queued,string confirmable) {
        Check(ComfyStoredState(url,id)=="completed","persisted completed task is readable after restart");
        Check(ComfyStoredState(url,queued)=="cancel_requested"&&ComfyStoredState(url,confirmable)=="canceled",
            "requested and confirmed cancellation states survive restart");
        var item=ComfyStoredTasks().Single(task=>Equals(ComfyMember(task,"Key"),url+"\n"+running));
        var items=Array.CreateInstance(item.GetType(),1);items.SetValue(item,0);
        var refresh=typeof(Store).Assembly.GetType("L1nyux.ComfyTaskStore").GetMethod("Refresh",BindingFlags.Static|BindingFlags.NonPublic);
        var offline=item.GetType().GetField("Status",BindingFlags.Instance|BindingFlags.NonPublic).GetValue(item);
        var previous=(DateTime)ComfyMember(offline,"CheckedUtc");
        ((Task)refresh.Invoke(null,new object[]{url,items,false,CancellationToken.None})).GetAwaiter().GetResult();
        var updated=ComfyStoredTasks().Single(task=>Equals(ComfyMember(task,"Key"),url+"\n"+running));
        var observation=updated.GetType().GetField("Status",BindingFlags.Instance|BindingFlags.NonPublic).GetValue(updated);
        Check((DateTime)ComfyMember(observation,"CheckedUtc")>previous&&Equals(ComfyMember(observation,"State"),"running"),
            "fresh process can immediately resume querying the original running task");
    }
    static void ComfyTaskWindow(string directory,string url,string completed,Workspace local,Workspace online,bool live,
        string failed=null,string queued=null,string running=null,string alternate=null,string confirmable=null,
        string localCancel=null,string apiCancel=null,string legacy=null) {
        var app=new Application();var window=new MainWindow(mode=>mode==Space.Local?local:online,_=>{});
        var previous=SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(window.Dispatcher));
        try {
            window.Show();Tick();
            typeof(MainWindow).GetMethod("OpenTaskCenter",BindingFlags.Instance|BindingFlags.NonPublic).Invoke(window,null);Tick();
            var center=window.OwnedWindows.Cast<Window>().Single(dialog=>dialog.Title=="任务中心");
            ((TabControl)center.Content).SelectedIndex=1;Tick();
            ComfyWait(()=>ComfyStoredState(url,completed)=="completed","task center queries a completed output on the original connection");
            if(!live) {
                ComfyWait(()=>ComfyStoredState(url,failed)=="failed"&&ComfyStoredState(url,queued)=="pending"&&ComfyStoredState(url,running)=="running"&&
                    ComfyStoredState(url,confirmable)=="pending",
                    "task center displays failed, queued and running jobs");
                ComfyWait(()=>ComfyStoredState(url,"job-3")=="pending"&&ComfyStoredState(alternate,completed)=="completed",
                    "exact timeout match and both connections are queried independently after the settings switch");
                ComfyWait(()=>ComfyFixtureCalls(url,"/history/"+localCancel)>0&&ComfyFixtureCalls(alternate,"/history/"+apiCancel)>0,
                    "automatic polling checks model cancellations on both connections");
                Check(ComfyStoredState(url,localCancel)=="cancel_requested"&&ComfyStoredState(alternate,apiCancel)=="cancel_requested",
                    "missing queue and history entries preserve both model cancellation receipts");
                using(var http=new HttpClient(new HttpClientHandler{UseProxy=false}))
                    http.GetStringAsync(url+"/fixture-start?id="+localCancel).GetAwaiter().GetResult();
                ComfyWait(()=>ComfyStoredState(url,localCancel)=="running","a newer running observation supersedes the cancellation receipt");
                var observed=(DateTime)ComfyMember(ComfyStoredObservation(url,localCancel),"CheckedUtc");
                ComfyWait(()=>(DateTime)ComfyMember(ComfyStoredObservation(url,localCancel),"CheckedUtc")>observed,
                    "a task that started during cancellation continues to be polled automatically");
            }
            ComfyWait(()=>Tree(center).OfType<TextBlock>().Any(label=>label.Text.StartsWith(live?"已完成 · ":"失败 · ",StringComparison.Ordinal)),
                "observed states are rendered in the task center");
            Snapshot(center,Path.Combine(directory,live?"comfy-live.png":"comfy-task-center.png"));
            Func<string,Button> details=id=>Tree(center).OfType<DockPanel>().Single(row=>row.Children.OfType<StackPanel>().Any(copy=>
                copy.Children.OfType<TextBlock>().Any(label=>label.Text=="任务 "+ShortComfyId(id)))).Children.OfType<WrapPanel>().Single()
                .Children.OfType<Button>().Single(btn=>Equals(btn.Content,"详情与输出"));
            var connections=Tree(center).OfType<ComboBox>().Single(control=>System.Windows.Automation.AutomationProperties.GetName(control)=="ComfyUI 连接筛选");
            connections.SelectedItem=url;Tick();
            ComfyWait(()=>Tree(center).OfType<Button>().Any(button=>Equals(button.Content,"详情与输出")),"connection filter renders saved task rows");
            if(!live) {
                Click(details(failed));
                var failure=center.OwnedWindows.Cast<Window>().Single();
                ComfyWait(()=>Tree(failure).OfType<TextBox>().Any(field=>field.Text.Contains("fixture node failed")),"failure details show the server's node error");
                failure.Close();Tick();
                Func<string,string,Button> taskAction=(id,label)=>((WrapPanel)details(id).Parent).Children.OfType<Button>()
                    .Single(button=>Equals(button.Content,label));
                Click(taskAction(queued,"取消排队…"));
                AnswerComfyApproval(window,"允许一次",queued);
                ComfyWait(()=>ComfyStoredState(url,queued)=="cancel_requested"&&Tree(center).OfType<TextBlock>().Any(label=>
                    label.Text.StartsWith("已请求取消 · ",StringComparison.Ordinal)),"queue removal without history preserves the requested cancellation");
                ComfyWait(()=>Tree(center).OfType<TextBlock>().Any(label=>label.Text=="已向选定连接请求取消这一排队任务。")&&
                    ComfyFixtureCalls(url,"/history/"+queued)>0,"the cancellation gets an immediate status check");
                Click(taskAction(confirmable,"取消排队…"));
                AnswerComfyApproval(window,"允许一次",confirmable);
                ComfyWait(()=>ComfyStoredState(url,confirmable)=="canceled"&&ComfyStoredState(url,running)=="running"&&
                    Tree(center).OfType<TextBlock>().Any(label=>label.Text.StartsWith("已取消 · ",StringComparison.Ordinal)),
                    "explicit cancellation history reaches a terminal state and leaves the running task alone");
                int checks=ComfyFixtureCalls(url,"/history/"+queued);
                Click(taskAction(queued,"刷新状态"));
                ComfyWait(()=>ComfyFixtureCalls(url,"/history/"+queued)>checks,"requested cancellation can be checked again manually");
                Check(ComfyStoredState(url,queued)=="cancel_requested","manual refresh without history does not erase the cancellation receipt");
                Click(Tree(center).OfType<Button>().Single(button=>Equals(button.Content,"全局中断…")));
                AnswerComfyApproval(window,"拒绝","其他客户端");
                Check(ComfyStoredState(url,running)=="running","global interrupt requires approval and displays its server-wide scope");
                Click(Tree(center).OfType<Button>().First(button=>Equals(button.Content,"查队列和历史")));
                ComfyWait(()=>center.OwnedWindows.Cast<Window>().Any(dialog=>dialog.Title=="ComfyUI 队列和历史"),"manual query opens the selected connection's queue and history");
                var browser=center.OwnedWindows.Cast<Window>().Single(dialog=>dialog.Title=="ComfyUI 队列和历史");
                var content=(TextBox)browser.Content;
                Check(content.Text.StartsWith(url,StringComparison.Ordinal)&&content.Text.Contains(running)&&content.Text.Contains(completed),
                    "manual query displays queue and history IDs without changing the queue");
                Check(!content.Text.Contains(queued)&&ComfyStoredState(url,queued)=="cancel_requested",
                    "the requested task is absent from both queue and history");
                var pending=ComfyStoredTasks().Single(task=>Equals(ComfyMember(task,"Key"),url+"\n"+queued));
                Check(Equals(ComfyMember(pending,"Active"),true),"requested cancellation stays eligible for background polling");
                browser.Close();
            }
            Click(details(completed));var output=center.OwnedWindows.Cast<Window>().Single();
            Click(Tree(output).OfType<Button>().Single(button=>Equals(button.Content,"预览图片")));
            ComfyWait(()=>Tree(output).OfType<Image>().Any(image=>image.Source!=null),"task center decodes a read-only image preview");
            var filename=Tree(output).OfType<TextBox>().Last().Text;
            string saved=Path.Combine(local.Projects.Items[0].Path,filename);
            var save=Tree(output).OfType<Button>().Single(button=>Equals(button.Content,"保存输出…"));
            Click(save);AnswerComfyApproval(window,"允许一次",filename);
            ComfyWait(()=>File.Exists(saved),"approved output is published in the original project");
            var original=File.ReadAllBytes(saved);
            Click(save);AnswerComfyApproval(window,"允许一次",filename);
            ComfyWait(()=>Tree(output).OfType<TextBlock>().Any(label=>label.Text.Contains("新文件")),"saving an existing output is rejected");
            Check(original.SequenceEqual(File.ReadAllBytes(saved)),"existing output bytes are preserved");
            Snapshot(output,Path.Combine(directory,live?"comfy-live-output.png":"comfy-task-output.png"));
            if(!live) {
                string root=local.Projects.Items[0].Path;
                string originalRoot=Path.Combine(directory,"original-project");
                var destination=Tree(output).OfType<TextBox>().Last();
                destination.Text="changed-after-approval.png";
                int downloads=ComfyFixtureCalls(url,"/view");
                Click(save);
                Directory.Move(root,originalRoot);
                Directory.CreateDirectory(root);
                AnswerComfyApproval(window,"允许一次",Path.Combine(root,destination.Text));
                ComfyWait(()=>Tree(output).OfType<TextBlock>().Any(label=>label.Text.Contains("项目目录已变更")),
                    "replacing the target during approval blocks the download");
                Check(!File.Exists(Path.Combine(root,destination.Text))&&!File.Exists(Path.Combine(originalRoot,destination.Text))&&
                    ComfyFixtureCalls(url,"/view")==downloads,"approval-time replacement leaves both directories untouched");
                destination.Text="changed-before-approval.png";
                Click(save);
                Check(Tree(output).OfType<TextBlock>().Any(label=>label.Text.Contains("项目目录已变更"))&&
                    !window.OwnedWindows.Cast<Window>().Any(dialog=>dialog.Title=="操作审批")&&ComfyFixtureCalls(url,"/view")==downloads,
                    "a previously replaced bound directory is rejected without another approval or download");
                output.Close();

                connections.SelectedItem=alternate;Tick();
                ComfyWait(()=>ComfyStoredState(alternate,legacy)=="completed","legacy task output is available on its original connection");
                Click(details(legacy));
                var legacyWindow=center.OwnedWindows.Cast<Window>().Single();
                var legacyProject=Tree(legacyWindow).OfType<ComboBox>().Single(control=>
                    System.Windows.Automation.AutomationProperties.GetName(control)=="保存项目");
                var legacySave=Tree(legacyWindow).OfType<Button>().Single(button=>Equals(button.Content,"保存输出…"));
                Check(legacyProject.SelectedIndex==-1&&!legacySave.IsEnabled,"legacy tasks require explicit selection of the save project");
                legacyProject.SelectedIndex=0;Tick();
                Tree(legacyWindow).OfType<TextBox>().Last().Text="legacy-output.png";
                Click(legacySave);AnswerComfyApproval(window,"允许一次",Path.Combine(root,"legacy-output.png"));
                ComfyWait(()=>File.Exists(Path.Combine(root,"legacy-output.png")),"legacy output is saved to the explicitly selected and confirmed path");
                legacyWindow.Close();

                const string unreachable="http://127.0.0.1:1";
                var record=new Map(ComfyTaskJournals().First(item=>Equals(item["State"],"submitted")));
                record["Id"]=Guid.NewGuid().ToString("N");record["Url"]=unreachable;record["PromptId"]="fixture-offline";
                File.WriteAllText(Path.Combine(ComfyTaskPath(),record["Id"]+".json"),Store.Json().Serialize(record));
                connections.SelectedIndex=0;
                ComfyWait(()=>ComfyStoredState(unreachable,"fixture-offline")=="disconnected","an unreachable recorded connection shows connection interrupted");
                ComfyWait(()=>Tree(center).OfType<TextBlock>().Any(label=>label.Text.StartsWith("连接中断 · "+unreachable,StringComparison.Ordinal)),
                    "the task center renders the disconnected state beside the original connection");
                center.Width=center.MinWidth;Tick();Snapshot(center,Path.Combine(directory,"comfy-task-center-compact.png"));
            }
        } finally {window.Close();app.Shutdown();SynchronizationContext.SetSynchronizationContext(previous);}
    }
    static int ComfyFixtureCalls(string url,string route) {
        using(var http=new HttpClient(new HttpClientHandler{UseProxy=false}){Timeout=TimeSpan.FromSeconds(5)}) {
            string json=http.GetStringAsync(url+"/fixture-calls").GetAwaiter().GetResult();
            return Store.Json().Deserialize<List<string[]>>(json).Count(call=>call[0]=="GET"&&call[1]==route);
        }
    }
    static string ShortComfyId(string value) {return value.Length<=26?value:value.Substring(0,26)+"…";}
    static void AnswerComfyApproval(Window window,string button,string expected) {
        var approval=window.OwnedWindows.Cast<Window>().Single(dialog=>dialog.Title=="操作审批");
        Check(Tree(approval).OfType<TextBox>().Any(field=>field.Text.Contains(expected)),"approval shows the exact ComfyUI action target or scope");
        Click(Tree(approval).OfType<Button>().Single(item=>Equals(item.Content,button)));
    }
}
