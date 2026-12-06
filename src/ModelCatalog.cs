using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;

namespace L1nyux {
public sealed class ModelFile {
    public string Name { get; set; }
    public string Path { get; set; }
    public long Bytes { get; set; }
    public string Display { get {return Name+"   ·   "+(Bytes/1073741824d).ToString("0.##")+" GiB";} }
}
public static class ModelCatalog {
    static IEnumerable<string> Files(string dir,string pattern,int depth,bool useAllFiles=false) {
        if(String.IsNullOrWhiteSpace(dir))yield break;
        string[] files,children;
        try {
            LocalRuntime.ValidateLocalPath(dir);
            if(!Directory.Exists(dir))yield break;
            files=Directory.GetFiles(dir,useAllFiles?"*":pattern);
            children=depth==0?new string[0]:Directory.GetDirectories(dir);
        } catch(IOException) {yield break;}
        catch(UnauthorizedAccessException) {yield break;}
        catch(InvalidOperationException) {yield break;}
        catch(ArgumentException) {yield break;}
        foreach(var file in files)yield return file;
        foreach(var child in children)foreach(var file in Files(child,pattern,depth-1,useAllFiles))yield return file;
    }
    static ModelFile Entry(string path,string name) {
        try {
            string valid=LocalRuntime.ValidateModel(path);
            return new ModelFile {Name=name,Path=valid,Bytes=new FileInfo(valid).Length};
        } catch(IOException){return null;}
        catch(ArgumentException){return null;}
        catch(UnauthorizedAccessException){return null;}
        catch(InvalidOperationException){return null;}
    }
    static ModelFile FromManifest(string manifest,string manifests,string blobDir) {
        try {
            if((File.GetAttributes(manifest)&FileAttributes.ReparsePoint)!=0 || new FileInfo(manifest).Length>65536)return null;
            var obj=Store.Json().Deserialize<Dictionary<string,object>>(File.ReadAllText(manifest));
            foreach(var layer in ((IEnumerable)obj["layers"]).OfType<Dictionary<string,object>>()) {
                object type,digest;
                if(!layer.TryGetValue("mediaType",out type) || !Equals(type,"application/vnd.ollama.image.model") || !layer.TryGetValue("digest",out digest)) continue;
                string value=digest as string;
                if(value==null || value.Length!=71 || !value.StartsWith("sha256:",StringComparison.Ordinal) || value.Skip(7).Any(c=>!Uri.IsHexDigit(c)))continue;
                var parts=manifest.Substring(manifests.Length+1).Split(Path.DirectorySeparatorChar);
                if(parts.Length<2)return null;
                string name=parts[parts.Length-2]+":"+parts.Last();
                return Entry(Path.Combine(blobDir,"sha256-"+value.Substring(7)),name);
            }
        } catch(Exception e) {
            if(!(e is IOException || e is UnauthorizedAccessException || e is ArgumentException || e is InvalidOperationException || e is KeyNotFoundException || e is NullReferenceException || e is InvalidCastException))throw;
        }
        return null;
    }
    public static List<ModelFile> Scan(Profile saved,string extra=null) {
        var results=new List<ModelFile>();
        var executable=Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
        var dirs=new[]{extra,saved.ModelDirectory,Path.Combine(executable,"models"),Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),"Models")};
        if(!String.IsNullOrWhiteSpace(saved.ModelPath))results.Add(Entry(saved.ModelPath,String.IsNullOrWhiteSpace(saved.Model)?Path.GetFileNameWithoutExtension(saved.ModelPath):saved.Model));
        foreach(var dir in dirs.Where(s=>!String.IsNullOrWhiteSpace(s)).Distinct(StringComparer.OrdinalIgnoreCase)) {
            if(!LocalRuntime.IsLocalPath(dir))continue;
            foreach(var file in Files(dir,"*.gguf",2).Take(500))results.Add(Entry(file,Path.GetFileNameWithoutExtension(file)));
        }
        string cacheOverride=Environment.GetEnvironmentVariable("SPECTRA_OLLAMA_MODELS");
        var caches=String.IsNullOrWhiteSpace(cacheOverride)
            ? new[]{Environment.GetEnvironmentVariable("OLLAMA_MODELS"),Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),".ollama","models")}
            : new[]{cacheOverride};
        foreach(var cache in caches.Where(LocalRuntime.IsLocalPath).Distinct(StringComparer.OrdinalIgnoreCase)) {
            var manifests=Path.Combine(cache,"manifests");
            foreach(var manifest in Files(manifests,"*",4,true).Take(500))results.Add(FromManifest(manifest,manifests,Path.Combine(cache,"blobs")));
        }
        return results.Where(x=>x!=null).GroupBy(x=>x.Path,StringComparer.OrdinalIgnoreCase).Select(g=>g.First())
            .OrderBy(x=>x.Bytes).ThenBy(x=>x.Name,StringComparer.OrdinalIgnoreCase).ToList();
    }
}
}
