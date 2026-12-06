using System;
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
public sealed class AnthropicTransport : IModelTransport {
    readonly ProviderPreset preset;
    readonly HttpClient client;
    readonly OnlineTimeouts limits;
    readonly Action<int> diagnosticHeaders;

    public AnthropicTransport(ProviderPreset provider,HttpClient httpClient=null) : this(provider,httpClient,OnlineTimeouts.Default) {}
    internal AnthropicTransport(ProviderPreset provider,HttpClient httpClient,OnlineTimeouts limits) : this(provider,httpClient,limits,null) {}
    internal AnthropicTransport(ProviderPreset provider,HttpClient httpClient,OnlineTimeouts limits,Action<int> diagnosticHeaders) {
        if(provider==null)throw new ArgumentNullException("provider");
        preset=Store.Json().Deserialize<ProviderPreset>(Store.Json().Serialize(provider));
        preset.Protocol="anthropic";
        client=httpClient??Engine.ClientFor(preset.UseSystemProxy);
        this.limits=limits;
        this.diagnosticHeaders=diagnosticHeaders;
    }

    public async Task<TransportResult> StreamAsync(ChatRequest req,Action<StreamEvent> onEvent,CancellationToken token) {
        token.ThrowIfCancellationRequested();
        var body=BuildRequest(req);
        var watch=Stopwatch.StartNew();
        int context=Engine.Context(req.Messages.ToList());
        var response=await OpenAiCompatTransport.Connect(preset,client,"messages",Store.Json().Serialize(body),
            req.Messages.Any(m=>m.Media!=null&&m.Media.Count>0),token,limits,diagnosticHeaders).ConfigureAwait(false);
        return await OnlineStreamDeadline.ReadResponse(response,limits,token,(reader,deadline)=>ReadMessages(reader,context,onEvent,deadline,watch)).ConfigureAwait(false);
    }

    internal Map BuildRequest(ChatRequest req) {
        if(req==null||req.Messages==null)throw new ArgumentException("请求消息不能为空。");
        string model=String.IsNullOrWhiteSpace(req.Model)?preset.Model:req.Model;
        if(String.IsNullOrWhiteSpace(model))throw new ArgumentException("请先选择模型。");
        int budget=req.MaxTokens==0?preset.MaxTokens:req.MaxTokens;
        if(budget<=0)throw new ArgumentException("最大输出必须大于零。");
        var body=new Map{{"model",model},{"max_tokens",budget},{"stream",true}};
        if(!req.DisableThinking&&preset.AnthropicThinking=="adaptive")body["thinking"]=new {type="adaptive"};
        else if(!req.DisableThinking&&preset.AnthropicThinking=="enabled") {
            if(preset.ThinkingBudget<1024||preset.ThinkingBudget>=budget)
                throw new ArgumentException("Thinking 预算须至少 1024 tokens，并小于最大输出。");
            body["thinking"]=new {type="enabled",budget_tokens=preset.ThinkingBudget};
        } else if(!preset.OmitTemperature&&!req.DisableThinking) {
            double temperature=req.Temperature==-1?preset.Temperature:req.Temperature;
            if(Double.IsNaN(temperature)||temperature<0||temperature>1)throw new ArgumentException("Anthropic Temperature 须介于 0 和 1。");
            body["temperature"]=temperature;
        }
        if(req.Stop!=null&&req.Stop.Length>0)body["stop_sequences"]=req.Stop;

        var system=new List<Map>();var turns=new List<Map>();var tools=new List<Map>();
        foreach(var message in req.Messages) {
            if(message.role=="system"||message.role=="developer") {
                if(!String.IsNullOrWhiteSpace(message.content))system.Add(TextBlock(message.content));
                continue;
            }
            string role=message.role=="tool"?"user":message.role;
            if(role!="user"&&role!="assistant")throw new ArgumentException("Anthropic 请求包含未知消息角色。");
            var blocks=MessageBlocks(message).ToList();
            if(blocks.Count==0)continue;
            if(turns.Count>0&&Equals(turns.Last()["role"],role))((List<object>)turns.Last()["content"]).AddRange(blocks);
            else turns.Add(new Map{{"role",role},{"content",blocks}});
        }
        if(!String.IsNullOrWhiteSpace(req.ToolsJson)) {
            foreach(var tool in Store.Json().Deserialize<Map[]>(req.ToolsJson)) {
                var function=OpenAiCompatTransport.Obj(tool,"function");
                if(function==null)throw new ArgumentException("Anthropic 请求包含无效工具定义。");
                tools.Add(new Map{{"name",function["name"]},{"description",OpenAiCompatTransport.Str(function,"description")},{"input_schema",function["parameters"]}});
            }
        }
        if(system.Count>0)body["system"]=system;
        if(tools.Count>0)body["tools"]=tools;
        if(preset.CachePrompt) {
            // Anthropic orders its cache prefix as tools, system, then messages.
            Map last=system.LastOrDefault()??tools.LastOrDefault();
            if(last!=null)last["cache_control"]=new {type="ephemeral"};
            else body["cache_control"]=new {type="ephemeral"};
        }
        body["messages"]=turns;
        return body;
    }

