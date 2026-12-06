using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using L1nyux;

internal static partial class Verify {
    static void OllamaIsolation(string scratch,string appPath,string modelPath) {
        CheckPackagedAssembly(appPath);
        string cache=Environment.GetEnvironmentVariable("SPECTRA_OLLAMA_MODELS");
        string expectedCache=Path.Combine(Directory.GetParent(scratch).FullName,"ollama-fixture");
        Check(String.Equals(cache,expectedCache,StringComparison.OrdinalIgnoreCase) && !Directory.Exists(cache),
            "Ollama discovery is scoped to a fresh, absent cache");
        typeof(Store).GetField("RootOverride",BindingFlags.NonPublic|BindingFlags.Static).SetValue(null,Path.Combine(scratch,"isolated-store"));
        var settings=Store.Fresh(Space.Local);
        settings.Profile.Limit=512;
        settings.Profile.MaxTokens=64;
        settings.Profile.TopK=1;
        settings.Profile.Threads=4;
        Store.Save(settings);

        string ordinary=Path.Combine(Path.GetDirectoryName(appPath),"models","SmolLM2-135M-Instruct-ollama-isolation.gguf");
        var app=new Application();
        Workspace workspace=null;
        var window=new MainWindow(mode=>workspace=Store.Load(mode),Store.Save);
        var priorContext=SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(window.Dispatcher));
        try {
            window.ShowInTaskbar=false;
            window.ShowActivated=false;
            window.Show();
            Tick();
            File.Copy(modelPath,ordinary);
            var catalog=OpenOllamaCatalog(window);
            var defaultCaches=new[]{Environment.GetEnvironmentVariable("OLLAMA_MODELS"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),".ollama","models")};
            var defaultBlobs=defaultCaches.Where(LocalRuntime.IsLocalPath).Select(path=>Path.Combine(path,"blobs")+Path.DirectorySeparatorChar);
            Check(!catalog.Items.Cast<ModelFile>().Any(model=>defaultBlobs.Any(root=>model.Path.StartsWith(root,StringComparison.OrdinalIgnoreCase))),
                "the model picker excludes both ordinary Ollama cache locations");
            SelectOllamaCheckModel(catalog,ordinary,"ordinary GGUF is selectable with an absent cache");
            GenerateOllamaCheckTurn(window,workspace,"absent cache");

            string digest;
            using(var sha=SHA256.Create())using(var file=File.OpenRead(modelPath))
                digest=BitConverter.ToString(sha.ComputeHash(file)).Replace("-","").ToLowerInvariant();
            string blobs=Path.Combine(cache,"blobs");
            Directory.CreateDirectory(blobs);
            string validBlob=Path.Combine(blobs,"sha256-"+digest);
            File.Copy(modelPath,validBlob);
            WriteOllamaManifest(cache,"spectra-valid",digest);
            WriteOllamaManifest(cache,"spectra-missing",new string('1',64));
            WriteOllamaManifest(cache,"spectra-malformed",null);
            catalog=OpenOllamaCatalog(window);
            Check(catalog.Items.Cast<ModelFile>().Any(model=>model.Name=="spectra-valid:latest" && model.Path==validBlob),
                "synthetic Ollama manifest discovers its extensionless GGUF blob by name");
            SelectOllamaCheckModel(catalog,validBlob,"cache GGUF is selectable through model settings");
            GenerateOllamaCheckTurn(window,workspace,"synthetic cache with real GGUF blob");

            LocalRuntime.Close();
            File.WriteAllText(validBlob,"not GGUF");
            catalog=OpenOllamaCatalog(window);
            Check(!catalog.Items.Cast<ModelFile>().Any(model=>model.Name.StartsWith("spectra-",StringComparison.Ordinal)),
                "missing blob, malformed manifest and damaged GGUF blob are skipped");
            SelectOllamaCheckModel(catalog,ordinary,"ordinary GGUF remains selectable with a damaged cache");
            GenerateOllamaCheckTurn(window,workspace,"damaged cache");
            Check(Directory.GetFiles(Path.Combine(Store.DirectoryFor(Space.Local),"runtime"),"l1nyux-local.exe",SearchOption.AllDirectories).Length==1,
                "packaged Spectra extracted its own native worker into the isolated store");
        } finally {
            window.Hide();
            window.Close();
            app.Shutdown();
            SynchronizationContext.SetSynchronizationContext(priorContext);
        }
    }

    static ListBox OpenOllamaCatalog(MainWindow window) {
        Click((Button)((Grid)window.Content).FindName("SettingsButton"));
        return Tree(window).OfType<ListBox>().Single(box=>AutomationProperties.GetName(box)=="已发现的本地模型");
    }

    static void SelectOllamaCheckModel(ListBox catalog,string path,string description) {
        catalog.SelectedItem=catalog.Items.Cast<ModelFile>().Single(model=>model.Path==path);
        Tick();
        Check(Store.Load(Space.Local).Profile.ModelPath==path,description+" and its selection persists");
    }

    static void GenerateOllamaCheckTurn(MainWindow window,Workspace workspace,string scenario) {
        Click(Tree(window).OfType<Button>().Single(button=>Equals(button.Content,"← 返回对话")));
        Click((Button)((Grid)window.Content).FindName("NewButton"));
        var chat=workspace.Current();
        Tree(window).OfType<TextBox>().Single(box=>AutomationProperties.GetName(box)=="消息").Text="Reply with just the word OK.";
        Click(Tree(window).OfType<Button>().Single(button=>Equals(button.Content,"发送")));
        var elapsed=Stopwatch.StartNew();
        while(chat.Pending!=null && elapsed.Elapsed<TimeSpan.FromMinutes(3)) {
            Tick();
            Thread.Sleep(10);
        }
        Check(chat.Turns.Count==1,"WPF chat completed one turn under "+scenario);
        var turn=Store.Load(Space.Local).Current().Turns.SingleOrDefault();
        Check(turn!=null && !String.IsNullOrWhiteSpace(turn.Answer) && !turn.Estimated && turn.Input>0 && turn.Output>0,
            "WPF chat persists a real GGUF reply with exact token counts under "+scenario);
        Console.WriteLine("input="+turn.Input+" output="+turn.Output+" answer="+turn.Answer.Trim());
    }

    static void WriteOllamaManifest(string cache,string name,string digest) {
        string folder=Path.Combine(cache,"manifests","registry.ollama.ai","library",name);
        Directory.CreateDirectory(folder);
        string manifest=digest==null?"{invalid JSON":Store.Json().Serialize(new {
            layers=new[]{new {mediaType="application/vnd.ollama.image.model",digest="sha256:"+digest}}
        });
        File.WriteAllText(Path.Combine(folder,"latest"),manifest);
    }
}
