using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace L1nyux {
public static class Diagnostics {
    const int FileLimit = 256*1024;
    const int RetentionDays = 7;
    const string Redacted = "[已脱敏]";
    static readonly UTF8Encoding utf8 = new UTF8Encoding(false);
    static readonly object gate = new object();
    static readonly Lazy<Mutex> fileGate = new Lazy<Mutex>(()=>new Mutex(false,@"Local\L1nyux.Harness.Diagnostics"));
    sealed class StderrLine {
        public DateTimeOffset Time;
        public string Category,Message;
    }
    static readonly Queue<StderrLine> pending = new Queue<StderrLine>();
    static readonly Timer stderrTimer = new Timer(FlushStderr,null,Timeout.Infinite,Timeout.Infinite);
    static bool stderrScheduled;
    static DateTime cleaned;
    const string SecretLabels = @"authorization|(?:x[-_ ]?)?api[-_ ]?key|bearer[-_ ]?token|(?:local_shell_mcp_)?(?:oauth[-_ ]?)?(?:(?:admin[-_ ]?)?pin|jwt[-_ ]?secret)|(?:access|refresh|id|tunnel)[-_ ]?token|client[-_ ]?secret|password|protected(?:headers|key|pin|secret|token|tunneltoken|password|credential)[\w.-]*";
    static readonly Regex secretKey = new Regex(@"^(?:protected|(?:" + SecretLabels + @")$)",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
    static readonly Regex secrets = new Regex(
        @"\b(?:" + SecretLabels + @")[""']?\s*(?:[:=]\s*|\s+(?:provided|is|was)\s*[:=]?\s+)(?:bearer\s+)?(?:""(?:\\.|[^""\\])*""|'(?:\\.|[^'\\])*'|[^\s,;&}\]]+)" +
        @"|\bBearer\s+[-a-z0-9._~+/=]+|\b(?:sk-[a-z0-9_-]{8,}|AIza[a-z0-9_-]{20,}|eyJ[a-z0-9_-]+\.[a-z0-9_-]+\.[a-z0-9_-]+)\b",
        RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);

    public static string LogDirectory() {
        return Path.Combine(Path.GetDirectoryName(Store.DirectoryFor(Space.Local)),"logs");
    }

    internal static string SafeText(string value,params string[] knownSecrets) {
        value=RedactText(value,knownSecrets);
        return value.Length>2048 ? value.Substring(0,2048) : value;
    }
    internal static string RedactText(string value,params string[] knownSecrets) {
        if(String.IsNullOrEmpty(value)) return "";
        // Very large untrusted lines can be omitted without exposing a truncated credential.
        if(value.Length>512*1024) return Redacted;
        foreach(var secret in knownSecrets)
            if(!String.IsNullOrEmpty(secret)) value=value.Replace(secret,Redacted);
        value=secrets.Replace(value,Redacted);
        return value;
    }

    static object Filter(object value,int depth) {
        if(depth>5) return Redacted;
        if(value==null || value is bool || value is int || value is long || value is double || value is decimal)
            return value;
        var line=value as string;
        if(line!=null) return SafeText(line);
        var map=value as IDictionary;
        if(map!=null) {
            var safe=new Dictionary<string,object>(StringComparer.Ordinal);
            foreach(DictionaryEntry item in map) {
                if(safe.Count>=32) break;
                var key=item.Key as string;
                if(key!=null && !secretKey.IsMatch(key.Trim()))
                    safe[SafeText(key)]=Filter(item.Value,depth+1);
            }
            return safe;
        }
        var items=value as IList;
        if(items!=null) {
            var safe=new List<object>();
            for(int i=0;i<Math.Min(items.Count,32);i++) safe.Add(Filter(items[i],depth+1));
            return safe;
        }
        return Redacted;
    }

    public static void Log(string category,string level,string message,Dictionary<string,object> data=null) {
        try {
            var now=DateTimeOffset.Now;
            byte[] line=Encode(now,category,level,message,data);
            if(line.Length<=FileLimit/2) Write(now.Date,line);
        } catch(Exception) {
            // Diagnostics are best effort and must not fail an operation.
        }
    }

    static byte[] Encode(DateTimeOffset now,string category,string level,string message,Dictionary<string,object> data) {
        var record=new Dictionary<string,object> {
            {"timestamp",now.ToString("o",CultureInfo.InvariantCulture)},
            {"category",SafeText(category)},{"level",SafeText(level)},{"message",SafeText(message)}
        };
        if(data!=null) record["data"]=Filter(data,0);
        return utf8.GetBytes(Store.Json().Serialize(record)+"\n");
    }

    internal static void QueueStderr(string category,string safeMessage) {
        lock(pending) {
            if(pending.Count>=512) pending.Dequeue();
            pending.Enqueue(new StderrLine {Time=DateTimeOffset.Now,Category=category,Message=safeMessage});
            if(stderrScheduled) return;
            stderrTimer.Change(100,Timeout.Infinite);
            stderrScheduled=true;
        }
    }

    static void FlushStderr(object ignored) {
        StderrLine[] batch;
        lock(pending) {
            batch=pending.ToArray();
            pending.Clear();
        }
        try {
            using(var buffer=new MemoryStream()) {
                DateTime date=DateTime.MinValue;
                foreach(var item in batch) {
                    byte[] line=Encode(item.Time,item.Category,"stderr",item.Message,null);
                    if(buffer.Length>0 && (date!=item.Time.Date || buffer.Length+line.Length>FileLimit/2)) {
                        Write(date,buffer.ToArray());
                        buffer.SetLength(0);
                    }
                    date=item.Time.Date;
                    buffer.Write(line,0,line.Length);
                }
                if(buffer.Length>0) Write(date,buffer.ToArray());
            }
        } catch(Exception) {
            // An unavailable log directory cannot interfere with the pipe reader.
        } finally {
            lock(pending) {
                stderrScheduled=pending.Count!=0;
                if(stderrScheduled) stderrTimer.Change(100,Timeout.Infinite);
            }
        }
    }

    static void Write(DateTime date,byte[] lines) {
        lock(gate) {
            var mutex=fileGate.Value;
            bool acquired=false;
            try {
                try { acquired=mutex.WaitOne(250); }
                catch(AbandonedMutexException) { acquired=true; }
                if(!acquired) return;
                string directory=LogDirectory();
                Directory.CreateDirectory(directory);
                Append(directory,date,lines);
                if(cleaned!=date) {
                    CleanOld(directory,date);
                    cleaned=date;
                }
            } finally { if(acquired) mutex.ReleaseMutex(); }
        }
    }

    static void Append(string directory,DateTime date,byte[] line) {
        string path=Path.Combine(directory,"harness-"+date.ToString("yyyyMMdd",CultureInfo.InvariantCulture)+".jsonl");
        Store.CheckStoragePath(path);
        if(!File.Exists(path)||new FileInfo(path).Length+line.Length<=FileLimit) {
            using(var output=new FileStream(path,FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.Read)) {
                Store.CheckStorageHandle(output);
                // Drop an incomplete last record after an interrupted write.
                long end=output.Length;
                while(end>0){output.Position=end-1;if(output.ReadByte()=='\n')break;end--;}
                output.SetLength(end);output.Position=end;
                output.Write(line,0,line.Length);
            }
            return;
        }
        string temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try {
            using(var output=new FileStream(temp,FileMode.Create,FileAccess.Write,FileShare.None)) {
                if(File.Exists(path)) {
                    using(var input=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete)) {
                        if(input.Length+line.Length>FileLimit) {
                            input.Seek(Math.Max(0,input.Length-FileLimit/2),SeekOrigin.Begin);
                            int value;
                            do {value=input.ReadByte();} while(value>=0 && value!='\n');
                        }
                        input.CopyTo(output);
                    }
                }
                output.Write(line,0,line.Length);
                output.Flush(true);
            }
            if(File.Exists(path)) File.Replace(temp,path,null); else File.Move(temp,path);
        } finally { if(File.Exists(temp)) File.Delete(temp); }
    }

    static void CleanOld(string directory,DateTime today) {
        foreach(var path in Directory.EnumerateFiles(directory,"harness-*.jsonl")) {
            string name=Path.GetFileNameWithoutExtension(path);
            DateTime date;
            if(name.Length==16 && DateTime.TryParseExact(name.Substring(8),"yyyyMMdd",CultureInfo.InvariantCulture,
                DateTimeStyles.None,out date) && date<=today.AddDays(-RetentionDays))
                File.Delete(path);
        }
    }
}

internal sealed class DiagnosticTail {
    const int Capacity = 32;
    readonly Queue<string> lines = new Queue<string>(Capacity);
    readonly Action<string> onLine;

    internal DiagnosticTail(Action<string> onLine=null) {this.onLine=onLine;}

    public void Record(string category,string line,params string[] knownSecrets) {
        if(String.IsNullOrWhiteSpace(line)) return;
        try {
            string safe=Diagnostics.SafeText(line,knownSecrets);
            lock(lines) {
                if(lines.Count==Capacity) lines.Dequeue();
                lines.Enqueue(safe);
            }
            // Drain child stderr immediately, even during verbose model startup.
            Diagnostics.QueueStderr(category,safe);
            if(onLine!=null)onLine(safe);
        } catch(Exception) {
            // Keep the child process's stderr reader alive if logging fails.
        }
    }

    public string Detail() {
        lock(lines) {
            return lines.Count==0 ? "" : Environment.NewLine+String.Join(Environment.NewLine,lines);
        }
    }
}
}
