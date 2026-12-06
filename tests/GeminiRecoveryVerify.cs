using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using L1nyux;
using Map=System.Collections.Generic.Dictionary<string,object>;

internal static partial class Verify {
    static void GeminiFileRecovery(string root,string script) {
        const BindingFlags internalStatic=BindingFlags.Static|BindingFlags.NonPublic;
        var runtimeType=typeof(GeminiRuntime);
        string unpacked=(string)runtimeType.GetMethod("ExpandRuntime",internalStatic).Invoke(null,null);
        string store=Path.Combine(Path.GetDirectoryName(Store.DirectoryFor(Space.Local)),"gemini");
        string checkpoints=Path.Combine(store,"file-checkpoints");
        string fixture=Path.Combine(root,"recovery-fixture");
        string args=String.Join(" ",new[]{script,Path.Combine(unpacked,"serve.py"),fixture,checkpoints}.Select(path=>"\""+path+"\""));
        var start=new ProcessStartInfo(Path.Combine(unpacked,"python.exe"),"-I -B -u "+args) {
            UseShellExecute=false,CreateNoWindow=true,WorkingDirectory=unpacked
        };
        start.EnvironmentVariables.Remove("PYTHONPATH");
        using(var process=Process.Start(start)) {
            if(!process.WaitForExit(120000)){process.Kill();throw new TimeoutException("Gemini recovery fixture timed out");}
            Check(process.ExitCode==0,"embedded bridge persists and recovers all file operation fixtures");
        }

        string rootPath=Path.Combine(fixture,"project"), otherPath=Path.Combine(fixture,"other");
        var first=new Project{Id="first",Name="Original project",Path=rootPath};
        var other=new Project{Id="second",Name="Other project",Path=otherPath};
        var book=new ProjectBook{Selected=other.Id,Items=new List<Project>{first,other}};
        GeminiRuntime.SaveProjects(book);
        Func<string,Project> find=id=>GeminiRuntime.LoadProjects().Find(id);
        var open=typeof(CheckpointManager).GetMethod("OpenGemini",internalStatic);
        Func<string,CheckpointManager> load=directory=>(CheckpointManager)open.Invoke(null,new object[]{directory,find});

        var created=Directory.GetDirectories(checkpoints).Where(p=>File.Exists(Path.Combine(p,"manifest.json")))
            .ToDictionary(p=>{
                var manifest=Store.Json().Deserialize<Map>(File.ReadAllText(Path.Combine(p,"manifest.json")));
                return Convert.ToString(((Map)((IList)manifest["files"])[0])["Path"]);
            });
        string legacyId=Guid.NewGuid().ToString("N");
        string legacy=Path.Combine(store,"state",Guid.NewGuid().ToString("N"),"checkpoints",legacyId);
        Directory.CreateDirectory(legacy);
        byte[] oldBytes=System.Text.Encoding.UTF8.GetBytes("old");
        byte[] newBytes=System.Text.Encoding.UTF8.GetBytes("new");
        File.WriteAllBytes(Path.Combine(rootPath,"legacy.txt"),newBytes);
        File.WriteAllBytes(Path.Combine(legacy,"0.bin"),oldBytes);
        File.WriteAllText(Path.Combine(legacy,"manifest.json"),Store.Json().Serialize(new {
            checkpoint_id=legacyId,project_id=first.Id,files=new[]{new CheckpointFile {
                Path="legacy.txt",Backup="0.bin",BeforeHash=WorkspaceToolProvider.Hash(oldBytes),AfterHash=WorkspaceToolProvider.Hash(newBytes)
            }}
        }));
        var history=((IEnumerable)runtimeType.GetMethod("FileChangeHistory",internalStatic).Invoke(null,null)).Cast<object>().ToArray();
        Func<object,string,string> field=(item,name)=>(string)item.GetType().GetField(name).GetValue(item);
        Check(history.Any(item=>field(item,"Status")=="conflict")&&history.Any(item=>field(item,"Status")=="interrupted")
            &&history.Any(item=>field(item,"Id")==legacyId),"desktop history exposes conflicts, interruptions and legacy checkpoints with the bridge stopped");
        GeminiRecoveryWindows();

        string conflictDirectory=field(history.Single(item=>field(item,"Status")=="conflict"&&field(item,"Path")=="conflict.txt"),"Directory");
        var recovery=typeof(CheckpointManager).GetMethod("OpenGeminiRecovery",internalStatic)
            .Invoke(null,new object[]{conflictDirectory,find});
        const BindingFlags internalInstance=BindingFlags.NonPublic|BindingFlags.Instance;
        var exportMethod=recovery.GetType().GetMethod("Export",internalInstance);
        var diffMethod=recovery.GetType().GetMethod("GetDiff",internalInstance);
        Action<string> export=path=>exportMethod.Invoke(recovery,new object[]{path});
        string beforePath=Path.Combine(conflictDirectory,"0.bin"),currentPath=Path.Combine(rootPath,"conflict.txt");
        var before=File.ReadAllBytes(beforePath);
        var current=File.ReadAllBytes(currentPath);
        string output=Path.Combine(root,"conflict-backup.txt");
        export(output);
        Check(before.SequenceEqual(File.ReadAllBytes(output))&&current.SequenceEqual(File.ReadAllBytes(currentPath))&&
            before.Take(3).SequenceEqual(new byte[]{239,187,191}),"export preserves the original BOM and leaves the current project file untouched");
        Reject(()=>export(output),"recovery export cannot overwrite an existing file");
        string tamperedOutput=Path.Combine(root,"tampered-backup.txt");
        try {
            File.WriteAllText(beforePath,"tampered backup");
            Reject(()=>export(tamperedOutput),"recovery export refuses a backup whose hash changed");
            Check(!File.Exists(tamperedOutput),"backup validation happens before creating the export");
        } finally {File.WriteAllBytes(beforePath,before);}

        Action<CheckpointManager> restore=manager=>manager.RestoreAsync(false,CancellationToken.None).GetAwaiter().GetResult();
        File.WriteAllText(Path.Combine(otherPath,"new.txt"),"other project");
        restore(load(created["new.txt"]));
        Check(!File.Exists(Path.Combine(rootPath,"new.txt"))&&File.ReadAllText(Path.Combine(otherPath,"new.txt"))=="other project",
            "rollback of an empty new file still uses the original project after selection changes");
        restore(load(created["replace.txt"]));
        Check(File.ReadAllBytes(Path.Combine(rootPath,"replace.txt")).Take(3).SequenceEqual(new byte[]{239,187,191}) &&
            File.ReadAllText(Path.Combine(rootPath,"replace.txt"))=="original","rollback restores overwritten bytes including UTF-8 BOM");
        restore(load(created["gone.txt"]));
        Check(File.ReadAllText(Path.Combine(rootPath,"gone.txt"))=="delete me","rollback recreates the exact deleted file");
        var move=load(created["source.txt"]);
        string target=Path.Combine(rootPath,"target.txt"), source=Path.Combine(rootPath,"source.txt");
        File.WriteAllText(target,"external edit");
        Reject(()=>restore(move),"rollback refuses an externally edited move destination");
        Check(!File.Exists(source)&&File.ReadAllText(target)=="external edit","move conflict leaves both paths untouched");
        File.WriteAllText(target,"move me");
        File.WriteAllText(source,"external source");
        Reject(()=>restore(move),"rollback refuses an externally recreated move source");
        File.Delete(source);
        restore(move);
        Check(File.ReadAllText(source)=="move me"&&!File.Exists(target),"move rollback restores the source and removes the destination");
        restore(load(legacy));
        Check(File.ReadAllText(Path.Combine(rootPath,"legacy.txt"))=="old","legacy checkpoint restores with its original file hash and project ID");

        var replaced=load(created["new.txt"]);
        first.Path=otherPath;
        book.Items.Remove(other);
        book.Selected=first.Id;
        GeminiRuntime.SaveProjects(book);
        File.WriteAllBytes(Path.Combine(otherPath,"new.txt"),new byte[0]);
        Reject(()=>restore(replaced),"rollback reloads registration and refuses a different project path");
        first.Path=rootPath;
        GeminiRuntime.SaveProjects(book);
        Directory.Move(rootPath,Path.Combine(fixture,"original-project"));
        Directory.CreateDirectory(rootPath);
        File.WriteAllBytes(Path.Combine(rootPath,"new.txt"),new byte[0]);
        Reject(()=>restore(replaced),"rollback refuses an in-place replacement of the project directory");
        Check(File.Exists(Path.Combine(rootPath,"new.txt"))&&File.Exists(Path.Combine(otherPath,"new.txt")),
            "identity conflicts preserve matching files in both replacement projects");
        File.WriteAllText(Path.Combine(rootPath,"conflict.txt"),"replacement directory content");
        Reject(()=>diffMethod.Invoke(recovery,null),"recovery preview refuses to read a replacement project directory");
        string offlineExport=Path.Combine(root,"offline-backup.txt");
        export(offlineExport);
        Check(before.SequenceEqual(File.ReadAllBytes(offlineExport)),"the verified backup remains exportable when the recorded project is unavailable");
    }