    static Map TextBlock(string text) {return new Map{{"type","text"},{"text",text}};}
    static IEnumerable<object> MessageBlocks(Message message) {
        if(message.role=="tool") {
            yield return new {type="tool_result",tool_use_id=message.tool_call_id,content=message.content??"",is_error=message.ToolError};
            yield break;
        }
        if(message.ProviderBlocks!=null) {
            foreach(object block in message.ProviderBlocks)yield return block;
            yield break;
        }
        if(!String.IsNullOrWhiteSpace(message.content))yield return TextBlock(message.content);
        if(message.Media!=null)foreach(var file in message.Media) {
            string mime=MediaFiles.Mime(file.RelativePath);
            bool image=mime=="image/jpeg"||mime=="image/png"||mime=="image/gif"||mime=="image/webp";
            if(!image&&mime!="application/pdf") {
                if(!message.Historical)throw new InvalidOperationException("Anthropic Messages 支持图片和 PDF 附件。无法发送："+file.RelativePath);
                yield return TextBlock("[历史附件未随 Anthropic 请求发送] "+file.RelativePath);
                continue;
            }
            yield return TextBlock(file.RelativePath);
            yield return new {type=image?"image":"document",source=new {type="base64",media_type=mime,data=Convert.ToBase64String(Store.LoadMedia(file))}};
        }
        if(message.tool_calls!=null)foreach(var call in Store.Json().Deserialize<Map[]>(Store.Json().Serialize(message.tool_calls))) {
            var function=OpenAiCompatTransport.Obj(call,"function");
            string rawArgs=function==null?"":OpenAiCompatTransport.Str(function,"arguments");
            var inputObj=String.IsNullOrWhiteSpace(rawArgs)?new Map():(Store.Json().Deserialize<Map>(rawArgs)??new Map());
            yield return new {type="tool_use",id=call["id"],name=function["name"],input=inputObj};
        }
    }

    sealed class Block {
        internal readonly Map Fields;
        internal readonly string Type;
        internal readonly StringBuilder Text=new StringBuilder(),Signature=new StringBuilder(),Arguments=new StringBuilder();
        internal bool Closed;
        internal Block(Map fields) {
            Fields=fields;Type=OpenAiCompatTransport.Str(fields,"type");
            Text.Append(OpenAiCompatTransport.Str(fields,Type=="thinking"?"thinking":"text"));
            Signature.Append(OpenAiCompatTransport.Str(fields,"signature"));
        }
    }

