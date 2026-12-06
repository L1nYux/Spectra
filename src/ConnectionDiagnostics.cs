using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Map=System.Collections.Generic.Dictionary<string,object>;

namespace L1nyux {
internal enum DiagnosticState { Pending, Running, Passed, Failed, Unverified, Cancelled }

internal sealed class ConnectionDiagnosticReport {
    internal sealed class Step {
        internal readonly string Name, Check, Detail, DisplayOnly;
        internal readonly DiagnosticState State;
        internal Step(string name,string check,DiagnosticState state=DiagnosticState.Pending,string detail="",string displayOnly=null) {
            Name=name;Check=check;State=state;Detail=detail;DisplayOnly=displayOnly;
        }
    }

    readonly string name;
    readonly Step[] steps;
    readonly Action changed;
    readonly object gate=new object();
    int current;
    internal ConnectionDiagnosticReport(string name,string[] stages,string[] checks,Action changed=null) {
        this.name=name;this.changed=changed;
        steps=stages.Select((stage,index)=>new Step(stage,checks[index])).ToArray();
    }

    internal Step[] Snapshot() {lock(gate)return (Step[])steps.Clone();}
    internal void Begin(int index,CancellationToken token) {
        token.ThrowIfCancellationRequested();current=index;Set(index,DiagnosticState.Running,"");
    }
    internal void Pass(int index,string detail,string displayOnly=null) {Set(index,DiagnosticState.Passed,detail,displayOnly);}
    internal void Fail(int index,string detail,string displayOnly=null) {Set(index,DiagnosticState.Failed,detail,displayOnly);}
    internal void Unverified(int index,string detail) {Set(index,DiagnosticState.Unverified,detail);}

    void Set(int index,DiagnosticState state,string detail,string displayOnly=null) {
        lock(gate) {
            var step=steps[index];
            steps[index]=new Step(step.Name,step.Check,state,detail,displayOnly);
        }
        if(changed!=null)changed();
    }

    internal async Task Run(Func<Task> probe,CancellationToken token) {
        try {token.ThrowIfCancellationRequested();await probe().ConfigureAwait(false);}
        catch(Exception) {
            if(token.IsCancellationRequested)Set(current,DiagnosticState.Cancelled,"诊断已取消。");
            else Fail(current,"本阶段无法完成。请从下方入口检查设置或服务状态。");
        }
    }

    internal string CopyText() {
        // Only fixed observations, validated status codes and counts enter Detail.
        // Endpoint, profile, server bodies, credentials and model paths stay out of the export.
        return Diagnostics.RedactText(name+Environment.NewLine+String.Join(Environment.NewLine,Snapshot().Select(step=>
            step.Name+" · "+StateText(step.State)+(step.Detail.Length==0?"":" · "+step.Detail)+" · 检查入口："+step.Check)));
    }

    internal static string StateText(DiagnosticState state) {
        switch(state) {
            case DiagnosticState.Running:return "检查中";
            case DiagnosticState.Passed:return "通过";
            case DiagnosticState.Failed:return "失败";
            case DiagnosticState.Unverified:return "未验证";
            case DiagnosticState.Cancelled:return "已取消";
            default:return "未运行";
        }
    }
}

internal sealed class DiagnosticHttpException : IOException {
    internal readonly int Status;
    internal DiagnosticHttpException(int status) {Status=status;}
}

internal sealed class GeminiDiagnosticTarget {
    internal readonly int Port;
    internal readonly string Origin,Instance;
    internal GeminiDiagnosticTarget(int port,string origin,string instance) {Port=port;Origin=origin;Instance=instance;}
}

internal static class ConnectionDiagnostics {
    static readonly OnlineTimeouts apiTimeouts=new OnlineTimeouts(TimeSpan.FromSeconds(8),TimeSpan.FromSeconds(10),TimeSpan.FromSeconds(6));

