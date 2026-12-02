using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using L1nyux;

internal static partial class Verify {
    const BindingFlags AuditStatic=BindingFlags.NonPublic|BindingFlags.Static;
    const BindingFlags AuditInstance=BindingFlags.NonPublic|BindingFlags.Instance;

    static void WriteGgufHeader(string path,string architecture) {
        using(var writer=new BinaryWriter(File.Create(path))) {
            writer.Write(Encoding.ASCII.GetBytes("GGUF"));
            writer.Write(3u);writer.Write(1ul);writer.Write(2ul);
            var arrayKey=Encoding.ASCII.GetBytes("unrelated.array");
            writer.Write((ulong)arrayKey.Length);writer.Write(arrayKey);
            writer.Write(9u);writer.Write(4u);writer.Write(2ul);writer.Write(1u);writer.Write(2u);
            var key=Encoding.ASCII.GetBytes("general.architecture");
            var value=Encoding.ASCII.GetBytes(architecture);
            writer.Write((ulong)key.Length);writer.Write(key);writer.Write(8u);
            writer.Write((ulong)value.Length);writer.Write(value);
        }
    }

    static void BackupRecovery(string root) {
        var workspace=Store.Fresh(Space.Online);
        var original=workspace.Current();
        Store.Save(workspace);
        Store.AppendTurn(workspace,original,new Turn {User="old",Answer="old answer"});
        workspace.NewChat();
        var newer=workspace.Current();
        newer.Draft="new draft";
        Store.Save(workspace);
        string meta=Path.Combine(Store.DirectoryFor(Space.Online),"meta.json");
        string backup=meta+".bak";
        string backupText=File.ReadAllText(backup);
        Check(!backupText.Contains(newer.Id),"recovery fixture has a backup older than the next chat index entry");
        File.WriteAllText(meta,"{");
        var recovered=Store.Load(Space.Online);
        Check(recovered.Chats.Single(c=>c.Id==original.Id).Turns.Single().Answer=="old answer"&&
            recovered.Chats.Single(c=>c.Id==newer.Id).Draft=="new draft"&&File.ReadAllText(backup)==backupText,
            "corrupt metadata restores its backup and newer chat files without overwriting the backup");
        File.Move(meta,Path.Combine(root,"restored-meta.json"));
        recovered=Store.Load(Space.Online);
        Store.SaveWorkspaceMeta(recovered);
        typeof(Store).GetMethod("ManageStorage",AuditStatic).Invoke(null,new object[]{true,CancellationToken.None});
        Check(Store.Load(Space.Online).Chats.Single(c=>c.Id==original.Id).Turns.Single().Answer=="old answer"&&
            Store.Load(Space.Online).Chats.Any(c=>c.Id==newer.Id),"missing metadata recovery preserves chats through ordinary save and storage cleanup");
        File.Move(meta,Path.Combine(root,"second-meta.json"));
        File.Move(backup,Path.Combine(root,"second-backup.json"));
        Reject(()=>Store.Load(Space.Online),"missing metadata and backup do not initialize an empty workspace over existing chats");
        Check(!File.Exists(meta)&&Store.LoadChatEvents(Space.Online,original.Id).Count==1,"unindexed history remains intact after startup fails");
    }

