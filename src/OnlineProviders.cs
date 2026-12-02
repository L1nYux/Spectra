using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Map=System.Collections.Generic.Dictionary<string,object>;

namespace L1nyux {
internal static class OnlineProviders {
    static readonly HashSet<string> ManagedHeaders=new HashSet<string>(new[]{"Authorization","x-api-key","anthropic-version","Host",
        "Connection","Transfer-Encoding","Upgrade","Expect","TE","Trailer","Proxy-Authorization","Proxy-Connection","Content-Length"},StringComparer.OrdinalIgnoreCase);

    internal static Dictionary<string,string> ParseHeaders(string text) {
        var result=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        if(String.IsNullOrWhiteSpace(text))return result;
        if(text.Length>16384)throw new ArgumentException("自定义请求头最多 16,384 个字符。");
        foreach(string line in text.Replace("\r\n","\n").Split('\n')) {
            if(String.IsNullOrWhiteSpace(line))continue;
            int separator=line.IndexOf(':');
            if(separator<=0)throw new ArgumentException("自定义请求头每行须为 Header-Name: value。");
            string name=line.Substring(0,separator).Trim();
            string value=line.Substring(separator+1).Trim();
            if(name.Length==0||name.Any(c=>!(c>='a'&&c<='z'||c>='A'&&c<='Z'||c>='0'&&c<='9'||"!#$%&'*+-.^_`|~".IndexOf(c)>=0))||
                value.Any(c=>Char.IsControl(c))||name.StartsWith("Content-",StringComparison.OrdinalIgnoreCase)||ManagedHeaders.Contains(name)||result.ContainsKey(name))
                throw new ArgumentException("自定义请求头包含无效、重复或由客户端管理的字段。");
            result.Add(name,value);
        }
        return result;
    }

    internal static async Task<string[]> Models(ProviderPreset preset,CancellationToken token,HttpClient httpClient=null) {
        var models=new SortedSet<string>(StringComparer.Ordinal);
        var cursors=new HashSet<string>(StringComparer.Ordinal);
        var client=httpClient??Engine.ClientFor(preset.UseSystemProxy);
        string path="models";
        for(int page=0;page<20;page++) {
            using(var response=await OpenAiCompatTransport.Connect(preset,client,path,null,false,token).ConfigureAwait(false))
            using(token.Register(response.Dispose))
            using(var reader=new StreamReader(await response.Content.ReadAsStreamAsync().ConfigureAwait(false),Encoding.UTF8)) {
                var chars=new char[4096];var json=new StringBuilder();int count;
                while((count=await reader.ReadAsync(chars,0,chars.Length).ConfigureAwait(false))!=0) {
                    token.ThrowIfCancellationRequested();
                    if(json.Length+count>2097152)throw new InvalidDataException("模型列表响应超过 2 MiB。");
                    json.Append(chars,0,count);
                }
                var data=Store.Json().Deserialize<Map>(json.ToString());
                object entries;
                if(data==null||!data.TryGetValue("data",out entries)||!(entries is System.Collections.IList))
                    throw new InvalidDataException("服务未返回有效的模型列表。");
                foreach(var item in OpenAiCompatTransport.Items(data,"data")) {
                    string id=OpenAiCompatTransport.Str(item,"id");
                    if(id.Length>0&&id.Length<=256&&!id.Any(Char.IsControl))models.Add(id);
                }
                if(preset.Protocol!="anthropic"||OpenAiCompatTransport.Str(data,"has_more")!="True")break;
                string last=OpenAiCompatTransport.Str(data,"last_id");
                if(last.Length==0||!cursors.Add(last))break;
                path="models?after_id="+Uri.EscapeDataString(last);
            }
        }
        return models.ToArray();
    }
}
}