    internal static async Task Api(ProviderPreset preset,bool stream,ConnectionDiagnosticReport report,CancellationToken token,
        HttpClient client=null,OnlineTimeouts limits=null) {
        report.Begin(0,token);
        if(preset==null) {report.Unverified(0,"尚未配置 API 预设。");return;}
        try {Engine.OnlineAddress(preset.Endpoint??"","");}
        catch(ArgumentException) {report.Fail(0,"基础地址无效。请填写 HTTPS API 基础地址。");return;}
        report.Pass(0,"HTTPS 基础地址格式有效。");
        if(stream&&String.IsNullOrWhiteSpace(preset.Model)) {report.Fail(5,"流式探测需要先选择模型。");return;}

        if(preset.UseSystemProxy)report.Unverified(1,"此预设使用系统代理设置，等待实际响应。");
        else report.Pass(1,"此预设使用直连。");
        report.Begin(2,token);
        var deadline=limits??apiTimeouts;
        bool accepted=false,modelResponded=false;
        string route=preset.UseSystemProxy?"已按系统代理设置收到响应，路径可能由系统绕过代理。":"此预设使用直连。";
        Action acceptAuth=()=>report.Pass(4,String.IsNullOrEmpty(preset.ProtectedKey)&&String.IsNullOrEmpty(preset.ProtectedHeaders)
            ?"接口允许当前无密钥请求。":"接口接受本次配置的鉴权请求。");
        Action<int> headers=status=>{
            token.ThrowIfCancellationRequested();
            if(accepted&&!stream) {
                if(status<200||status>=300)report.Fail(5,"模型列表后续分页返回 HTTP "+status+HttpHint(status));
                return;
            }
            if(status==407) {report.Fail(1,"收到 HTTP 407，代理要求鉴权。");report.Unverified(2,"尚未到达 API 服务。");return;}
            report.Pass(1,route);
            report.Pass(2,"通过 HTTPS 收到响应头。");
            if(status>=200&&status<300) {
                accepted=true;
                report.Pass(3,"HTTP "+status+"。");
                report.Begin(stream?6:5,token);
            } else if(status==401||status==403) {
                report.Pass(3,"收到 API 的 HTTP 响应。");
                report.Fail(4,"HTTP "+status+"。请核对 API Key、自定义鉴权请求头与模型权限。");
            } else {
                report.Fail(3,"HTTP "+status+HttpHint(status));
                if(stream&&(status==400||status==404||status==422))
                    report.Unverified(5,"请求被拒绝。请核对模型、协议和基础地址。");
            }
        };

        using(var time=CancellationTokenSource.CreateLinkedTokenSource(token)) {
            time.CancelAfter(TimeSpan.FromSeconds(stream?30:15));
            try {
                if(stream) {
                    var result=await OnlineProviders.ProbeText(preset,time.Token,client,deadline,headers,e=>{
                        if(modelResponded||(e.Kind!=StreamEventKind.ContentDelta&&e.Kind!=StreamEventKind.ReasoningDelta)||String.IsNullOrEmpty(e.Text))return;
                        modelResponded=true;
                        acceptAuth();
                        report.Pass(5,"所选模型已返回有效流事件。");
                    }).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    if(!modelResponded||String.IsNullOrWhiteSpace(result.Answer))report.Fail(6,"流已结束，未收到可用文本回复。");
                    else report.Pass(6,"收到文本并读到协议规定的流结束事件。");
                } else {
                    var models=await OnlineProviders.ProbeModels(preset,time.Token,client,deadline,headers).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    acceptAuth();
                    if(!String.IsNullOrWhiteSpace(preset.Model)&&!models.Contains(preset.Model,StringComparer.Ordinal))
                        report.Unverified(5,"模型列表查询成功，列表中未找到所选模型。可用流式测试直接验证。");
                    else report.Pass(5,"返回 "+models.Length+" 个模型。"+(String.IsNullOrWhiteSpace(preset.Model)?"":"列表包含所选模型。"));
                    report.Unverified(6,"默认只读取模型列表。勾选流式测试可验证生成和超时。");
                }
            } catch(DiagnosticHttpException) {token.ThrowIfCancellationRequested();}
            catch(OnlineStreamException error) {
                token.ThrowIfCancellationRequested();
                switch(error.Failure) {
                    case OnlineFailure.ConnectionFailed:
                        if(accepted)report.Fail(5,"连接中断，未能读完模型列表。");
                        else ApiNetworkFailure(error,preset.UseSystemProxy,report);
                        break;
                    case OnlineFailure.ResponseHeadersTimeout:
                        if(accepted)report.Fail(5,"等待模型列表后续分页超时。");
                        else {
                            report.Fail(3,"等待 HTTP 响应头超时。");
                            report.Unverified(2,"缺少 DNS/TLS 已完成的证据。");
                        }
                        break;
                    case OnlineFailure.FirstEventTimeout:report.Fail(6,"等待首个有效流事件超时。");break;
                    case OnlineFailure.IdleTimeout:report.Fail(6,"等待后续流事件超时。");break;
                    default:report.Fail(6,"回复流提前中断或格式无效。");break;
                }
            } catch(Exception) {
                token.ThrowIfCancellationRequested();
                if(time.IsCancellationRequested)report.Fail(!accepted?2:stream?6:5,accepted?"读取响应超时。":"连接探测超时。");
                else if(accepted)report.Fail(stream?6:5,stream?"接口未返回可用的流式回复。":"接口未返回有效模型列表。");
                else {
                    report.Unverified(2,"尚未收到网络响应证据。");
                    report.Fail(4,"无法读取或应用鉴权配置。请检查预设中的密钥和自定义请求头。");
                }
            }
            token.ThrowIfCancellationRequested();
        }
    }

