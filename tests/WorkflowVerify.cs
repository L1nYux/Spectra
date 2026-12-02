using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using L1nyux;

internal static partial class Verify {
    static HashSet<string> OneRequestExclusions(Chat chat) {
        return (HashSet<string>)typeof(Chat).GetField("NextRequestExclusions",AuditInstance).GetValue(chat);
    }

    static void WorkflowRegressions(string directory) {
        var rootField=typeof(Store).GetField("RootOverride",AuditStatic);
        object storeRoot=rootField.GetValue(null);rootField.SetValue(null,Path.Combine(directory,"workflow-store"));
        try {
            var space=Store.Fresh(Space.Online);var chat=space.Current();
            var original=new Turn{User="search source",Answer="locate this saved answer"};
            chat.Draft="next draft";Store.Save(space);Store.AppendTurn(space,chat,original);
            string image=Path.Combine(directory,"retry-fixture.png");File.WriteAllBytes(image,new byte[]{1,2,3,4});
            var file=ProjectFiles.Read(null,image,true);
            chat.Pending=new Turn{Id=Guid.NewGuid().ToString("N"),User="original draft",Model="original model",Attachments=new List<ProjectAttachment>{file}};
            var recovery=typeof(Chat).GetProperty("Recovery",AuditInstance);
            recovery.SetValue(chat,Activator.CreateInstance(recovery.PropertyType,true),null);
            Store.SaveChatDraft(space,chat);

            var cold=Store.Load(Space.Online).Current();
            var search=typeof(Store).Assembly.GetType("L1nyux.ConversationSearch",true);
            var source=search.GetMethod("Capture",AuditStatic).Invoke(null,new object[]{cold});
            var sources=Array.CreateInstance(source.GetType(),1);sources.SetValue(source,0);
            var matches=(IDictionary)search.GetMethod("Find",AuditStatic).Invoke(null,new object[]{Space.Online,sources,"saved answer",CancellationToken.None});
            var match=matches[cold.Id];var index=typeof(Chat).GetField("Index",AuditInstance);
            Check(match!=null&&(string)match.GetType().GetField("TurnId",AuditInstance).GetValue(match)==original.Id&&index.GetValue(cold)!=null,
                "background search resolves a saved message without loading the closed chat");

            var retries=typeof(Chat).GetProperty("Retries",AuditInstance);
            var recovered=(IList)retries.GetValue(cold,null);
            Check(cold.Draft=="next draft"&&cold.Pending==null&&recovered.Count==1,
                "restart recovers a pending request independently of the next draft");
            var item=recovered[0];var input=(Turn)item.GetType().GetProperty("Input").GetValue(item,null);
            Check(input.User=="original draft"&&input.Attachments.Single().MediaHash==file.MediaHash,
                "retry recovery preserves the original text and media snapshot");
            cold=(Store.Load(Space.Online)).Current();
            Check(((IList)retries.GetValue(cold,null)).Count==1,"retry recovery is durable and idempotent across another restart");
            typeof(Store).GetMethod("ManageStorage",AuditStatic).Invoke(null,new object[]{true,CancellationToken.None});
            Check(File.Exists(Path.Combine(Store.DirectoryFor(Space.Online),"media",file.MediaHash)),"storage cleanup preserves a media snapshot referenced by a retry");
        } finally {rootField.SetValue(null,storeRoot);}

        var workspace=Store.Fresh(Space.Online);var chatWithContext=workspace.Current();
        var preset=workspace.ActivePreset();preset.Model="compat model";
        preset.Capabilities=new Dictionary<string,string>{{"text","verified"},{"image","no"}};
        var copied=Store.Json().Deserialize<ProviderPreset>(Store.Json().Serialize(preset));
        Check(copied.Capabilities["text"]=="verified"&&copied.Capabilities["image"]=="no","provider capability sources survive preset serialization");
        copied.Model="other model";Check(copied.Capabilities==null,"capability declarations are cleared when the model identity changes");
        var turn=new Turn{Id=Guid.NewGuid().ToString("N"),User="older secret fixture",Answer="older reply"};
        chatWithContext.Turns.Add(turn);
        chatWithContext.Attachments.Add(new ProjectAttachment{LocalFileId="f",RelativePath="context fixture.txt",Content="unique attachment text"});
        var exclusions=OneRequestExclusions(chatWithContext);exclusions.Add("turn:"+turn.Id);exclusions.Add("draft\nfile:file\nf");
        var messages=Engine.Messages(workspace,chatWithContext,"next input");
        Check(messages.Count==1&&messages.Single().content=="next input"&&chatWithContext.Turns.Count==1&&chatWithContext.Attachments.Count==1,
            "per-request context selections exclude the matching turn and file while preserving originals");
        var snapshot=(Workspace)typeof(Engine).GetMethod("RequestSnapshot",AuditStatic).Invoke(null,new object[]{workspace,chatWithContext});
        exclusions.Clear();
        Check(Engine.Messages(snapshot,snapshot.Current(),"next input").Count==1&&Engine.Messages(workspace,chatWithContext,"next input").Count==3,
            "request snapshots retain their selected exclusions independently of future drafts");
        var alternative=new ProviderPreset{Model="alternate model",Endpoint="https://alternative.example.test/v1"};
        var alternateSnapshot=(Workspace)typeof(Engine).GetMethod("RequestSnapshotForPreset",AuditStatic).Invoke(null,new object[]{workspace,chatWithContext,alternative});
        Check(alternateSnapshot.Profile.Model==alternative.Model&&alternateSnapshot.ActivePreset().Endpoint==alternative.Endpoint&&workspace.ActivePreset().Id==preset.Id,
            "using an alternate preset for a retry leaves the active workspace preset unchanged");

        var media=new ProjectAttachment{LocalFileId="camera",RelativePath="fixture.png",MediaHash=new string('a',64),MediaBytes=12};
        var rule=typeof(Engine).Assembly.GetType("L1nyux.ModelCapabilities",true).GetMethod("Conflict",AuditStatic);
        Check(((string)rule.Invoke(null,new object[]{Space.Online,preset,new[]{media},"review"})).Contains("fixture.png"),"model preflight identifies an explicitly incompatible attachment by name");
        preset.Capabilities.Clear();
        Check(rule.Invoke(null,new object[]{Space.Online,preset,new[]{media},"review"})==null,"unknown attachment capabilities remain available for normal sending");
        preset.Protocol="anthropic";media.RelativePath="fixture.wav";
        Check(((string)rule.Invoke(null,new object[]{Space.Online,preset,new[]{media},"review"})).Contains("fixture.wav"),
            "compatibility preflight applies the Anthropic protocol limit without a manual declaration");
    }

