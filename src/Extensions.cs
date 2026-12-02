using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace L1nyux {
public static class Extensions {
    static readonly string[] supported={"trim","unique-lines","sort-lines"};
    public static Extension Parse(string kind,string name,string source) {
        source=(source??"").Trim();name=(name??"").Trim();
        if(source.Length==0 || source.Length>131072) throw new ArgumentException("请粘贴扩展内容，最多 128 Ki 个字符。");
        var ext=new Extension {Kind=kind,Enabled=false};
        if(kind=="plugin") {
            var doc=Store.Json().Deserialize<Dictionary<string,object>>(source);
            if(doc==null || !doc.ContainsKey("version") || !Object.Equals(doc["version"],1)) throw new ArgumentException("插件需要整数版本号 version = 1。");
            object val;
            if(name=="" && doc.TryGetValue("name",out val)) name=val as string??"";
            ext.Content=doc.TryGetValue("template",out val)?val as string:null;
            if(ext.Content==null)ext.Content="{{input}}";
            if(!ext.Content.Contains("{{input}}"))throw new ArgumentException("模板需包含 {{input}} 输入占位符。");
            if(doc.TryGetValue("transforms",out val)) {
                var arr=val as IList;if(arr==null)throw new ArgumentException("transforms 须为数组。");
                ext.Transforms=arr.Cast<object>().Select(x=>x as string).ToArray();
                if(ext.Transforms.Any(x=>!supported.Contains(x)))throw new ArgumentException("插件包含未支持的转换操作。");
            }
        } else if(kind=="skill") {
            var header=Regex.Match(source,@"\A---\r?\n(.*?)\r?\n---(?:\r?\n|$)",RegexOptions.Singleline);
            if(header.Success) {
                if(name=="") {var key=Regex.Match(header.Groups[1].Value,@"(?m)^name:[ \t]*(.+?)\s*$");if(key.Success)name=key.Groups[1].Value.Trim().Trim('"','\'');}
                var description=Regex.Match(header.Groups[1].Value,@"(?m)^description:[ \t]*([^\r\n]+)");
                if(description.Success)ext.Description=description.Groups[1].Value.Trim().Trim('"','\'');
                source=source.Substring(header.Length).Trim();
            }
            ext.Content=source;
            if(source.Length==0)throw new ArgumentException("Skill 需要包含指令正文。");
        } else if(kind=="hook") {
            HookRunner.Validate(source);ext.Content=source;
        } else throw new ArgumentException("未知的扩展类型。");
        name=name.Trim();
        if(name.Length==0 || name.Length>64 || name.Any(Char.IsControl))throw new ArgumentException("请填写 1 到 64 个字符的扩展名称。");
        ext.Name=name;return ext;
    }
    public static string Apply(Extension plugin,string draft) {
        if(plugin.Kind!="plugin" || !plugin.Enabled)throw new InvalidOperationException("插件未启用。");
        foreach(string op in plugin.Transforms??new string[0]) {
            if(op=="trim") draft=draft.Trim();
            else {
                var lines=draft.Replace("\r\n","\n").Replace('\r','\n').Split('\n');
                if(op=="unique-lines")draft=String.Join("\n",lines.Distinct(StringComparer.Ordinal));
                else if(op=="sort-lines")draft=String.Join("\n",lines.OrderBy(s=>s,StringComparer.Ordinal));
                else throw new InvalidOperationException("插件操作无效。");
            }
        }
        return plugin.Content.Replace("{{input}}",draft);
    }
}
}