    static string HttpHint(int status) {
        if(status>=300&&status<400)return "。服务返回重定向，请填写最终 HTTPS 地址。";
        if(status==404||status==405||status==501)return "。请检查基础地址与接口协议，或改用该服务支持的探测方式。";
        if(status==429)return "。请检查服务限额或稍后重试。";
        if(status>=500)return "。请检查 API 网关或服务状态。";
        return "。请检查接口协议与模型设置。";
    }

    static void ApiNetworkFailure(Exception error,bool proxy,ConnectionDiagnosticReport report) {
        for(var cause=error;cause!=null;cause=cause.InnerException) {
            if(cause is AuthenticationException) {report.Fail(2,"TLS 握手或证书校验失败。");return;}
            var socket=cause as SocketException;
            if(socket!=null&&(socket.SocketErrorCode==SocketError.HostNotFound||socket.SocketErrorCode==SocketError.NoData||
                socket.SocketErrorCode==SocketError.TryAgain)) {report.Fail(2,"DNS 无法解析连接目标。");return;}
            var web=cause as WebException;
            if(web==null)continue;
            switch(web.Status) {
                case WebExceptionStatus.ProxyNameResolutionFailure:
                    report.Fail(1,"无法解析系统代理地址。");report.Unverified(2,"未连接到 API 服务。");return;
                case WebExceptionStatus.NameResolutionFailure:report.Fail(2,"DNS 无法解析连接目标。");return;
                case WebExceptionStatus.TrustFailure:
                case WebExceptionStatus.SecureChannelFailure:report.Fail(2,"TLS 握手或证书校验失败。");return;
            }
            var response=web.Response as HttpWebResponse;
            if(response!=null&&(int)response.StatusCode==407) {
                report.Fail(1,"收到 HTTP 407，代理要求鉴权。");report.Unverified(2,"未连接到 API 服务。");return;
            }
        }
        if(proxy)report.Unverified(1,"系统代理已启用，当前响应不足以确认路由。");
        report.Fail(2,"未收到 HTTP 响应。请检查网络、DNS/TLS 和所选代理设置。");
    }

