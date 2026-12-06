using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using L1nyux;

internal static partial class Verify {
    static void CheckPackagedAssembly(string expectedPath) {
        var assembly=typeof(LocalRuntime).Assembly;
        Check(String.Equals(assembly.Location,expectedPath,StringComparison.OrdinalIgnoreCase),"loaded the EXE directly from the extracted ZIP");
        Console.WriteLine("cloudflared="+(assembly.GetManifestResourceInfo("cloudflared.exe")!=null?"embedded":"absent"));
    }

    static void ReleaseInference(string scratch,string appPath,string modelPath,string backend,bool gpuSmoke) {
        CheckPackagedAssembly(appPath);
        Check(LocalRuntime.BuildBackend==backend,"packaged build backend is "+backend);
        if(gpuSmoke)Check(LocalRuntime.SupportsGpuOffload,"requested GPU smoke uses a GPU build");
        typeof(Store).GetField("RootOverride",BindingFlags.NonPublic|BindingFlags.Static).SetValue(null,Path.Combine(scratch,"isolated-store"));
        var workspace=Store.Fresh(Space.Local);
        var profile=workspace.Profile;
        profile.Model="SmolLM2-135M-Instruct Q4_K_M";
        profile.ModelPath=modelPath;
        profile.Limit=512;
        profile.MaxTokens=64;
        profile.TopK=1;
        profile.Threads=4;
        profile.GpuLayers=gpuSmoke?9999:0;
        var content=new StringBuilder();
        var evidence=new ConcurrentQueue<string>();
        var workerStderr=typeof(LocalRuntime).GetEvent("WorkerStderr",BindingFlags.NonPublic|BindingFlags.Static);
        Action<string> capture=line=>{
            if(line.Contains("using device ") || line.Contains("layers to GPU") || line.Contains("compute buffer size ="))
                evidence.Enqueue(line);
        };
        if(gpuSmoke)workerStderr.GetAddMethod(true).Invoke(null,new object[]{capture});
        try {
            using(var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(3))) {
                var result=LocalRuntime.Send(profile,"Reply with just the word OK.",
                    new[]{new Message{role="user",content="Reply with just the word OK."}},
                    delta=>content.Append(delta),null,timeout.Token).GetAwaiter().GetResult();
                Check(!String.IsNullOrWhiteSpace(result.Answer)&&result.Answer==content.ToString()&&
                    !result.Estimated&&result.Input>0&&result.Output>0&&result.Output<=profile.MaxTokens,
                    "real bundled GGUF inference streamed text with exact token counts");
                Console.WriteLine("input="+result.Input+" output="+result.Output+" answer="+result.Answer.Trim());
            }
            if(gpuSmoke)CheckGpuOffload(backend,evidence);
        } finally {
            if(gpuSmoke)workerStderr.GetRemoveMethod(true).Invoke(null,new object[]{capture});
        }
    }

    static void CheckGpuOffload(string backend,ConcurrentQueue<string> evidence) {
        string devicePrefix=backend=="cuda"?"CUDA":"Vulkan";
        var activeDevice=new Regex(@"^\w+: using device (?<id>"+devicePrefix+@"[0-9]+) \((?<name>.+?)\) \(");
        var offload=new Regex(@"\boffloaded [1-9][0-9]*/[1-9][0-9]* layers to GPU\b");
        var timer=Stopwatch.StartNew();
        while(timer.Elapsed<TimeSpan.FromSeconds(5)) {
            string[] logs=evidence.ToArray();
            string layers=logs.FirstOrDefault(line=>offload.IsMatch(line));
            foreach(string line in logs) {
                Match device=activeDevice.Match(line);
                if(!device.Success||Regex.IsMatch(device.Groups["name"].Value,@"llvmpipe|lavapipe|SwiftShader|software|basic render",RegexOptions.IgnoreCase))continue;
                var buffer=new Regex(@"\b"+device.Groups["id"].Value+@"\s+compute buffer size\s*=\s*[0-9.]*[1-9][0-9.]* MiB\b");
                string allocation=logs.FirstOrDefault(entry=>buffer.IsMatch(entry));
                if(layers==null||allocation==null)continue;
                Console.WriteLine(line);
                Console.WriteLine(layers);
                Console.WriteLine(allocation);
                Check(true,"bundled worker decoded with real "+backend+" GPU offload");
                return;
            }
            Thread.Sleep(100);
        }
        foreach(string line in evidence)Console.WriteLine(line);
        throw new InvalidOperationException("GPU inference did not establish hardware offload. See the captured worker diagnostics.");
    }
}
