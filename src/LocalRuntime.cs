using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace L1nyux {
internal sealed class LocalContextLimitException : InvalidOperationException {
    internal LocalContextLimitException(string message):base(message){}
}
public static class LocalRuntime {
    const string workerName="l1nyux-local.exe";
    static readonly object gate=new object();
    static readonly object extractionGate=new object();
    static readonly SemaphoreSlim requests=new SemaphoreSlim(1,1);
    static Process worker;
    static string loadedPath;
    static int loadedGpuLayers;
    static DiagnosticTail stderr;
    static bool workerFailed;
    internal static event Action<string> WorkerStderr;

    public static string BuildBackend {get{
#if L1NYUX_VULKAN
        return "vulkan";
#elif L1NYUX_CUDA
        return "cuda";
#else
        return "cpu";
#endif
    }}
    public static bool SupportsGpuOffload {get{return BuildBackend!="cpu";}}

    public static void ValidateParameters(Profile p) {
        if(p==null)throw new ArgumentNullException("p");
        p.NormalizeLocalDefaults();
        if(p.Limit<256 || p.Limit>1048576)throw new ArgumentException("上下文上限须在 256 到 1048576 之间。");
        if(p.MaxTokens<64 || p.MaxTokens>32768)throw new ArgumentException("最大输出须在 64 到 32768 之间。");
        if(!Finite(p.Temperature) || p.Temperature<0 || p.Temperature>2)throw new ArgumentException("Temperature 须在 0 到 2 之间（0 使用默认值 0.65）。");
        if(!Finite(p.TopP) || p.TopP<0.000001 || p.TopP>1)throw new ArgumentException("Top P 须在 0.000001 到 1 之间。");
        if(p.TopK<1 || p.TopK>1000)throw new ArgumentException("Top K 须在 1 到 1000 之间。");
        if(!Finite(p.RepeatPenalty) || p.RepeatPenalty<0.1 || p.RepeatPenalty>4)throw new ArgumentException("重复惩罚须在 0.1 到 4 之间。");
        if(p.Threads<0 || p.Threads>256)throw new ArgumentException("线程数须在 0 到 256 之间（0 自动选择）。");
        if(p.GpuLayers<0 || p.GpuLayers>9999)throw new ArgumentException("GPU 卸载层数须在 0 到 9999 之间。");
        if(p.Stop.Length>32)throw new ArgumentException("额外停止词最多 32 个。");
        foreach(string s in p.Stop)if(String.IsNullOrEmpty(s) || Encoding.UTF8.GetByteCount(s)>1024)
            throw new ArgumentException("每个停止词须为 1 到 1024 字节的 UTF-8 文本。");
    }
    static bool Finite(double n) {return !Double.IsNaN(n) && !Double.IsInfinity(n);}

    public static bool IsLocalPath(string value) {
        var path=(value??"").Trim().Trim('"');
        if(path.Length<4 || !Char.IsLetter(path[0]) || path[1]!=':' || (path[2]!='\\' && path[2]!='/') || path.IndexOf(':',2)>=0)
            return false;
        try {
            var kind=new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path))).DriveType;
            return kind==DriveType.Fixed || kind==DriveType.Removable;
        } catch(ArgumentException) {return false;}
        catch(IOException) {return false;}
    }
    public static string ValidateLocalPath(string value) {
        var path=(value??"").Trim().Trim('"');
        if(!IsLocalPath(path))throw new InvalidOperationException("请填写本机磁盘上的文件或目录路径。");
        path=Path.GetFullPath(path);
        string root=Path.GetPathRoot(path);
        string current=root;
        foreach(var segment in path.Substring(root.Length).Split(Path.DirectorySeparatorChar)) {
            current=Path.Combine(current,segment);
            if((File.GetAttributes(current)&FileAttributes.ReparsePoint)!=0)
                throw new InvalidOperationException("请使用实际本机路径。");
        }
        return path;
    }
    public static string ValidateModel(string value) {
        string path=ValidateLocalPath(value);
        try {
            using(var reader=new BinaryReader(File.OpenRead(path))) {
                if(String.Equals(GgufMetadata.Architecture(reader),"clip",StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("该 GGUF 是多模态投影器。请选择独立的文本对话模型权重。");
            }
        } catch(EndOfStreamException error){throw new InvalidOperationException("GGUF 元数据不完整。",error);}
        catch(InvalidDataException error){throw new InvalidOperationException(error.Message,error);}
        return path;
    }

    static string RuntimeFile() {
        lock(extractionGate) return ExtractRuntime();
    }
    static string ExtractRuntime() {
        using(var payload=Assembly.GetExecutingAssembly().GetManifestResourceStream(workerName))
        using(var sha=SHA256.Create()) {
            if(payload==null) throw new InvalidOperationException("安装包缺少本地推理组件。");
            string hash=BitConverter.ToString(sha.ComputeHash(payload)).Replace("-","").ToLowerInvariant();
            var directory=Path.Combine(Store.DirectoryFor(Space.Local),"runtime",hash);
            Directory.CreateDirectory(Store.FileIoPath(directory));
            var path=Path.Combine(directory,workerName);
            string ioPath=Store.FileIoPath(path);
            if(File.Exists(ioPath)) {
                string existing;
                using(var file=File.OpenRead(ioPath)) existing=BitConverter.ToString(sha.ComputeHash(file)).Replace("-","").ToLowerInvariant();
                if(existing==hash) return path;
            }
            string temp=Store.FileIoPath(Store.TemporarySibling(path));
            try {
                using(var file=File.Create(temp)) {payload.Position=0;payload.CopyTo(file);file.Flush(true);}
                if(File.Exists(ioPath)) File.Replace(temp,ioPath,null); else File.Move(temp,ioPath);
            } finally {if(File.Exists(temp)) File.Delete(temp);}
            return path;
        }
    }
    static void Terminate(Process process) {
        if(process==null) return;
        try { if(!process.HasExited) process.Kill(); }
        catch(InvalidOperationException) {}
        catch(Win32Exception) {
            try { if(!process.HasExited) throw; }
            catch(InvalidOperationException) {}
        }
    }
    public static void Close() {
        lock(gate) {
            if(worker==null) return;
            Terminate(worker);
            try { worker.WaitForExit(3000); }
            catch(InvalidOperationException) {}
            worker.Dispose();
            worker=null;loadedPath=null;stderr=null;workerFailed=false;
        }
    }
    static Process Acquire(string path,int gpuLayers,out DiagnosticTail tail) {
        lock(gate) {
            if(worker!=null && !workerFailed && !worker.HasExited && loadedGpuLayers==gpuLayers && String.Equals(loadedPath,path,StringComparison.OrdinalIgnoreCase)) {
                tail=stderr;
                return worker;
            }
            Close();
            var exe=RuntimeFile();
            var process=NewWorker(exe);
            var diagnostics=new DiagnosticTail(line=>{
                var listener=WorkerStderr;
                if(listener!=null)listener(line);
            });
            process.ErrorDataReceived+=(s,e)=>diagnostics.Record("local.engine",e.Data);
            try {
                ProcessGuard.Start(process);
                process.BeginErrorReadLine();
                worker=process;loadedPath=path;loadedGpuLayers=gpuLayers;stderr=tail=diagnostics;
                return worker;
            } catch {
                try {Terminate(process);}
                finally {process.Dispose();}
                throw;
            }
        }
    }

    static Process NewWorker(string exe) {
        return new Process {StartInfo=new ProcessStartInfo(exe) {
                UseShellExecute=false,CreateNoWindow=true,WindowStyle=ProcessWindowStyle.Hidden,
                WorkingDirectory=Path.GetDirectoryName(exe),
                RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true
            }};
    }

    internal static void Diagnose(string modelPath,ConnectionDiagnosticReport report,CancellationToken token) {
        report.Begin(0,token);
        try {
            ValidateModel(modelPath);
            report.Pass(0,"GGUF 元数据可读取。",modelPath);
        } catch(Exception error) {
            if(!(error is IOException||error is ArgumentException||error is InvalidOperationException||error is UnauthorizedAccessException))throw;
            report.Fail(0,String.IsNullOrWhiteSpace(modelPath)?"尚未选择 GGUF。":"无法读取所选 GGUF，或模型格式不受支持。",modelPath);
        }
        report.Begin(1,token);
        string exe=RuntimeFile();
        report.Pass(1,"内嵌运行时已解包并通过完整性检查（"+BuildBackend+"）。");

        report.Begin(2,token);
        using(var process=NewWorker(exe))
        using(var timeout=CancellationTokenSource.CreateLinkedTokenSource(token)) {
            ProcessGuard.Start(process);
            try {
                process.BeginErrorReadLine();
                report.Pass(2,"独立诊断进程已启动。");
                report.Begin(3,token);
                timeout.CancelAfter(TimeSpan.FromSeconds(8));
                using(timeout.Token.Register(()=>Terminate(process))) {
                    var payload=Encoding.UTF8.GetBytes("{\"op\":\"ping\",\"version\":1}\n");
                    try {
                        var input=process.StandardInput.BaseStream;
                        input.Write(payload,0,payload.Length);input.Flush();
                        char type;
                        byte[] result=LocalResponse.ReadFrame(new BinaryReader(process.StandardOutput.BaseStream),out type);
                        token.ThrowIfCancellationRequested();
                        if(type=='H'&&Encoding.UTF8.GetString(result)=="spectra-local/1")
                            report.Pass(3,"收到协议版本 1 的握手响应。此探测未加载模型。");
                        else report.Fail(3,"运行时返回了意外的握手响应。");
                    } catch(IOException) {
                        token.ThrowIfCancellationRequested();
                        report.Fail(3,timeout.IsCancellationRequested?"等待握手响应超时。":"诊断管道已关闭，或运行时提前退出。");
                    }
                }
            } finally {
                Terminate(process);
                process.WaitForExit(3000);
            }
        }
    }
    static string Explain(string error,int limit) {
        if(error.StartsWith("context:",StringComparison.Ordinal))
            return "模型实测输入为 "+error.Substring(8)+" tokens，达到 "+limit+" 的上下文上限。请缩短输入、新建对话或调高上限。";
        switch(error) {
            case "model":return "无法加载模型。请选择与内置引擎兼容的文本对话 GGUF 文件。";
            case "template":return "模型的对话模板无法应用。请使用带有受支持对话模板的 GGUF。";
            case "memory":return "本机无法为当前模型分配推理内存。请调低上下文上限或使用较小的模型。";
            case "decode":return "模型推理失败。请检查可用内存、模型格式和上下文设置。";
            case "limit":return "本地引擎拒绝了上下文上限。";
            case "parameters":return "本地引擎拒绝了推理参数，请检查高级推理参数。";
            case "restart":return "模型或 GPU 层数已变化，请重试以重新加载引擎。";
            case "json":return "本地引擎无法解析请求。";
            case "output":return "本地模型返回了过大的文本或过多的工具调用。";
            default:return "本地引擎无法完成请求。请检查模型文件和设置。";
        }
    }
    public static Task<Turn> Send(Profile profile,string draft,Message[] messages,Action<string> progress,CancellationToken token) {
        var answer=new StringBuilder();
        var watch=Stopwatch.StartNew();
        return Send(profile,draft,messages,delta=>{
            answer.Append(delta);
            if(progress!=null && watch.ElapsedMilliseconds>=75) {progress(answer.ToString());watch.Restart();}
        },null,token);
    }

    // Both callbacks receive decoded text deltas. The legacy overload above keeps
    // its accumulated-content progress contract for the existing chat UI.
    public static Task<Turn> Send(Profile profile,string draft,Message[] messages,Action<string> onContent,Action<string> onReasoning,CancellationToken token) {
        return SendStructured(profile,draft,messages,null,null,onContent,onReasoning,null,token);
    }

    internal static Task<Turn> SendStructured(Profile profile,string draft,Message[] messages,string toolsJson,string[] stop,
        Action<string> onContent,Action<string> onReasoning,Action<TransportToolCall> onTool,CancellationToken token,int maxTokens=0,bool disableThinking=false) {
        // Freeze mutable caller settings before entering the asynchronous request queue.
        var snapshot=Store.Json().Deserialize<Profile>(Store.Json().Serialize(profile));
        if(stop!=null)snapshot.Stop=(string[])stop.Clone();
        if(maxTokens!=0)snapshot.MaxTokens=maxTokens;
        if(disableThinking)snapshot.EnableThinking=false;
        var wireMessages=messages.Select(m=>{
            var fields=new Dictionary<string,object>{{"role",m.role},{"content",m.content??""}};
            if(m.tool_calls!=null)fields["tool_calls"]=m.tool_calls;
            if(m.tool_call_id!=null)fields["tool_call_id"]=m.tool_call_id;
            if(m.ToolName!=null)fields["name"]=m.ToolName;
            if(!String.IsNullOrEmpty(m.ReasoningContent))fields["reasoning_content"]=m.ReasoningContent;
            return fields;
        }).ToArray();
        return Task.Run(()=>{
            ValidateParameters(snapshot);
            string path=ValidateModel(snapshot.ModelPath);
            int limit=snapshot.Limit;
            int gpuLayers=SupportsGpuOffload?snapshot.GpuLayers:0;
            var tools=String.IsNullOrEmpty(toolsJson)?null:Store.Json().Deserialize<object[]>(toolsJson);
            var line=Encoding.UTF8.GetBytes(Store.Json().Serialize(new {path=path,limit=limit,messages=wireMessages,tools=tools,
                max_tokens=snapshot.MaxTokens,temperature=snapshot.Temperature,top_p=snapshot.TopP,top_k=snapshot.TopK,
                repeat_penalty=snapshot.RepeatPenalty,threads=snapshot.Threads,gpu_layers=gpuLayers,
                enable_thinking=snapshot.EnableThinking,stop=snapshot.Stop})+"\n");
            requests.Wait(token);
            try {return Exchange(snapshot,draft,onContent,onReasoning,onTool,token,path,limit,gpuLayers,line);}
            finally {requests.Release();}
        },token);
    }

    static Turn Exchange(Profile profile,string draft,Action<string> onContent,Action<string> onReasoning,Action<TransportToolCall> onTool,CancellationToken token,string path,int limit,int gpuLayers,byte[] line) {
        DiagnosticTail tail;
        var proc=Acquire(path,gpuLayers,out tail);
        try {
            using(token.Register(()=>Terminate(proc))) {
                token.ThrowIfCancellationRequested();
                var input=proc.StandardInput.BaseStream;
                input.Write(line,0,line.Length);input.Flush();
                // Keep the process-owned stream open for the next request.
                var reader=new BinaryReader(proc.StandardOutput.BaseStream);
                var response=new LocalResponse(profile,draft,onContent,onReasoning,onTool);
                while(true) {
                    token.ThrowIfCancellationRequested();
                    char type;
                    var bytes=LocalResponse.ReadFrame(reader,out type);
                    if(type=='E') {
                        token.ThrowIfCancellationRequested();
                        string error=Encoding.UTF8.GetString(bytes);
                        bool recoverable=error.StartsWith("context:",StringComparison.Ordinal) || error=="limit" || error=="template" || error=="json" || error=="parameters" || error=="decode" || error=="output";
                        if(!recoverable) {
                            // The native worker exits after a fatal E frame. Do not reuse it
                            // if another request arrives before Windows reports its exit.
                            lock(gate) if(worker==proc) workerFailed=true;
                        }
                        if(error.StartsWith("context:",StringComparison.Ordinal))throw new LocalContextLimitException(Explain(error,limit));
                        throw new InvalidOperationException(Explain(error,limit)+(recoverable?"":tail.Detail()));
                    }
                    var turn=response.Accept(type,bytes);
                    if(turn!=null) {token.ThrowIfCancellationRequested();return turn;}
                }
            }
        } catch(InvalidDataException e) {
            lock(gate) if(worker==proc) Close();
            token.ThrowIfCancellationRequested();
            throw new InvalidOperationException(e.Message+tail.Detail(),e);
        } catch(IOException e) {
            lock(gate) if(worker==proc) Close();
            token.ThrowIfCancellationRequested();
            string message=e is EndOfStreamException ? "本地推理进程提前退出。请检查内存或模型兼容性。" : "本地推理管道通信失败。";
            throw new InvalidOperationException(message+tail.Detail(),e);
        } catch(OperationCanceledException) {
            lock(gate) if(worker==proc) Close();
            throw;
        } catch(ObjectDisposedException) {
            // An explicit Close can dispose the streams during a pending read.
            lock(gate) if(worker==proc) Close();
            token.ThrowIfCancellationRequested();
            throw;
        }
    }
}
}
