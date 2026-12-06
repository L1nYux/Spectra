using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Map=System.Collections.Generic.Dictionary<string,object>;

namespace L1nyux {
public enum StreamEventKind { ContentDelta, ReasoningDelta, ToolCallDelta, Usage, Done }
public sealed class StreamEvent {
    public StreamEventKind Kind {get;set;}
    public string Text {get;set;}
    public int ToolCallIndex {get;set;}
    public string ToolCallId {get;set;}
    public string ToolName {get;set;}
    public string ToolArgsDelta {get;set;}
    public string FinishReason {get;set;}
    public long PromptTokens {get;set;}
    public long CompletionTokens {get;set;}
    public long CachedTokens {get;set;}
}
public sealed class ChatRequest {
    internal bool DisableThinking;
    public IList<Message> Messages {get;set;}
    public string Model {get;set;}
    public string ToolsJson {get;set;}
    public int MaxTokens {get;set;}
    public double Temperature {get;set;}
    public string[] Stop {get;set;}
    // Zero budget and Temperature=-1 inherit the provider's saved defaults.
    public ChatRequest() {Messages=new List<Message>();Temperature=-1;}
}
public sealed class TransportToolCall {
    public int Index {get;set;}
    public string Id {get;set;}
    public string Name {get;set;}
    public string ArgumentsJson {get;set;}
    public TransportToolCall() {Id="";Name="";ArgumentsJson="";}
}
public sealed class TransportUsage {
    public long PromptTokens {get;set;}
    public long CompletionTokens {get;set;}
    public long CachedTokens {get;set;}
    public bool Estimated {get;set;}
    public TransportUsage() {PromptTokens=-1;CompletionTokens=-1;}
}
public sealed class TransportResult {
    internal object[] ProviderBlocks;
    public string Answer {get;set;}
    public string Reasoning {get;set;}
    public List<TransportToolCall> ToolCalls {get;set;}
    public string FinishReason {get;set;}
    public TransportUsage Usage {get;set;}
    public TurnMetrics Metrics {get;set;}
    public TransportResult() {Answer="";Reasoning="";FinishReason="";ToolCalls=new List<TransportToolCall>();Usage=new TransportUsage();Metrics=new TurnMetrics();}
}
public interface IModelTransport {
    Task<TransportResult> StreamAsync(ChatRequest req,Action<StreamEvent> onEvent,CancellationToken token);
}
public sealed class OpenAiCompatTransport : IModelTransport {
    readonly ProviderPreset preset;
    readonly HttpClient client;
    readonly OnlineTimeouts limits;
    readonly Action<int> diagnosticHeaders;
    public OpenAiCompatTransport(ProviderPreset provider) : this(provider,null) {}
    // Injected clients remain owned by the caller; normal operation uses the two shared clients.
    public OpenAiCompatTransport(ProviderPreset provider,HttpClient httpClient) : this(provider,httpClient,OnlineTimeouts.Default) {}
    internal OpenAiCompatTransport(ProviderPreset provider,HttpClient httpClient,OnlineTimeouts limits) : this(provider,httpClient,limits,null) {}
    internal OpenAiCompatTransport(ProviderPreset provider,HttpClient httpClient,OnlineTimeouts limits,Action<int> diagnosticHeaders) {
        if(provider==null)throw new ArgumentNullException("provider");
        preset=Store.Json().Deserialize<ProviderPreset>(Store.Json().Serialize(provider));
        client=httpClient??Engine.ClientFor(preset.UseSystemProxy);
        this.limits=limits;
        this.diagnosticHeaders=diagnosticHeaders;
    }
    internal static string Str(Map obj,string key) {object v;return obj!=null && obj.TryGetValue(key,out v) && v!=null?Convert.ToString(v,CultureInfo.InvariantCulture):"";}
    internal static Map Obj(Map obj,string key) {object v;return obj!=null && obj.TryGetValue(key,out v)?v as Map:null;}
    internal static IEnumerable<Map> Items(Map obj,string key) {
        object v;var values=obj!=null && obj.TryGetValue(key,out v)?v as IEnumerable:null;
        return values==null?Enumerable.Empty<Map>():values.Cast<object>().OfType<Map>();
    }
    internal static void Number(Map obj,string key,Action<long> assign) {long n;if(Int64.TryParse(Str(obj,key),out n) && n>=0)assign(n);}
    static bool RetryStatus(int status) {return status==429 || status==502 || status==503 || status==504;}
    static TimeSpan RetryDelay(HttpResponseMessage response,int attempt) {
        if(response!=null && response.Headers.RetryAfter!=null) {
            var retry=response.Headers.RetryAfter;
            var delay=retry.Delta??(retry.Date.HasValue?retry.Date.Value-DateTimeOffset.UtcNow:TimeSpan.Zero);
            if(delay<TimeSpan.Zero)delay=TimeSpan.Zero;
            var cap=TimeSpan.FromSeconds(30);
            if(delay>cap)delay=cap;
            return delay;
        }
        return TimeSpan.FromMilliseconds(250*Math.Pow(2,attempt));
    }
    static async Task<HttpResponseMessage> SendForHeaders(HttpClient client,HttpRequestMessage request,TimeSpan limit,CancellationToken token) {
        using(var headers=CancellationTokenSource.CreateLinkedTokenSource(token)) {
            headers.CancelAfter(limit);
            try {
                return await OnlineStreamDeadline.WaitAsync(client.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,headers.Token),
                    headers.Token,late=>late.Dispose()).ConfigureAwait(false);
            } catch(OperationCanceledException) {
                token.ThrowIfCancellationRequested();
                if(!headers.IsCancellationRequested)throw;
                throw new OnlineStreamException(OnlineFailure.ResponseHeadersTimeout,"等待 API 响应头超时。");
            }
        }
    }
    internal static async Task<HttpResponseMessage> Connect(ProviderPreset preset,HttpClient client,string path,string payload,bool hasMedia,
        CancellationToken token,OnlineTimeouts limits=null,Action<int> diagnosticHeaders=null) {
        var address=Engine.OnlineAddress(preset.Endpoint,path);
        var secret=Store.Decrypt(preset.ProtectedKey);
        var custom=OnlineProviders.ParseHeaders(Store.Decrypt(preset.ProtectedHeaders));
        var headerLimit=(limits??OnlineTimeouts.Default).Headers;
        for(int attempt=0;;attempt++) {
            token.ThrowIfCancellationRequested();
            HttpResponseMessage response=null;
            try {
                using(var request=new HttpRequestMessage(payload==null?HttpMethod.Get:HttpMethod.Post,address)) {
                    if(payload!=null)request.Content=new StringContent(payload,Encoding.UTF8,"application/json");
                    if(preset.Protocol=="anthropic") {
                        request.Headers.Add("anthropic-version","2023-06-01");
                        if(!String.IsNullOrEmpty(secret))request.Headers.Add("x-api-key",secret);
                    } else if(!String.IsNullOrEmpty(secret))request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",secret);
                    foreach(var header in custom)request.Headers.TryAddWithoutValidation(header.Key,header.Value);
                    response=await SendForHeaders(client,request,headerLimit,token).ConfigureAwait(false);
                }
            } catch(OnlineStreamException){throw;}
            catch(Exception error) {
                if(!(error is HttpRequestException || error is IOException || error is OperationCanceledException))throw;
                token.ThrowIfCancellationRequested();
                if(diagnosticHeaders!=null||attempt>=2)throw new OnlineStreamException(OnlineFailure.ConnectionFailed,"未能连接 API，请检查 HTTPS 地址和网络。",error);
            }
            if(diagnosticHeaders!=null) {
                int status=(int)response.StatusCode;
                try {diagnosticHeaders(status);}
                catch {response.Dispose();throw;}
                if(response.IsSuccessStatusCode)return response;
                response.Dispose();
                // Diagnostic callers consume status codes only and never read or log an error body.
                throw new DiagnosticHttpException(status);
            }
            if(response!=null && response.IsSuccessStatusCode)return response;
            if(response!=null && (!RetryStatus((int)response.StatusCode) || attempt>=2)) {
                int code=(int)response.StatusCode;
                string detail="";
                var secrets=new List<string>();
                if(!String.IsNullOrEmpty(secret))secrets.Add(secret);
                secrets.AddRange(custom.Values);
                using(response)
                using(var errorBody=CancellationTokenSource.CreateLinkedTokenSource(token)) {
                    errorBody.CancelAfter(TimeSpan.FromSeconds(3));
                    try {detail=await Engine.OnlineError(response.Content,errorBody.Token,secrets.ToArray()).ConfigureAwait(false);}
                    catch(OperationCanceledException){token.ThrowIfCancellationRequested();}
                }
                token.ThrowIfCancellationRequested();
                string tip=code==401 || code==403?"请检查 API Key 和模型权限。":code==404?"请检查基础地址及模型名称。":code==429?"请检查额度或稍后重试。":code>=300 && code<400?"已阻止重定向，请填写最终地址。":"请检查模型配置和服务端日志。";
                if(hasMedia&&(code==400||code==413||code==415||code==422))tip="请确认当前模型和接口支持该附件类型，并检查文件大小限制。";
                string message="服务返回 HTTP "+code+"。"+tip+(detail.Length==0?"":" 服务端信息："+detail);
                Diagnostics.Log("online.http","error",message,new Map {{"status",code}});
                throw new InvalidOperationException(message);
            }
            TimeSpan delay=RetryDelay(response,attempt);
            if(response!=null)response.Dispose();
            await Task.Delay(delay,token).ConfigureAwait(false);
        }
    }
    public async Task<TransportResult> StreamAsync(ChatRequest req,Action<StreamEvent> onEvent,CancellationToken token) {
        if(req==null || req.Messages==null)throw new ArgumentException("请求消息不能为空。");
        token.ThrowIfCancellationRequested();
        string model=String.IsNullOrWhiteSpace(req.Model)?preset.Model:req.Model;
        if(String.IsNullOrWhiteSpace(model))throw new ArgumentException("请先选择模型。");
        int maxTokens=req.MaxTokens==0?preset.MaxTokens:req.MaxTokens;
        double temperature=req.Temperature==-1?preset.Temperature:req.Temperature;
        if(maxTokens<=0 || Double.IsNaN(temperature) || Double.IsInfinity(temperature) || temperature<0 || temperature>2)
            throw new ArgumentException("最大输出必须大于零，Temperature 必须介于 0 和 2。");
        var messages=req.Messages.Select(m=>{
            var entry=new Map {{"role",m.role},{"content",m.content}};
            if(m.Media!=null&&m.Media.Count>0) {
                var parts=new List<object> {new {type="text",text=m.content}};
                foreach(var file in m.Media) {
                    parts.Add(new {type="text",text=file.RelativePath});
                    parts.Add(MediaFiles.Part(file));
                }
                entry["content"]=parts;
            }
            if(m.tool_calls!=null)entry["tool_calls"]=m.tool_calls;
            if(m.tool_call_id!=null)entry["tool_call_id"]=m.tool_call_id;
            return entry;
        }).ToArray();
        var body=new Map {{"model",model},{"messages",messages},{"stream",true},
            {preset.UseMaxCompletionTokens?"max_completion_tokens":"max_tokens",maxTokens}};
        if(!preset.OmitTemperature)body["temperature"]=temperature;
        if(!String.IsNullOrWhiteSpace(preset.ReasoningEffort))body["reasoning_effort"]=preset.ReasoningEffort;
        if(preset.SendStreamOptions)body["stream_options"]=new {include_usage=true};
        if(req.Stop!=null && req.Stop.Length>0)body["stop"]=req.Stop;
        if(!String.IsNullOrWhiteSpace(req.ToolsJson)) {
            object parsed=Store.Json().DeserializeObject(req.ToolsJson);
            if(!(parsed is object[]))throw new ArgumentException("ToolsJson 必须为工具定义数组。");
            body["tools"]=parsed;
        }
        var clock=Stopwatch.StartNew();
        int context=Engine.Context(req.Messages.ToList());
        var response=await Connect(preset,client,"chat/completions",Store.Json().Serialize(body),req.Messages.Any(m=>m.Media!=null&&m.Media.Count>0),token,limits,diagnosticHeaders).ConfigureAwait(false);
        return await OnlineStreamDeadline.ReadResponse(response,limits,token,(reader,deadline)=>Parse(reader,context,onEvent,deadline,clock)).ConfigureAwait(false);
    }
    // TextReader entry point is shared by the legacy Engine.ReadStream API and offline fixtures.
    public static async Task<TransportResult> ReadStreamAsync(TextReader reader,int context,Action<StreamEvent> onEvent,CancellationToken token) {
        using(var deadline=new OnlineStreamDeadline(OnlineTimeouts.Default,token)) {
            try {return await Parse(reader,context,onEvent,deadline,Stopwatch.StartNew()).ConfigureAwait(false);}
            catch(OperationCanceledException){deadline.Check();throw;}
        }
    }
    static Map TryFrame(string text) {
        try {return Store.Json().Deserialize<Map>(text);}catch(ArgumentException){return null;}catch(InvalidOperationException){return null;}
    }
    static async Task<TransportResult> Parse(TextReader reader,int context,Action<StreamEvent> onEvent,OnlineStreamDeadline deadline,Stopwatch clock) {
        var result=new TransportResult();var answer=new StringBuilder();var reasoning=new StringBuilder();
        var calls=new SortedDictionary<int,TransportToolCall>();bool done=false;long first=-1;
        Action<StreamEvent> emit=e=>{if(onEvent!=null)onEvent(e);};
        Action progress=()=>{deadline.Progress();if(first<0)first=clock.ElapsedMilliseconds;};
        Action<Map> dispatch=data=>{
            deadline.Check();
            object error;
            if(data==null || (data.TryGetValue("error",out error) && error!=null))
                throw new InvalidOperationException("模型在生成过程中报告错误。请检查模型服务。");
            var choice=Items(data,"choices").FirstOrDefault();var delta=Obj(choice,"delta");
            string content=Str(delta,"content");string thought=Str(delta,"reasoning_content");
            if(thought.Length==0)thought=Str(delta,"reasoning");
            if(content.Length>0 || thought.Length>0)progress();
            if(thought.Length>0) {reasoning.Append(thought);emit(new StreamEvent {Kind=StreamEventKind.ReasoningDelta,Text=thought});}
            if(content.Length>0) {answer.Append(content);emit(new StreamEvent {Kind=StreamEventKind.ContentDelta,Text=content});}
            foreach(var part in Items(delta,"tool_calls")) {
                int index=0;
                string rawIndex=Str(part,"index");
                if(part.ContainsKey("index") && rawIndex.Length>0) {
                    if(!Int32.TryParse(rawIndex,out index) || index<0)throw new InvalidDataException("工具调用缺少有效 index。");
                }
                TransportToolCall call;
                if(!calls.TryGetValue(index,out call)) {call=new TransportToolCall {Index=index};calls.Add(index,call);}
                var function=Obj(part,"function");string id=Str(part,"id"),name=Str(function,"name"),args=Str(function,"arguments");
                if(id.Length>0||name.Length>0||args.Length>0)progress();
                if(id.Length>0 && !(call.Id.Length>=2 && call.Id==id))call.Id+=id;
                if(name.Length>0 && !(call.Name.Length>=2 && call.Name==name))call.Name+=name;
                call.ArgumentsJson+=args;
                emit(new StreamEvent {Kind=StreamEventKind.ToolCallDelta,ToolCallIndex=index,ToolCallId=id,ToolName=name,ToolArgsDelta=args});
            }
            string finish=Str(choice,"finish_reason");
            if(finish.Length>0&&finish!=result.FinishReason){deadline.Progress(false);result.FinishReason=finish;}
            var usage=Obj(data,"usage");
            if(usage!=null) {
                Number(usage,"prompt_tokens",n=>result.Usage.PromptTokens=n);
                Number(usage,"completion_tokens",n=>result.Usage.CompletionTokens=n);
                Number(Obj(usage,"prompt_tokens_details"),"cached_tokens",n=>result.Usage.CachedTokens=n);
                emit(new StreamEvent {Kind=StreamEventKind.Usage,PromptTokens=result.Usage.PromptTokens,CompletionTokens=result.Usage.CompletionTokens,CachedTokens=result.Usage.CachedTokens});
            }
        };
        var dataLines=new StringBuilder();string line;
        while(!done && (line=await deadline.ReadLine(reader).ConfigureAwait(false))!=null) {
            if(line.Length==0) {
                if(dataLines.Length>0) {dispatch(Store.Json().Deserialize<Map>(dataLines.ToString()));dataLines.Clear();}
                continue;
            }
            if(!line.StartsWith("data:",StringComparison.Ordinal) && line!="data")continue;
            string value=line=="data"?"":line.Substring(5);if(value.StartsWith(" ",StringComparison.Ordinal))value=value.Substring(1);
            // Some compatible endpoints omit the required blank line between JSON events.
            if(dataLines.Length>0)dataLines.Append('\n');dataLines.Append(value);
            string payload=dataLines.ToString();
            if(payload.Trim()=="[DONE]"){done=true;dataLines.Clear();continue;}
            var frame=TryFrame(payload);
            if(frame!=null){dispatch(frame);dataLines.Clear();}
        }
        if(!done && dataLines.Length>0)dispatch(Store.Json().Deserialize<Map>(dataLines.ToString()));
        deadline.Check();
        if(!done)throw new OnlineStreamException(OnlineFailure.StreamInterrupted,"回复流提前断开，未收到结束事件。");
        if(calls.Count>0&&(result.FinishReason=="length"||result.FinishReason=="content_filter"))
            throw new OnlineStreamException(OnlineFailure.StreamInterrupted,"服务在工具调用完成前结束了回复。请调整请求或输出预算后重试。");
        result.Answer=answer.ToString();result.Reasoning=reasoning.ToString();result.ToolCalls=calls.Values.ToList();
        result.Usage.Estimated=result.Usage.PromptTokens<0 || result.Usage.CompletionTokens<0;
        if(result.Usage.PromptTokens<0)result.Usage.PromptTokens=context;
        if(result.Usage.CompletionTokens<0)result.Usage.CompletionTokens=Engine.Tokens(result.Answer)+Engine.Tokens(result.Reasoning)+calls.Values.Sum(c=>Engine.Tokens(c.ArgumentsJson)+Engine.Tokens(c.Name));
        long total=clock.ElapsedMilliseconds;
        result.Metrics=new TurnMetrics {TtftMs=Math.Max(0,first),TotalMs=total,GenMs=first<0?0:Math.Max(0,total-first),
            TokensPerSec=result.Usage.CompletionTokens*1000.0/Math.Max(1,total-Math.Max(0,first))};
        emit(new StreamEvent {Kind=StreamEventKind.Done,FinishReason=result.FinishReason});
        return result;
    }
}
}