    static void InterruptedCheckpoints(string root) {
        var workspace=Store.Fresh(Space.Local);
        var chat=workspace.Current();
        string projects=Path.GetDirectoryName(root);
        string originalRoot=Path.Combine(projects,"review-project-one"),nextRoot=Path.Combine(projects,"review-project-two");
        Directory.CreateDirectory(originalRoot);Directory.CreateDirectory(nextRoot);
        var project=workspace.Projects.Add("One",originalRoot);
        var next=workspace.Projects.Add("Two",nextRoot);
        chat.ProjectId=project.Id;
        Store.Save(workspace);
        string turnId=Guid.NewGuid().ToString("N"),path=Path.Combine(originalRoot,"note.txt");
        var manager=new CheckpointManager(new ToolContext{Mode=workspace.Mode,ChatId=chat.Id,TurnId=turnId,Project=project});
        File.WriteAllText(path,"before");manager.CaptureBeforeWrite("note.txt");
        File.WriteAllText(path,"after");manager.Seal(new[]{"note.txt"});
        chat.ProjectId=next.Id;
        Store.AppendTurn(workspace,chat,new Turn{User="next",Answer="done"});

        var interrupted=typeof(CheckpointManager).GetMethod("Interrupted",AuditStatic);
        Func<Workspace,Chat,CheckpointManager[]> find=(w,c)=>((IEnumerable)interrupted.Invoke(null,new object[]{w,c})).Cast<CheckpointManager>().ToArray();
        var reopened=Store.Load(Space.Local);var resumable=find(reopened,reopened.Current());
        Check(resumable.Length==1&&resumable[0].Id==turnId&&resumable[0].GetTurnDiff().Contains("after"),
            "interrupted checkpoint reopens after restart and a later successful turn, using its original project");
        resumable[0].RestoreAsync(false,CancellationToken.None).GetAwaiter().GetResult();
        typeof(CheckpointManager).GetMethod("ResolveInterrupted",AuditInstance).Invoke(resumable[0],null);
        reopened=Store.Load(Space.Local);
        Check(File.ReadAllText(path)=="before"&&find(reopened,reopened.Current()).Length==0,"resolved checkpoint remains hidden after restart and restores the original file");
    }

    sealed class SummaryBudgetFixture : IModelTransport {
        public readonly List<string> Inputs=new List<string>();
        public Task<TransportResult> StreamAsync(ChatRequest request,Action<StreamEvent> observe,CancellationToken token) {
            if(request.MaxTokens!=64||Engine.Context(request.Messages.ToList())+request.MaxTokens>256)
                throw new InvalidOperationException("Summary request exceeded the fixture budget.");
            Inputs.Add(request.Messages[1].content);
            return Task.FromResult(new TransportResult {Answer="running summary"});
        }
    }
    sealed class EmptyReplyFixture : IModelTransport {
        public Task<TransportResult> StreamAsync(ChatRequest request,Action<StreamEvent> observe,CancellationToken token) {
            return Task.FromResult(new TransportResult {FinishReason="stop"});
        }
    }
    static void ReviewRegressions(string directory) {
        var rootField=typeof(Store).GetField("RootOverride",AuditStatic);
        object previous=rootField.GetValue(null);
        string root=Path.Combine(directory,"review-fixes");
        rootField.SetValue(null,root);
        try {
            BackupRecovery(root);InterruptedCheckpoints(root);
            rootField.SetValue(null,Path.Combine(root,new string('m',160)));
            var attachment=new ProjectAttachment {RelativePath="fixture.pdf",LocalFileId="medium"};
            byte[] data=Encoding.ASCII.GetBytes("fixture media bytes");
            typeof(Store).GetMethod("SaveMedia",AuditStatic,null,new[]{typeof(byte[]),typeof(ProjectAttachment)},null).Invoke(null,new object[]{data,attachment});
            var reopened=(byte[])typeof(Store).GetMethod("LoadMedia",AuditStatic).Invoke(null,new object[]{attachment});
            Check(Path.Combine(Store.DirectoryFor(Space.Online),"media",attachment.MediaHash).Length>=260&&data.SequenceEqual(reopened),
                "media snapshots round trip with Windows paths longer than 260 characters");
        }
        finally{rootField.SetValue(null,previous);}

        var registry=new ToolRegistry();registry.Add(new WorkspaceToolProvider());
        Reject(()=>AgentLoop.RunAsync(new EmptyReplyFixture(),new ChatRequest(),registry,new ToolContext(),null,null,null,null,CancellationToken.None).GetAwaiter().GetResult(),
            "agent rejects a terminal response with no user-visible output");
        foreach(string reason in new[]{"length","content_filter"}) {
            string stream=Frame(new {choices=new[]{new {delta=new {tool_calls=new[]{new {id="call",function=new {name="file_read",arguments="{}"}}}},finish_reason=reason}}})+"data: [DONE]\n\n";
            Reject(()=>OpenAiCompatTransport.ReadStreamAsync(new StringReader(stream),0,null,CancellationToken.None).GetAwaiter().GetResult(),
                "terminated stream with "+reason+" rejects buffered tool calls even when arguments parse");
        }

        var workspace=Store.Fresh(Space.Local);var chat=workspace.Current();
        workspace.Profile.Limit=256;
        for(int i=0;i<7;i++)chat.Turns.Add(new Turn {Id=Guid.NewGuid().ToString("N"),User=new string('中',400),Answer="turn "+i});
        var model=new SummaryBudgetFixture();
        var summary=ContextManager.CompactAsync(workspace,chat,model,CancellationToken.None).GetAwaiter().GetResult();
        Check(summary.ThroughTurn==chat.Turns[2].Id&&model.Inputs.Count>1&&model.Inputs.Last().Contains("Prior summary:\nrunning summary")&&
            model.Inputs.Sum(input=>input.Count(c=>c=='中'))==1200&&chat.Turns.Count==7,"compaction submits bounded excerpts and carries the running summary without altering original turns");

        var attachments=Store.Fresh(Space.Online);var draft=attachments.Current();
        Func<string,ProjectAttachment[]> batch=prefix=>Enumerable.Range(0,4).Select(i=>new ProjectAttachment{LocalFileId=prefix+i,RelativePath=prefix+i}).ToArray();
        draft.Attachments.AddRange(batch("next"));
        typeof(Chat).GetMethod("RestoreInput",AuditInstance).Invoke(draft,new object[]{"original",batch("prior")});
        Check(draft.Attachments.Count==8,"draft recovery preserves both sets of attachments");
        Reject(()=>Engine.Messages(attachments,draft,draft.Draft),"over-limit recovered attachments cannot bypass the send limit");
        draft.Attachments.RemoveRange(4,4);
        Check(Engine.Messages(attachments,draft,draft.Draft).Count==1,"recovered draft can be sent after reducing the attachment count");
    }

