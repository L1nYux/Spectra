using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Map=System.Collections.Generic.Dictionary<string,object>;
namespace L1nyux {
public sealed class McpClient : IToolProvider, IDisposable {
    readonly McpServerConfig config;readonly SemaphoreSlim serial=new SemaphoreSlim(1,1);readonly HttpClient http;
    Process process;int next;string session,version="2025-06-18";bool initialized;List<ToolSpec> specs=new List<ToolSpec>();
    readonly Dictionary<string,string> headers;
    internal static Dictionary<string,string> ParseHeaders(string json) {
        var headers=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        if(String.IsNullOrWhiteSpace(json))return headers;
        Map values;
        try {values=Store.Json().Deserialize<Map>(json);}catch(ArgumentException){throw new ArgumentException("请求头须为有效的 JSON 对象。");}catch(InvalidOperationException){throw new ArgumentException("请求头须为有效的 JSON 对象。");}
        if(values==null||values.Count>32)throw new ArgumentException("请求头须为最多 32 项的 JSON 对象。");
        foreach(var pair in values) {
            var value=pair.Value as string;
            string[] reserved={"Host","Connection","Content-Length","Transfer-Encoding","Accept","Mcp-Session-Id","MCP-Protocol-Version","Expect","Upgrade","Trailer","TE"};
            if(!System.Text.RegularExpressions.Regex.IsMatch(pair.Key,@"\A[A-Za-z0-9-]{1,100}\z")||
                reserved.Contains(pair.Key,StringComparer.OrdinalIgnoreCase)||pair.Key.StartsWith("Proxy-",StringComparison.OrdinalIgnoreCase)||
                pair.Key.StartsWith("Content-",StringComparison.OrdinalIgnoreCase)||headers.ContainsKey(pair.Key)||
                value==null||value.Length>8192||value.Any(c=>c<' '||c>'~'))
                throw new ArgumentException("请求头名称或值无效，协议保留字段不可覆盖。");
            headers.Add(pair.Key,value);
        }
        return headers;
    }
    public static void Validate(McpServerConfig config,Space mode) {
        if(config==null||String.IsNullOrWhiteSpace(config.Name)||String.Equals(config.Name,"builtin",StringComparison.OrdinalIgnoreCase)
            ||!System.Text.RegularExpressions.Regex.IsMatch(config.Name,@"^[a-zA-Z0-9_-]{1,40}$"))throw new ArgumentException("MCP 名称须为 1..40 个字母、数字、下划线或连字符，且不能使用保留名称 builtin。");
        if(config.Transport=="stdio") {if(String.IsNullOrWhiteSpace(config.Command))throw new ArgumentException("请填写 MCP 可执行文件。");return;}
        Uri uri;
        if(config.Transport!="http"||!Uri.TryCreate(config.Url,UriKind.Absolute,out uri)||uri.UserInfo!=""||uri.Fragment!=""||uri.Query!=""||
            !(uri.Scheme=="https"||(uri.Scheme=="http"&&uri.Host=="127.0.0.1")))throw new ArgumentException("MCP HTTP 仅支持 HTTPS 或 http://127.0.0.1。");
        if(mode==Space.Local&&uri.Host!="127.0.0.1")throw new InvalidOperationException("本地模式禁止远程 MCP 网络连接。");
    }
    public McpClient(McpServerConfig server,Space mode) {
        Validate(server,mode);config=Store.Json().Deserialize<McpServerConfig>(Store.Json().Serialize(server));
        headers=server.Transport=="http"?ParseHeaders(Store.Decrypt(server.ProtectedHeaders)):new Dictionary<string,string>();
        // Loopback never uses a system proxy. Redirects cannot bypass mode isolation.
        http=new HttpClient(new HttpClientHandler {UseProxy=mode!=Space.Local,AllowAutoRedirect=false,UseCookies=false,UseDefaultCredentials=false}){Timeout=TimeSpan.FromSeconds(60)};
    }
    static Map MapOf(object value){return value as Map;}
    async Task<string> ReadLine(CancellationToken token) {
        var reader=process.StandardOutput;var line=new StringBuilder();var one=new char[1];
        while(true){int n=await reader.ReadAsync(one,0,1).ConfigureAwait(false);token.ThrowIfCancellationRequested();if(n==0)throw new IOException("MCP stdio 连接已断开。");if(one[0]=='\n')return line.ToString().TrimEnd('\r');line.Append(one[0]);if(line.Length>1024*1024)throw new IOException("MCP 响应超过 1 MiB。");}
    }
    async Task<Map> Rpc(string method,object parameters,bool notification,CancellationToken token) {
        int id=++next;var payload=new Map {{"jsonrpc","2.0"},{"method",method},{"params",parameters}};if(!notification)payload["id"]=id;
        string json=Store.Json().Serialize(payload);Map response=null;
        if(config.Transport=="stdio") {
            if(process==null){process=new Process {StartInfo=new ProcessStartInfo(Commands.ResolveExecutable(config.Command),String.Join(" ",(config.Args??new string[0]).Select(Commands.Quote))){UseShellExecute=false,CreateNoWindow=true,WindowStyle=ProcessWindowStyle.Hidden,RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true,StandardOutputEncoding=Encoding.UTF8,StandardErrorEncoding=Encoding.UTF8}};ProcessGuard.Start(process);process.ErrorDataReceived+=(s,e)=>{if(e.Data!=null)Diagnostics.Log("mcp.stderr","info",e.Data);};process.BeginErrorReadLine();}
            var proc=process;
            using(token.Register(()=>{try{if(proc!=null&&!proc.HasExited)proc.Kill();}catch{}})) {
                var payloadBytes=new UTF8Encoding(false).GetBytes(json+"\n");
                await process.StandardInput.BaseStream.WriteAsync(payloadBytes,0,payloadBytes.Length,token).ConfigureAwait(false);
                await process.StandardInput.BaseStream.FlushAsync(token).ConfigureAwait(false);
                if(notification)return null;
                for(int i=0;i<1000;i++){string rawLine=await ReadLine(token).ConfigureAwait(false);if(String.IsNullOrWhiteSpace(rawLine))continue;response=Store.Json().Deserialize<Map>(rawLine);object value;if(response!=null&&response.TryGetValue("id",out value)&&Convert.ToString(value)==id.ToString())break;response=null;}
            }
        } else {
            using(var request=new HttpRequestMessage(HttpMethod.Post,config.Url)) {
                request.Headers.TryAddWithoutValidation("Accept","application/json, text/event-stream");request.Headers.TryAddWithoutValidation("MCP-Protocol-Version",version);
                if(session!=null)request.Headers.TryAddWithoutValidation("Mcp-Session-Id",session);
                foreach(var header in headers)if(!request.Headers.TryAddWithoutValidation(header.Key,header.Value))throw new ArgumentException("不支持的 HTTP 请求头。");
                request.Content=new StringContent(json,Encoding.UTF8,"application/json");
                using(var result=await http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,token).ConfigureAwait(false)) {
                    result.EnsureSuccessStatusCode();IEnumerable<string> sessions;if(result.Headers.TryGetValues("Mcp-Session-Id",out sessions))session=sessions.First();
                    if(notification)return null;
                    using(token.Register(result.Dispose))
                    using(var stream=await result.Content.ReadAsStreamAsync().ConfigureAwait(false)) {
                        var bytes=new byte[8192];var body=new StringBuilder();var decoder=Encoding.UTF8.GetDecoder();var chars=new char[8192];int count=0,n;
                        bool sse=result.Content.Headers.ContentType!=null&&result.Content.Headers.ContentType.MediaType=="text/event-stream";
                        while((n=await stream.ReadAsync(bytes,0,bytes.Length,token).ConfigureAwait(false))>0){count+=n;if(count>1024*1024)throw new IOException("MCP HTTP 响应超过 1 MiB。");int c=decoder.GetChars(bytes,0,n,chars,0);body.Append(chars,0,c);if(sse){foreach(var block in body.ToString().Replace("\r\n","\n").Split(new[]{"\n\n"},StringSplitOptions.RemoveEmptyEntries)){var data=String.Join("\n",block.Split('\n').Where(l=>l.StartsWith("data:")).Select(l=>l.Substring(5).TrimStart()));if(data.Length==0)continue;try{var item=Store.Json().Deserialize<Map>(data);object rid;if(item.TryGetValue("id",out rid)&&Convert.ToString(rid)==id.ToString()){response=item;break;}}catch(ArgumentException){}}if(response!=null)break;}}
                        if(!sse)response=Store.Json().Deserialize<Map>(body.ToString());
                    }
                }
            }
        }
        if(response==null)throw new IOException("MCP 未返回匹配的响应。");
        object error;if(response.TryGetValue("error",out error))throw new IOException("MCP 错误："+Diagnostics.SafeText(Store.Json().Serialize(error),headers.Values.ToArray()));
        object content;if(!response.TryGetValue("result",out content))throw new IOException("MCP 响应缺少 result。");return MapOf(content);
    }
    public async Task InitializeAsync(CancellationToken token) {
        await serial.WaitAsync(token).ConfigureAwait(false);
        try {
            if(initialized&&(process==null||!process.HasExited))return;
            if(initialized)Disconnect();
            var hello=await Rpc("initialize",new {protocolVersion=version,capabilities=new {},clientInfo=new {name="L1nyux Harness",version="1"}},false,token).ConfigureAwait(false);
            object negotiated;if(hello.TryGetValue("protocolVersion",out negotiated))version=Convert.ToString(negotiated);
            await Rpc("notifications/initialized",new {},true,token).ConfigureAwait(false);
            var discovered=new List<ToolSpec>();string cursor=null;
            for(int page=0;page<100;page++) {
                var listing=await Rpc("tools/list",cursor==null?(object)new {}:new {cursor=cursor},false,token).ConfigureAwait(false);
                foreach(Map tool in (IEnumerable)listing["tools"]) {
                    var annotation=tool.ContainsKey("annotations")?MapOf(tool["annotations"]):null;object read;
                    bool isWrite=annotation==null||!annotation.TryGetValue("readOnlyHint",out read)||!(read is bool)||!(bool)read;
                    if(isWrite&&!config.AllowWrite)continue;
                    discovered.Add(new ToolSpec {Name=Convert.ToString(tool["name"]),Description=tool.ContainsKey("description")?Convert.ToString(tool["description"]):"MCP tool",Source=config.Name,IsWrite=isWrite,ParametersSchemaJson=Store.Json().Serialize(tool["inputSchema"])});
                }
                cursor=listing.ContainsKey("nextCursor")?Convert.ToString(listing["nextCursor"]):null;if(String.IsNullOrEmpty(cursor))break;if(page==99)throw new IOException("MCP 工具分页过多。");
            }
            specs=discovered;initialized=true;
        }catch{Disconnect();throw;}finally{serial.Release();}
    }
    public IEnumerable<ToolSpec> ListTools(){return specs.ToArray();}
    // Bind each registry to the discovery that supplied its read/write annotations.
    // A reconnect requires a new registry before the replacement session can execute tools.
    sealed class Discovery : IToolProvider {
        readonly McpClient client;
        readonly List<ToolSpec> tools;
        internal Discovery(McpClient client,List<ToolSpec> tools){this.client=client;this.tools=tools;}
        public IEnumerable<ToolSpec> ListTools(){return tools.ToArray();}
        public Task<ToolCallResult> ExecuteAsync(ToolCallRequest request,ToolContext context,CancellationToken token) {
            return client.CallAsync(request,tools,token);
        }
    }
    internal IToolProvider Snapshot(){return new Discovery(this,specs);}
    public async Task<ToolCallResult> ExecuteAsync(ToolCallRequest request,ToolContext context,CancellationToken token) {
        await InitializeAsync(token).ConfigureAwait(false);
        return await CallAsync(request,specs,token).ConfigureAwait(false);
    }
    async Task<ToolCallResult> CallAsync(ToolCallRequest request,List<ToolSpec> discovered,CancellationToken token) {
        await serial.WaitAsync(token).ConfigureAwait(false);
        try {
            if(!initialized||specs!=discovered)throw new IOException("MCP 会话已更新，请在下一回合重新调用。");
            Map result;
            try {
                result=await Rpc("tools/call",new {name=request.Name,arguments=Store.Json().DeserializeObject(request.ArgumentsJson)},false,token).ConfigureAwait(false);
            } catch {Disconnect();throw;}
            return new ToolCallResult {CallId=request.CallId,Name=request.Name,IsError=result.ContainsKey("isError")&&Convert.ToBoolean(result["isError"]),Content=Store.Json().Serialize(result)};
        } finally {serial.Release();}
    }
    void Disconnect() {
        initialized=false;session=null;version="2025-06-18";
        if(process==null)return;
        try{if(!process.HasExited)process.Kill();}catch(InvalidOperationException){}catch(System.ComponentModel.Win32Exception){}
        process.Dispose();process=null;
    }
    public void Dispose(){Disconnect();http.Dispose();}
}
public sealed class McpClientPool : IDisposable {
    sealed class Entry {
        public McpClient Client;
        public string Key;
        public int Users;
        public bool Retired;
    }
    static readonly object gate=new object();
    static readonly Dictionary<Space,Dictionary<string,Entry>> pools=new Dictionary<Space,Dictionary<string,Entry>>();
    readonly List<Entry> leased=new List<Entry>();
    readonly Space mode;
    public McpClientPool(Space space){mode=space;}
    static Dictionary<string,Entry> ForMode(Space mode) {
        Dictionary<string,Entry> pool;
        if(!pools.TryGetValue(mode,out pool))pools.Add(mode,pool=new Dictionary<string,Entry>());
        return pool;
    }
    internal static void Reconcile(Space mode,IEnumerable<McpServerConfig> configs) {
        var active=new HashSet<string>(configs.Where(c=>c.Enabled).Select(c=>Store.Json().Serialize(c)));
        lock(gate) {
            var pool=ForMode(mode);
            foreach(var item in pool.Values.Where(e=>!active.Contains(e.Key)).ToArray()) {
                pool.Remove(item.Key);item.Retired=true;
                if(item.Users==0)item.Client.Dispose();
            }
        }
    }
    async Task<McpClient> Connect(McpServerConfig config,List<string> warnings,CancellationToken token) {
        try {
            Entry entry;
            lock(gate) {
                var pool=ForMode(mode);string key=Store.Json().Serialize(config);
                if(!pool.TryGetValue(key,out entry))pool.Add(key,entry=new Entry {Client=new McpClient(config,mode),Key=key});
                leased.Add(entry);entry.Users++;
            }
            using(var timeout=CancellationTokenSource.CreateLinkedTokenSource(token)) {
                timeout.CancelAfter(TimeSpan.FromSeconds(20));
                await entry.Client.InitializeAsync(timeout.Token).ConfigureAwait(false);
            }
            return entry.Client;
        } catch(Exception e) {
            token.ThrowIfCancellationRequested();
            if(warnings!=null)lock(warnings)warnings.Add(config.Name+"："+Diagnostics.SafeText(e.Message));
            Diagnostics.Log("mcp.connect","warn",config.Name+" 连接失败 ("+e.GetType().Name+"): "+Diagnostics.SafeText(e.Message));return null;
        }
    }
    public Task AddEnabledAsync(IEnumerable<McpServerConfig> configs,ToolRegistry registry,CancellationToken token) {
        return AddEnabledAsync(configs,registry,null,true,token);
    }
    internal async Task AddEnabledAsync(IEnumerable<McpServerConfig> configs,ToolRegistry registry,List<string> warnings,bool reconcile,CancellationToken token) {
        var enabled=configs.Where(c=>c.Enabled).ToArray();
        if(reconcile)Reconcile(mode,enabled);
        var clients=await Task.WhenAll(enabled.Select(c=>Connect(c,warnings,token))).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        foreach(var client in clients.Where(c=>c!=null)) {
            try {registry.Add(client.Snapshot());}catch(InvalidOperationException e){if(warnings!=null)lock(warnings)warnings.Add(Diagnostics.SafeText(e.Message));Diagnostics.Log("mcp.tools","warn",e.Message);}
        }
    }
    public void Dispose() {
        lock(gate) {
            foreach(var entry in leased)if(--entry.Users==0&&entry.Retired)entry.Client.Dispose();
            leased.Clear();
        }
    }
}
}
