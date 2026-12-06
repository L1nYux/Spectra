using System;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace L1nyux {
internal enum OnlineFailure { ResponseHeadersTimeout, ConnectionFailed, FirstEventTimeout, IdleTimeout, StreamInterrupted }

internal sealed class OnlineStreamException : IOException {
    internal OnlineFailure Failure {get;private set;}
    internal OnlineStreamException(OnlineFailure failure,string message,Exception inner=null) : base(message,inner) {
        Failure=failure;
    }
}

internal sealed class OnlineTimeouts {
    internal static readonly OnlineTimeouts Default=new OnlineTimeouts(TimeSpan.FromSeconds(30),TimeSpan.FromMinutes(2),TimeSpan.FromMinutes(1));
    internal readonly TimeSpan Headers,FirstEvent,Idle;
    internal OnlineTimeouts(TimeSpan headers,TimeSpan firstEvent,TimeSpan idle) {
        Headers=headers;FirstEvent=firstEvent;Idle=idle;
    }
}

internal sealed class OnlineStreamDeadline : IDisposable {
    readonly OnlineTimeouts limits;
    readonly CancellationToken caller;
    readonly CancellationTokenSource timer;
    bool started;

    internal OnlineStreamDeadline(OnlineTimeouts limits,CancellationToken caller) {
        this.limits=limits;this.caller=caller;
        timer=CancellationTokenSource.CreateLinkedTokenSource(caller);
        timer.CancelAfter(limits.FirstEvent);
    }

    internal void Check() {
        caller.ThrowIfCancellationRequested();
        if(!timer.IsCancellationRequested)return;
        if(started)throw new OnlineStreamException(OnlineFailure.IdleTimeout,"回复流等待后续内容超时。");
        throw new OnlineStreamException(OnlineFailure.FirstEventTimeout,"等待模型首个有效事件超时。");
    }

    internal void Progress(bool canStart=true) {
        Check();
        if(!started&&!canStart)return;
        started=true;
        timer.CancelAfter(limits.Idle);
    }

    internal Task<string> ReadLine(TextReader reader) {
        Check();
        return WaitAsync(reader.ReadLineAsync(),timer.Token);
    }

    internal static async Task<TransportResult> ReadResponse(HttpResponseMessage response,OnlineTimeouts limits,CancellationToken token,
        Func<TextReader,OnlineStreamDeadline,Task<TransportResult>> parse) {
        using(response)
        using(var deadline=new OnlineStreamDeadline(limits,token)) {
            try {
                deadline.Check();
                if(response.Content==null)throw new OnlineStreamException(OnlineFailure.StreamInterrupted,"API 响应缺少回复流。");
                var stream=await WaitAsync(response.Content.ReadAsStreamAsync(),deadline.timer.Token,late=>late.Dispose()).ConfigureAwait(false);
                using(var reader=new StreamReader(stream,Encoding.UTF8))
                    return await parse(reader,deadline).ConfigureAwait(false);
            } catch(Exception error) {
                if(!IsStreamFailure(error))throw;
                deadline.Check();
                if(error is OnlineStreamException)throw;
                throw new OnlineStreamException(OnlineFailure.StreamInterrupted,"回复流中断，无法完成生成。",error);
            }
        }
    }

    static bool IsStreamFailure(Exception error) {
        return error is OperationCanceledException || error is IOException || error is InvalidDataException || error is HttpRequestException
            || error is ObjectDisposedException || error is ArgumentException;
    }

    // Framework stream reads and injected handlers may ignore cancellation. Release the caller
    // and observe the abandoned task, disposing a response or stream if it arrives later.
    internal static async Task<T> WaitAsync<T>(Task<T> task,CancellationToken token,Action<T> disposeLate=null) {
        var cancelled=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using(token.Register(()=>cancelled.TrySetResult(true))) {
            if(await Task.WhenAny(task,cancelled.Task).ConfigureAwait(false)!=task || token.IsCancellationRequested) {
                ObserveLate(task,disposeLate);
                token.ThrowIfCancellationRequested();
            }
            return await task.ConfigureAwait(false);
        }
    }

    static void ObserveLate<T>(Task<T> task,Action<T> disposeLate) {
        task.ContinueWith(late=>{
            if(late.IsFaulted){var ignored=late.Exception;}
            else if(late.Status==TaskStatus.RanToCompletion && disposeLate!=null)disposeLate(late.Result);
        },CancellationToken.None,TaskContinuationOptions.None,TaskScheduler.Default);
    }

    public void Dispose() {timer.Dispose();}
}
}