    static async Task<TransportResult> ReadMessages(TextReader reader,int context,Action<StreamEvent> onEvent,OnlineStreamDeadline deadline,Stopwatch watch) {
        var blocks=new SortedDictionary<int,Block>();var result=new TransportResult();
        var data=new StringBuilder();var answer=new StringBuilder();var reasoning=new StringBuilder();
        long first=-1,input=-1,created=0,read=0;
        bool done=false;
        Action<StreamEvent> emit=e=>{if(onEvent!=null)onEvent(e);};
        Action progress=()=>{deadline.Progress();if(first<0)first=watch.ElapsedMilliseconds;};
        Action<string,bool> text=(value,thought)=>{
            if(value.Length==0)return;
            progress();
            (thought?reasoning:answer).Append(value);
            emit(new StreamEvent{Kind=thought?StreamEventKind.ReasoningDelta:StreamEventKind.ContentDelta,Text=value});
        };
        Action<Map> usage=values=>{
            if(values==null)return;
            OpenAiCompatTransport.Number(values,"input_tokens",n=>input=n);
            OpenAiCompatTransport.Number(values,"cache_creation_input_tokens",n=>created=n);
            OpenAiCompatTransport.Number(values,"cache_read_input_tokens",n=>read=n);
            OpenAiCompatTransport.Number(values,"output_tokens",n=>result.Usage.CompletionTokens=n);
            result.Usage.PromptTokens=input<0?-1:checked(input+created+read);
            result.Usage.CachedTokens=read;
            emit(new StreamEvent{Kind=StreamEventKind.Usage,PromptTokens=result.Usage.PromptTokens,CompletionTokens=result.Usage.CompletionTokens,CachedTokens=read});
        };
        Action<string> dispatch=payload=>{
            deadline.Check();
            var frame=Store.Json().Deserialize<Map>(payload);
            switch(OpenAiCompatTransport.Str(frame,"type")) {
                case "message_start": usage(OpenAiCompatTransport.Obj(OpenAiCompatTransport.Obj(frame,"message"),"usage"));break;
                case "message_delta":
                    string stop=OpenAiCompatTransport.Str(OpenAiCompatTransport.Obj(frame,"delta"),"stop_reason");
                    if(stop.Length>0&&stop!=result.FinishReason){deadline.Progress(false);result.FinishReason=stop;}
                    usage(OpenAiCompatTransport.Obj(frame,"usage"));break;
                case "content_block_start":
                case "content_block_delta":
                case "content_block_stop":
                    ReadBlock(frame,blocks,text,emit,progress,deadline);break;
                case "message_stop": done=true;break;
                case "error":
                    string errorMessage=Diagnostics.SafeText(OpenAiCompatTransport.Str(OpenAiCompatTransport.Obj(frame,"error"),"message"));
                    throw new InvalidOperationException(
                        String.IsNullOrWhiteSpace(errorMessage)?"Anthropic 在生成过程中报告错误。":"Anthropic 在生成过程中报告错误："+errorMessage);
            }
        };
        string line;
        while(!done&&(line=await deadline.ReadLine(reader).ConfigureAwait(false))!=null) {
            if(line.StartsWith("data:",StringComparison.Ordinal)) {
                if(data.Length>0)data.Append('\n');
                data.Append(line.Substring(line.Length>5&&line[5]==' '?6:5));
                if(data.Length>4194304)throw new InvalidDataException("Anthropic 流事件超过 4 MiB。");
            }
            if(line.Length!=0||data.Length==0)continue;
            dispatch(data.ToString());data.Clear();
        }
        if(!done&&data.Length>0)dispatch(data.ToString());
        deadline.Check();
        if(!done||blocks.Values.Any(b=>!b.Closed))
            throw new OnlineStreamException(OnlineFailure.StreamInterrupted,"Anthropic 回复流提前断开，回复未完整结束。");
        var retained=new List<object>();
        foreach(var pair in blocks) {
            var block=pair.Value;
            switch(block.Type) {
                case "text": block.Fields["text"]=block.Text.ToString();break;
                case "thinking": block.Fields["thinking"]=block.Text.ToString();block.Fields["signature"]=block.Signature.ToString();break;
                case "redacted_thinking": break;
                case "tool_use":
                    if(result.FinishReason!="tool_use")continue;
                    Map args;
                    try {args=block.Arguments.Length>0?Store.Json().Deserialize<Map>(block.Arguments.ToString()):OpenAiCompatTransport.Obj(block.Fields,"input");}
                    catch(ArgumentException e){throw new InvalidDataException("Anthropic 返回了无效的工具调用参数。",e);}
                    string id=OpenAiCompatTransport.Str(block.Fields,"id"),name=OpenAiCompatTransport.Str(block.Fields,"name");
                    if(args==null||id.Length==0||name.Length==0)throw new InvalidDataException("Anthropic 返回了不完整的工具调用。");
                    block.Fields["input"]=args;
                    result.ToolCalls.Add(new TransportToolCall{Index=pair.Key,Id=id,Name=name,ArgumentsJson=Store.Json().Serialize(args)});
                    break;
                default: continue;
            }
            retained.Add(block.Fields);
        }
        result.ProviderBlocks=retained.ToArray();result.Answer=answer.ToString();result.Reasoning=reasoning.ToString();
        result.Usage.Estimated=input<0||result.Usage.CompletionTokens<0;
        if(input<0)result.Usage.PromptTokens=context;
        if(result.Usage.CompletionTokens<0)result.Usage.CompletionTokens=Engine.Tokens(result.Answer)+Engine.Tokens(result.Reasoning);
        long total=watch.ElapsedMilliseconds,gen=first<0?0:Math.Max(0,total-first);
        result.Metrics=new TurnMetrics{TotalMs=total,TtftMs=Math.Max(0,first),GenMs=gen,TokensPerSec=gen==0?0:result.Usage.CompletionTokens*1000.0/gen};
        emit(new StreamEvent{Kind=StreamEventKind.Done,FinishReason=result.FinishReason});
        return result;
    }

