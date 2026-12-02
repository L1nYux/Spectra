using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace L1nyux {
// One instance per response. R and T have independent UTF-8 decoder state:
// token pieces may split a code point, including across interleaved channels.
internal sealed class LocalResponse {
    readonly Profile profile;
    readonly string draft;
    readonly Action<string> contentCallback,reasoningCallback;
    readonly Action<TransportToolCall> toolCallback;
    readonly StringBuilder content=new StringBuilder(),reasoning=new StringBuilder();
    readonly Decoder contentDecoder=new UTF8Encoding(false,true).GetDecoder();
    readonly Decoder reasoningDecoder=new UTF8Encoding(false,true).GetDecoder();
    readonly TurnMetrics metrics=new TurnMetrics();
    int prompt=-1,toolCount;
    bool measured,finished,contentRevised,reasoningRevised;
    Exception callbackError;

    internal LocalResponse(Profile profile,string draft,Action<string> onContent,Action<string> onReasoning)
        : this(profile,draft,onContent,onReasoning,null) {}

    internal LocalResponse(Profile profile,string draft,Action<string> onContent,Action<string> onReasoning,Action<TransportToolCall> onTool) {
        this.profile=profile;this.draft=draft;contentCallback=onContent;reasoningCallback=onReasoning;toolCallback=onTool;
    }
    internal static byte[] ReadFrame(BinaryReader reader,out char type) {
        type=(char)reader.ReadByte();
        int size=reader.ReadInt32();
        if(size<0 || size>1048576)throw Invalid();
        var bytes=reader.ReadBytes(size);
        if(bytes.Length!=size)throw new EndOfStreamException();
        return bytes;
    }
    static InvalidDataException Invalid() {return new InvalidDataException("本地引擎返回的数据格式无效。");}
    static int Count(byte[] bytes) {
        int n;
        if(!Int32.TryParse(Encoding.ASCII.GetString(bytes),NumberStyles.None,CultureInfo.InvariantCulture,out n))throw Invalid();
        return n;
    }
    static double Number(Dictionary<string,object> values,string key) {
        object value;
        if(!values.TryGetValue(key,out value) || !(value is int || value is long || value is decimal || value is double))throw Invalid();
        double n=Convert.ToDouble(value,CultureInfo.InvariantCulture);
        if(Double.IsNaN(n) || Double.IsInfinity(n) || n<0)throw Invalid();
        return n;
    }
    static long Milliseconds(Dictionary<string,object> values,string key) {
        double n=Number(values,key);
        if(n>=Int64.MaxValue || n!=Math.Truncate(n))throw Invalid();
        return (long)n;
    }
    void Text(byte[] bytes,bool isReasoning,bool flush) {
        var decoder=isReasoning?reasoningDecoder:contentDecoder;
        var chars=new char[bytes.Length+2];
        string delta;
        try {delta=new string(chars,0,decoder.GetChars(bytes,0,bytes.Length,chars,0,flush));}
        catch(DecoderFallbackException e) {throw new InvalidDataException("本地引擎返回了无效的 UTF-8 文本。",e);}
        (isReasoning?reasoning:content).Append(delta);
        var callback=isReasoning?reasoningCallback:contentCallback;
        if(delta.Length>0 && callback!=null && callbackError==null && !(isReasoning?reasoningRevised:contentRevised)) {
            try {callback(delta);}catch(Exception e){callbackError=e;}
        }
    }
    internal Turn Accept(char type,byte[] bytes) {
        if(finished)throw Invalid();
        if(type=='P' && prompt<0) {
            prompt=Count(bytes);
            // Oversized prompts are reported as P followed by a recoverable E.
            return null;
        }
        if(prompt<0)throw Invalid();
        if((type=='T' || type=='R') && !measured) {Text(bytes,type=='R',false);return null;}
        if((type=='t' || type=='r') && !measured) {
            bool thought=type=='r';
            var target=thought?reasoning:content;
            if(thought)reasoningRevised=true;else contentRevised=true;
            (thought?reasoningDecoder:contentDecoder).Reset();target.Clear();Text(bytes,thought,false);
            return null;
        }
        if(type=='C' && !measured && toolCallback!=null) {
            TransportToolCall call;
            try {
                var obj=Store.Json().Deserialize<Dictionary<string,string>>(new UTF8Encoding(false,true).GetString(bytes));
                if(obj==null||!obj.ContainsKey("name")||String.IsNullOrWhiteSpace(obj["name"])||!obj.ContainsKey("arguments")||
                    Store.Json().Deserialize<Dictionary<string,object>>(obj["arguments"])==null||toolCount>=32)throw Invalid();
                // Use IDs unique across all Agent steps even for templates that emit fixed IDs.
                call=new TransportToolCall{Index=toolCount++,Id="call_"+Guid.NewGuid().ToString("N"),Name=obj["name"],ArgumentsJson=obj["arguments"]};
            } catch(ArgumentException e){throw new InvalidDataException("本地引擎返回了无效的工具调用。",e);}
            catch(InvalidOperationException e){throw new InvalidDataException("本地引擎返回了无效的工具调用。",e);}
            if(callbackError==null)try{toolCallback(call);}catch(Exception e){callbackError=e;}
            return null;
        }
        if(type=='M' && !measured) {
            try {
                var obj=Store.Json().Deserialize<Dictionary<string,object>>(new UTF8Encoding(false,true).GetString(bytes));
                if(obj==null)throw Invalid();
                metrics.TtftMs=Milliseconds(obj,"ttft_ms");metrics.PromptMs=Milliseconds(obj,"prompt_ms");
                metrics.GenMs=Milliseconds(obj,"gen_ms");metrics.TokensPerSec=Number(obj,"tok_per_sec");
                metrics.KvReusedTokens=Milliseconds(obj,"kv_reused");
                metrics.TotalMs=obj.ContainsKey("total_ms")?Milliseconds(obj,"total_ms"):checked(metrics.PromptMs+metrics.GenMs);
                if(metrics.KvReusedTokens>=prompt)throw Invalid();
            } catch(ArgumentException e) {throw new InvalidDataException("本地引擎返回了无效的性能指标。",e);}
            catch(OverflowException e) {throw new InvalidDataException("本地引擎返回了超出范围的性能指标。",e);}
            measured=true;return null;
        }
        if(type!='D')throw Invalid();
        int count=Count(bytes);
        if(prompt==0 || prompt>=profile.Limit || count>profile.Limit-prompt)throw Invalid();
        Text(new byte[0],false,true);Text(new byte[0],true,true);finished=true;
        if(callbackError!=null)throw new InvalidOperationException("无法更新本地推理进度。",callbackError);
        if(content.Length==0 && reasoning.Length==0 && toolCount==0)throw new InvalidOperationException("模型未返回文本或完整的工具调用。请检查模型和上下文设置。");
        return new Turn {User=draft,Answer=content.ToString(),Reasoning=reasoning.ToString(),Input=prompt,Output=count,
            CachedInput=metrics.KvReusedTokens,Metrics=metrics,Model=profile.Model};
    }
}
}