    static void GeminiLongUnpack(string directory) {
        var root=Path.Combine(directory,new string('x',125));
        typeof(Store).GetField("RootOverride",AuditStatic).SetValue(null,root);
        var expand=typeof(GeminiRuntime).GetMethod("ExpandRuntime",AuditStatic);
        string runtime=(string)expand.Invoke(null,null);
        Check(Directory.EnumerateFiles(runtime,"*",SearchOption.AllDirectories).Any(p=>p.Length>=260)&&
            File.Exists(Path.Combine(runtime,"python.exe"))&&Equals(expand.Invoke(null,null),runtime),
            "bundled Gemini runtime extracts and reopens with Windows paths longer than 260 characters");
    }

    static void NativeLongCompaction(string modelPath,CancellationToken token) {
        var workspace=Store.Fresh(Space.Local);var chat=workspace.Current();
        workspace.Profile.Model="Review GGUF";workspace.Profile.ModelPath=modelPath;workspace.Profile.Limit=256;
        for(int i=0;i<6;i++)chat.Turns.Add(new Turn{Id=Guid.NewGuid().ToString("N"),
            User=String.Concat(Enumerable.Repeat("word ",160)),Answer="ok"});
        var summary=ContextManager.CompactAsync(workspace,chat,Engine.Transport(workspace),token).GetAwaiter().GetResult();
        Check(summary.ThroughTurn==chat.Turns[1].Id&&!String.IsNullOrWhiteSpace(summary.Summary),
            "real GGUF compacts a transcript that exceeds its 256-token context in a single request");
    }
}