    internal static async Task Gemini(GeminiDiagnosticTarget target,ConnectionDiagnosticReport report,CancellationToken token,
        HttpClient localClient=null,HttpClient publicClient=null) {
        report.Begin(0,token);
        report.Unverified(3,"请在 Gemini 网页授权，并从当前连接发起一次只读 MCP 调用以验证账号链路。");
        if(target==null||target.Port==0) {report.Unverified(0,"当前没有已启动的桥接实例。");return;}
        string local="http://127.0.0.1:"+target.Port;
        using(var ownedLocal=localClient==null?GeminiClient(false):null)
        using(var ownedPublic=publicClient==null?GeminiClient(true):null) {
            localClient=localClient??ownedLocal;publicClient=publicClient??ownedPublic;
            bool localOk=await GeminiHealth(localClient,local,target.Instance,report,0,"本机端口",token).ConfigureAwait(false);
            report.Begin(1,token);
            string origin;
            try {origin=GeminiRuntime.ValidateOrigin(target.Origin);}
            catch(ArgumentException) {report.Fail(1,"当前桥接缺少有效的 HTTPS 隧道地址。");return;}
            bool publicOk=await GeminiHealth(publicClient,origin,target.Instance,report,1,"公开 HTTPS",token).ConfigureAwait(false);
            if(!localOk&&!publicOk)return;

            report.Begin(2,token);
            using(var time=CancellationTokenSource.CreateLinkedTokenSource(token)) {
                time.CancelAfter(TimeSpan.FromSeconds(10));
                try {
                    string evidence=publicOk?"通过公开 HTTPS":"通过本机桥接";
                    string issue=await GeminiProtocol(publicOk?publicClient:localClient,publicOk?origin:local,origin,time.Token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    if(issue==null)report.Pass(2,evidence+"核对了 OAuth 资源、授权服务元数据与 MCP 的 401 Bearer 挑战。");
                    else report.Fail(2,evidence+"检查失败。"+issue);
                } catch(Exception) {
                    token.ThrowIfCancellationRequested();
                    report.Fail(2,time.IsCancellationRequested?"等待 OAuth/MCP 端点超时。":"OAuth/MCP 端点返回无效响应或无法访问。");
                }
            }
        }
    }

    static HttpClient GeminiClient(bool proxy) {
        return new HttpClient(new HttpClientHandler {UseProxy=proxy,AllowAutoRedirect=false,UseCookies=false}) {
            Timeout=Timeout.InfiniteTimeSpan,MaxResponseContentBufferSize=64*1024
        };
    }

    static async Task<bool> GeminiHealth(HttpClient client,string origin,string instance,ConnectionDiagnosticReport report,
        int stage,string route,CancellationToken token) {
        using(var time=CancellationTokenSource.CreateLinkedTokenSource(token)) {
            time.CancelAfter(TimeSpan.FromSeconds(8));
            try {
                if(await GeminiRuntime.Probe(client,origin,instance,time.Token).ConfigureAwait(false)) {
                    report.Pass(stage,route+"返回当前桥接实例的健康响应。");return true;
                }
                report.Fail(stage,route+"未返回当前实例的健康响应。请检查端口、转发目标或进程状态。");
            } catch(Exception) {
                token.ThrowIfCancellationRequested();
                report.Fail(stage,time.IsCancellationRequested?"等待健康响应超时。":route+"无法访问或返回了无效响应。");
            }
            return false;
        }
    }

    static async Task<string> GeminiProtocol(HttpClient client,string address,string origin,CancellationToken token) {
        string resource=origin+"/mcp";
        var info=await GeminiMetadata(client,address+"/.well-known/oauth-protected-resource/mcp",token).ConfigureAwait(false);
        object issuers;
        if(OpenAiCompatTransport.Str(info,"resource")!=resource||!info.TryGetValue("authorization_servers",out issuers)||
            !(issuers is IList)||!((IList)issuers).Cast<object>().Contains(origin))return "OAuth 资源元数据与当前 HTTPS 地址不匹配。";
        info=await GeminiMetadata(client,address+"/.well-known/oauth-authorization-server",token).ConfigureAwait(false);
        if(OpenAiCompatTransport.Str(info,"issuer")!=origin||OpenAiCompatTransport.Str(info,"authorization_endpoint")!=origin+"/oauth/authorize"||
            OpenAiCompatTransport.Str(info,"token_endpoint")!=origin+"/oauth/token"||OpenAiCompatTransport.Str(info,"registration_endpoint")!=origin+"/oauth/register")
            return "OAuth 授权服务元数据与当前 HTTPS 地址不匹配。";

        using(var request=new HttpRequestMessage(HttpMethod.Post,address+"/mcp")) {
            request.Headers.Accept.ParseAdd("application/json, text/event-stream");
            request.Content=new StringContent("{}",Encoding.UTF8,"application/json");
            using(var response=await OnlineStreamDeadline.WaitAsync(client.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,token),token,late=>late.Dispose()).ConfigureAwait(false)) {
                if(response.StatusCode!=HttpStatusCode.Unauthorized)return "无凭证的 MCP POST 返回 HTTP "+(int)response.StatusCode+"，预期为 401。";
                foreach(var challenge in response.Headers.WwwAuthenticate) {
                    if(!challenge.Scheme.Equals("Bearer",StringComparison.OrdinalIgnoreCase))continue;
                    var match=Regex.Match(challenge.Parameter??"","(?:^|,)\\s*resource_metadata\\s*=\\s*\"([^\"]+)\"",RegexOptions.IgnoreCase);
                    string advertised=match.Groups[1].Value;
                    if(advertised==resource+"/.well-known/oauth-protected-resource"||
                        advertised==origin+"/.well-known/oauth-protected-resource/mcp"||
                        advertised==origin+"/.well-known/oauth-protected-resource")return null;
                }
                return "MCP 的 Bearer 挑战缺少与当前实例一致的资源元数据地址。";
            }
        }
    }