    static void TestContextReview(MainWindow window,Workspace workspace,Chat chat,string directory) {
        var fixture=new ProjectAttachment{LocalFileId="preview-file",RelativePath="preview context.txt",Content="hidden-file-probe"};
        chat.Draft="send context preview fixture";chat.Attachments.Add(fixture);
        var render=typeof(MainWindow).GetMethod("Render",AuditInstance,null,Type.EmptyTypes,null);
        typeof(MainWindow).GetMethod("Navigate",AuditInstance).Invoke(window,new object[]{"chat"});Tick();
        string previewTitle="检查本轮上下文";
        var open=Tree(window).OfType<Button>().Single(b=>System.Windows.Automation.AutomationProperties.GetName(b)==previewTitle);
        Exception failure=null;
        Dispatcher.CurrentDispatcher.BeginInvoke(new Action(()=>{
            var dialog=Application.Current.Windows.Cast<Window>().FirstOrDefault(candidate=>candidate.Title==previewTitle);
            try {
                if(dialog==null)throw new InvalidOperationException("Context review did not open.");
                Func<CheckBox> find=()=>Tree(dialog).OfType<CheckBox>().FirstOrDefault(box=>System.Windows.Automation.AutomationProperties.GetName(box)==fixture.RelativePath);
                Until(()=>find()!=null);
                Snapshot(dialog,Path.Combine(directory,"workflow-context.png"));
                var row=find();row.SetCurrentValue(ToggleButton.IsCheckedProperty,false);row.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Until(()=>find()!=null&&find().IsChecked==false&&Tree(dialog).OfType<Button>().Any(b=>Equals(b.Content,"恢复全部")&&b.IsEnabled));
                Click(Tree(dialog).OfType<Button>().Single(b=>Equals(b.Content,"应用到本轮")));
            } catch(Exception error){failure=error;}finally{if(dialog!=null&&dialog.IsVisible)dialog.Close();}
        }),DispatcherPriority.Background);
        Click(open);if(failure!=null)throw failure;
        Check(OneRequestExclusions(chat).Count==1&&chat.Attachments.Contains(fixture),"context review applies a temporary attachment exclusion through the visible checkbox");
        var clientField=typeof(Engine).GetField("client",AuditStatic);object previous=clientField.GetValue(null);
        var gate=new GateRecorder();
        var preset=workspace.ActivePreset();int limit=preset.ContextLimit;
        preset.ContextLimit=256;chat.Options["auto_compaction"]=true;
        var extra=new[]{new Turn{Id=Guid.NewGuid().ToString("N"),User="older message",Answer=new string('a',1300)},
            new Turn{Id=Guid.NewGuid().ToString("N"),User="more history",Answer=new string('b',1300)}};
        chat.Turns.InsertRange(0,extra);
        using(var client=new System.Net.Http.HttpClient(gate)) {
            try {
                clientField.SetValue(null,client);typeof(MainWindow).GetMethod("SendChat",AuditInstance).Invoke(window,null);
                Until(()=>gate.Body!=null);
                Check(!gate.Body.Contains(fixture.Content)&&!gate.Body.Contains(fixture.RelativePath)&&gate.Body.Contains("send context preview fixture"),
                    "the selected attachment is absent from the actual request and automatic compaction does not run first");
                gate.Complete();Until(()=>chat.Pending==null);
                Check(OneRequestExclusions(chat).Count==0&&chat.Attachments.Contains(fixture)&&chat.Turns.Last().Attachments.Count==0,
                    "send consumes the one-time selection and retains the excluded attachment for the next draft");
            } finally {
                clientField.SetValue(null,previous);preset.ContextLimit=limit;chat.Options.Remove("auto_compaction");
                foreach(var turn in extra)chat.Turns.Remove(turn);
            }
        }
        chat.Attachments.Remove(fixture);
        render.Invoke(window,null);Tick();
    }
}
