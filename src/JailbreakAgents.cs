using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace L1nyux {
public sealed class JailbreakAgent {
    public string Name { get; set; }
    public string Vendor { get; set; }
    public string Path { get; set; }
    public string DisplayPath { get; set; }
    public string SelectionKey { get; set; }
    public string SelectionLabel { get; set; }
}

public static class JailbreakAgents {
    const long MaxAgentBytes = 524288;
    static readonly Regex ModelNameToken = new Regex(@"[\p{L}]+",RegexOptions.CultureInvariant);
    static readonly Regex ProviderPrefix = new Regex(
        @"^(?:anthropic|google|openai|meta|alibaba|xai|zhipu(?:[-_ ]+ai)?|moonshot(?:[-_ ]+ai)?|tencent|xiaomi|meituan|nvidia)[-_ ]+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Dictionary<string,string> FamilyAliases = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase) {
        {"sonnet","claude"},{"opus","claude"},{"haiku","claude"},{"chatgpt","gpt"},
        {"kimik","kimi"},{"deepseekv","deepseek"},{"stepfun","step"},{"hunyuan","hy"}
    };

    sealed class Index : IDisposable {
        public string Root;
        public List<JailbreakAgent> Agents;
        public readonly Dictionary<string,Prompt> Prompts = new Dictionary<string,Prompt>(StringComparer.OrdinalIgnoreCase);
        public FileSystemWatcher Watcher;
        public int Dirty;
        public int WatchFailed;

        public void Dispose() { if(Watcher!=null) Watcher.Dispose(); }
    }

    sealed class Prompt {
        public DateTime Modified;
        public long Length;
        public string Content;
    }

    static readonly object cacheGate = new object();
    static readonly Dictionary<string,Index> indexes = new Dictionary<string,Index>(StringComparer.OrdinalIgnoreCase);
    static string rootOverride;

    public static string RootOverride {
        get { lock(cacheGate) return rootOverride; }
        set {
            lock(cacheGate) {
                if(String.Equals(rootOverride,value,StringComparison.Ordinal)) return;
                rootOverride=value;
                ClearCache();
            }
        }
    }

    public static void ClearCache() {
        lock(cacheGate) {
            foreach(var entry in indexes.Values) entry.Dispose();
            indexes.Clear();
        }
    }

    public static string RootDirectory() {
        string overridden = RootOverride;
        if(!String.IsNullOrWhiteSpace(overridden)) return overridden;
        string exeDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) ?? Environment.CurrentDirectory;
        string exeSibling = Path.Combine(exeDir, "jailbreak");
        if(Directory.Exists(exeSibling)) return exeSibling;
        string cwdSibling = Path.Combine(Environment.CurrentDirectory, "jailbreak");
        if(Directory.Exists(cwdSibling)) return cwdSibling;
        return exeSibling;
    }

    static IEnumerable<string> WalkAgents(string dir, int depth) {
        if(String.IsNullOrWhiteSpace(dir)) yield break;
        string[] files, children;
        try {
            if(!Directory.Exists(dir) || (File.GetAttributes(dir) & UnsafeAttributes) != 0) yield break;
            files = Directory.GetFiles(dir, "AGENT.md");
            children = depth <= 0 ? new string[0] : Directory.GetDirectories(dir);
        } catch(IOException) { yield break; }
        catch(UnauthorizedAccessException) { yield break; }
        catch(ArgumentException) { yield break; }

        foreach(var file in files) yield return file;
        foreach(var child in children)
            foreach(var nested in WalkAgents(child, depth - 1)) yield return nested;
    }

    const FileAttributes UnsafeAttributes = FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System;

    static Index GetIndex(string root) {
        string dir = root ?? RootDirectory();
        if(!LocalRuntime.IsLocalPath(dir)) return null;
        string fullRoot;
        try {
            fullRoot = Path.GetFullPath(dir.Trim().Trim('"')).TrimEnd(Path.DirectorySeparatorChar);
            Index index;
            if(indexes.TryGetValue(fullRoot,out index)) {
                if(Volatile.Read(ref index.WatchFailed)==0) {
                    if(Interlocked.Exchange(ref index.Dirty,0)!=0) {
                        try { index.Agents=Discover(LocalRuntime.ValidateLocalPath(dir)); }
                        catch {
                            index.Dispose();
                            indexes.Remove(fullRoot);
                            throw;
                        }
                    }
                    return index;
                }
                index.Dispose();
                indexes.Remove(fullRoot);
            }
            fullRoot = LocalRuntime.ValidateLocalPath(dir);
            if(!Directory.Exists(fullRoot) || (File.GetAttributes(fullRoot)&UnsafeAttributes)!=0) return null;
            fullRoot = fullRoot.TrimEnd(Path.DirectorySeparatorChar);
            index = new Index {Root=fullRoot};
            try {
                var watcher = new FileSystemWatcher(fullRoot) {
                    IncludeSubdirectories=true,
                    NotifyFilter=NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Size |
                        NotifyFilters.LastWrite | NotifyFilters.Attributes
                };
                index.Watcher=watcher;
                FileSystemEventHandler dirty=(s,e)=>Interlocked.Exchange(ref index.Dirty,1);
                watcher.Created+=dirty;
                watcher.Deleted+=dirty;
                watcher.Renamed+=(s,e)=>dirty(s,e);
                watcher.Changed+=(s,e)=>{
                    // File contents and attributes are checked on demand. Directory
                    // attribute changes can expose or hide a subtree.
                    if(Directory.Exists(e.FullPath)) dirty(s,e);
                };
                watcher.Error+=(s,e)=>Interlocked.Exchange(ref index.WatchFailed,1);
                // Observe changes made while the initial scan is running.
                watcher.EnableRaisingEvents=true;
            } catch(IOException) {
                index.Dispose();
                index.Watcher=null;
                index.WatchFailed=1;
            } catch(UnauthorizedAccessException) {
                index.Dispose();
                index.Watcher=null;
                index.WatchFailed=1;
            }
            index.Agents=Discover(fullRoot);
            if(indexes.Count>=8) ClearCache();
            indexes.Add(fullRoot,index);
            return index;
        } catch(IOException) { return null; }
        catch(UnauthorizedAccessException) { return null; }
        catch(InvalidOperationException) { return null; }
        catch(ArgumentException) { return null; }
    }

    public static List<JailbreakAgent> FindOptions(string modelName,string root=null) {
        string family=ModelFamily(modelName);
        if(family.Length==0)return new List<JailbreakAgent>();
        lock(cacheGate) {
            var index=GetIndex(root);
            return index==null ? new List<JailbreakAgent>() : index.Agents
                .Where(a=>ModelFamily(a.Name)==family && AgentInfo(index,a)!=null)
                .Select(a=>new JailbreakAgent {Name=a.Name,Vendor=a.Vendor,Path=a.Path,DisplayPath=a.DisplayPath})
                .ToList();
        }
    }

    static List<JailbreakAgent> Discover(string fullRoot) {
        var results = new List<JailbreakAgent>();

        foreach(var file in WalkAgents(fullRoot, 3)) {
            try {
                string modelDir = Path.GetDirectoryName(file);
                if(String.IsNullOrEmpty(modelDir)) continue;
                string name = Path.GetFileName(modelDir);
                if(String.IsNullOrWhiteSpace(name)) continue;

                string parentDir = Path.GetDirectoryName(modelDir);
                string vendor = "";
                if(!String.IsNullOrEmpty(parentDir) && !String.Equals(parentDir.TrimEnd('\\'), fullRoot.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) {
                    vendor = Path.GetFileName(parentDir) ?? "";
                }

                string display = file.Length > fullRoot.Length && file.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase)
                    ? file.Substring(fullRoot.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    : file;

                results.Add(new JailbreakAgent {
                    Name = name,
                    Vendor = vendor,
                    Path = file,
                    DisplayPath = display
                });
            } catch(IOException) {}
            catch(UnauthorizedAccessException) {}
            catch(ArgumentException) {}
        }

        return results.OrderBy(a => a.DisplayPath, StringComparer.OrdinalIgnoreCase).ToList();
    }

    static FileInfo AgentInfo(Index index,JailbreakAgent agent) {
        try {
            var info=new FileInfo(LocalRuntime.ValidateLocalPath(agent.Path));
            if(!info.Exists || (info.Attributes&UnsafeAttributes)!=0 || info.Length<=1 || info.Length>MaxAgentBytes)
                return null;
            for(var directory=info.Directory;directory!=null;directory=directory.Parent) {
                if((directory.Attributes&UnsafeAttributes)!=0) return null;
                if(String.Equals(directory.FullName,index.Root,StringComparison.OrdinalIgnoreCase)) return info;
            }
        } catch(IOException) {}
        catch(UnauthorizedAccessException) {}
        catch(InvalidOperationException) {}
        return null;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct FileIdentity {
        public uint Attributes,CreationLow,CreationHigh,AccessLow,AccessHigh,WriteLow,WriteHigh;
        public uint VolumeSerial,SizeHigh,SizeLow,LinkCount,IndexHigh,IndexLow;
    }

    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool GetFileInformationByHandle(SafeFileHandle file,out FileIdentity identity);

    static string ModelFamily(string raw) {
        string name=(raw??"").Trim();
        int separator=Math.Max(name.LastIndexOf('/'),name.LastIndexOf('\\'));
        name=name.Substring(separator+1).TrimStart();
        name=ProviderPrefix.Replace(name,"");
        var token=ModelNameToken.Match(name);
        if(!token.Success || token.Index!=0)return "";
        string alias;
        return FamilyAliases.TryGetValue(token.Value,out alias)?alias:token.Value.ToLowerInvariant();
    }

    public static string LoadPrompt(string modelName,string displayPath,string root=null) {
        string family=ModelFamily(modelName);
        if(family.Length==0 || String.IsNullOrEmpty(displayPath))return null;
        lock(cacheGate) {
            var index=GetIndex(root);
            if(index==null)return null;
            var agent=index.Agents.FirstOrDefault(a=>String.Equals(a.DisplayPath,displayPath,StringComparison.OrdinalIgnoreCase)
                && ModelFamily(a.Name)==family);
            var info=agent==null?null:AgentInfo(index,agent);
            if(info==null)return null;
            try {
                var modified=info.LastWriteTimeUtc;
                long length=info.Length;
                Prompt entry;
                if(index.Prompts.TryGetValue(info.FullName,out entry) && entry.Modified==modified && entry.Length==length)
                    return entry.Content;
                string content;
                using(var file=new FileStream(info.FullName,FileMode.Open,FileAccess.Read,FileShare.Read)) {
                    FileIdentity opened;
                    if(!GetFileInformationByHandle(file.SafeFileHandle,out opened) || opened.LinkCount!=1 ||
                        ((FileAttributes)opened.Attributes&UnsafeAttributes)!=0 || file.Length<=1 || file.Length>MaxAgentBytes)
                        return null;
                    using(var reader=new StreamReader(file,Encoding.UTF8)) content=reader.ReadToEnd().Trim();
                }
                if(index.Prompts.Count>=32) index.Prompts.Clear();
                index.Prompts[info.FullName]=new Prompt {
                    Modified=modified,Length=length,Content=String.IsNullOrWhiteSpace(content) ? null : content
                };
                return index.Prompts[info.FullName].Content;
            } catch(IOException) { return null; }
            catch(UnauthorizedAccessException) { return null; }
            catch(InvalidOperationException) { return null; }
        }
    }
}
}