    static async Task<Map> GeminiMetadata(HttpClient client,string address,CancellationToken token) {
        using(var response=await OnlineStreamDeadline.WaitAsync(client.GetAsync(address,token),token,late=>late.Dispose()).ConfigureAwait(false)) {
            if(!response.IsSuccessStatusCode)return new Map();
            return Store.Json().Deserialize<Map>(await response.Content.ReadAsStringAsync().ConfigureAwait(false))??new Map();
        }
    }

    sealed class ComfyProbe {
        public int Status {get;set;}
        public bool Interface {get;set;}
        public bool TimedOut {get;set;}
    }

    internal static async Task Comfy(Func<string> address,ConnectionDiagnosticReport report,CancellationToken token) {
        report.Begin(0,token);
        string url;
        try {url=ComfyConfig.ValidateUrl(address());}
        catch(Exception) {report.Fail(0,"无法读取有效的本机地址。请检查 ComfyUI 连接设置。");return;}
        report.Pass(0,"地址符合本机 ComfyUI 连接格式。");
        report.Begin(1,token);
        ComfyProbe result;
        using(var time=CancellationTokenSource.CreateLinkedTokenSource(token)) {
            time.CancelAfter(TimeSpan.FromSeconds(12));
            try {
                result=await new ComfyToolProvider(new ComfyConfig{Url=url})
                    .TaskQueryAsync<ComfyProbe>("connection_probe",new {},time.Token).ConfigureAwait(false);
            } catch(Exception) {
                token.ThrowIfCancellationRequested();
                report.Fail(1,time.IsCancellationRequested?"等待服务响应超时。":"ComfyUI 适配器未能完成连接检查。");return;
            }
        }
        token.ThrowIfCancellationRequested();
        if(result==null||result.Status<100||result.Status>599) {
            report.Fail(1,result!=null&&result.TimedOut?"等待本机服务响应超时。":"未收到本机服务响应。请检查进程和端口。");return;
        }
        report.Pass(1,"本机端口返回 HTTP 响应。");
        report.Begin(2,token);
        if(!result.Interface) {
            report.Fail(2,"HTTP "+result.Status+(result.TimedOut?"。读取系统信息超时。":"。系统信息接口未返回有效的 ComfyUI 响应。"));return;
        }
        report.Pass(2,"系统信息接口返回了有效响应。");

        report.Begin(3,token);
        var records=ComfyTaskStore.Read();
        var here=records.Where(task=>task.Url==url).OrderByDescending(task=>task.Active).ToArray();
        var batch=here.Take(ComfyTaskStore.QueryBatchSize).ToArray();
        using(var time=CancellationTokenSource.CreateLinkedTokenSource(token)) {
            time.CancelAfter(TimeSpan.FromSeconds(12));
            try {
                var snapshot=await ComfyTaskStore.Query(url,batch,false,time.Token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if(snapshot==null||snapshot.Jobs==null||snapshot.Matches==null) {report.Fail(3,"队列或历史响应格式无效。");return;}
                var states=batch.Select(task=>{
                    string id=task.Status.PromptId;
                    ComfyObservation job;
                    if(id==null)snapshot.Matches.TryGetValue(task.Id,out id);
                    return id!=null&&snapshot.Jobs.TryGetValue(id,out job)&&job!=null?job.State:null;
                }).ToArray();
                var counts=new[]{"pending","running","completed","failed","canceled"}.Select(state=>states.Count(value=>value==state)).ToArray();
                int located=counts.Sum();
                string scope=records.Count>here.Length?" 其他地址上的登记可在任务中心按原连接查询。":"";
                if(batch.Length==0)report.Unverified(3,"队列查询成功。当前连接没有已登记任务。"+scope);
                else {
                    string detail="已查询 "+batch.Length+" / "+here.Length+" 条登记，队列或历史中找到 "+located+" 条。"+
                        " 排队 "+counts[0]+"，运行 "+counts[1]+"，完成 "+counts[2]+"，失败 "+counts[3]+"，取消 "+counts[4]+"，未知 "+(batch.Length-located)+"。"+scope;
                    if(located==here.Length)report.Pass(3,detail);
                    else report.Unverified(3,detail);
                }
            } catch(Exception) {
                token.ThrowIfCancellationRequested();
                report.Fail(3,time.IsCancellationRequested?"查询队列或历史超时。":"无法查询已登记任务的队列或历史。");
            }
        }
    }
}
}