    static void GeminiRecoveryWindows() {
        const BindingFlags internalInstance=BindingFlags.Instance|BindingFlags.NonPublic;
        var app=new Application{ShutdownMode=ShutdownMode.OnExplicitShutdown};
        var window=new MainWindow(Store.Fresh,w=>{});
        try {
            window.ShowInTaskbar=false;window.Show();Tick();
            typeof(MainWindow).GetMethod("ShowGeminiCheckpoint",internalInstance).Invoke(window,null);
            Tick();
            var history=window.OwnedWindows.Cast<Window>().Single(w=>w.Title=="Gemini 最近改动");
            var picker=Tree(history).OfType<ComboBox>().Single();
            var restore=Tree(history).OfType<Button>().Single(b=>Equals(b.Content,"回滚此操作"));
            var view=Tree(history).OfType<Button>().Single(b=>Equals(b.Content,"查看差异"));
            var export=Tree(history).OfType<Button>().Single(b=>Equals(b.Content,"导出备份…"));
            picker.SelectedItem=picker.Items.Cast<string>().Single(item=>item.Contains("恢复冲突")&&item.Contains("conflict.txt"));
            Tick();
            Check(!restore.IsEnabled&&view.IsVisible&&export.IsVisible&&export.IsEnabled&&
                Tree(history).OfType<TextBlock>().Any(t=>t.Text.Contains("已保留备份和恢复记录")),
                "recovery conflict offers read-only preview and backup export, with rollback disabled");
            Click(view);Tick();
            var diff=Tree(history).OfType<RichTextBox>().Single();
            string preview=new System.Windows.Documents.TextRange(diff.Document.ContentStart,diff.Document.ContentEnd).Text;
            Check(diff.IsReadOnly&&preview.Contains("-original")&&preview.Contains("+external edit"),
                "the conflict preview compares the retained backup with the current file");
            picker.SelectedItem=picker.Items.Cast<string>().Single(item=>item.Contains("检查点")&&item.Contains("new.txt"));
            Check(restore.IsEnabled&&!view.IsVisible&&!export.IsVisible,"a recovered checkpoint can be selected from offline history");
            history.Close();

            var request=new ApprovalRequest{Tool="command_run",Summary="Command fixture",Detail="fixture.exe"};
            var dialog=(Window)typeof(MainWindow).GetMethod("OpenApproval",internalInstance).Invoke(window,
                new object[]{request,new Action<ApprovalDecision>(d=>{}),CancellationToken.None});
            Tick();
            Check(Tree(dialog).OfType<TextBlock>().Any(t=>t.Text.Contains("Windows 用户权限")&&t.Text.Contains("没有文件检查点")) &&
                !Tree(dialog).OfType<Button>().Any(b=>Equals(b.Content,"本会话允许此类编辑")),
                "the common command approval shows Windows permissions and the rollback limit");
            dialog.Close();
        } finally {window.Close();app.Shutdown();}
    }
}