    static void ReadBlock(Map frame,SortedDictionary<int,Block> blocks,Action<string,bool> text,Action<StreamEvent> emit,
        Action progress,OnlineStreamDeadline deadline) {
        int index;
        if(!Int32.TryParse(OpenAiCompatTransport.Str(frame,"index"),out index)||index<0)
            throw new InvalidDataException("Anthropic 内容块索引无效。");
        string type=OpenAiCompatTransport.Str(frame,"type");
        Block block;
        if(type=="content_block_start") {
            var fields=OpenAiCompatTransport.Obj(frame,"content_block");
            if(fields==null||blocks.ContainsKey(index))throw new InvalidDataException("Anthropic 内容块无效。");
            block=new Block(fields);blocks.Add(index,block);
            if(block.Type=="text"||block.Type=="thinking")text(block.Text.ToString(),block.Type=="thinking");
            if(block.Type=="redacted_thinking"&&OpenAiCompatTransport.Str(fields,"data").Length>0)deadline.Progress();
            if(block.Type=="tool_use") {
                progress();emit(new StreamEvent{Kind=StreamEventKind.ToolCallDelta,ToolCallIndex=index,
                    ToolCallId=OpenAiCompatTransport.Str(fields,"id"),ToolName=OpenAiCompatTransport.Str(fields,"name")});
            }
            return;
        }
        if(!blocks.TryGetValue(index,out block)||block.Closed)throw new InvalidDataException("Anthropic 内容块顺序无效。");
        if(type=="content_block_stop") {block.Closed=true;deadline.Progress(false);return;}
        var delta=OpenAiCompatTransport.Obj(frame,"delta");
        string value;
        switch(OpenAiCompatTransport.Str(delta,"type")) {
            case "text_delta": value=OpenAiCompatTransport.Str(delta,"text");block.Text.Append(value);text(value,false);break;
            case "thinking_delta": value=OpenAiCompatTransport.Str(delta,"thinking");block.Text.Append(value);text(value,true);break;
            case "signature_delta":
                value=OpenAiCompatTransport.Str(delta,"signature");block.Signature.Append(value);
                if(value.Length>0)deadline.Progress(false);break;
            case "input_json_delta":
                value=OpenAiCompatTransport.Str(delta,"partial_json");block.Arguments.Append(value);
                if(value.Length>0)progress();
                emit(new StreamEvent{Kind=StreamEventKind.ToolCallDelta,ToolCallIndex=index,ToolArgsDelta=value});break;
        }
    }
}
}
