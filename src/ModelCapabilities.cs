using System;
using System.Collections.Generic;
using System.Linq;

namespace L1nyux {
internal static class ModelCapabilities {
    internal static readonly string[] Keys={"text","tools","image","pdf","audio","video"};
    internal static readonly string[] Labels={"文本","工具调用","图片","PDF","音频","视频"};

    internal static string State(ProviderPreset preset,string key) {
        if(preset!=null&&preset.Protocol=="anthropic"&&(key=="audio"||key=="video"))return "protocol-no";
        string value;
        return preset!=null&&preset.Capabilities!=null&&preset.Capabilities.TryGetValue(key,out value)?value:null;
    }
    internal static bool Unsupported(ProviderPreset preset,string key) {
        string state=State(preset,key);
        return state=="no"||state=="protocol-no";
    }
    internal static string MediaKind(ProjectAttachment attachment) {
        if(attachment.MediaHash==null)return null;
        string mime=MediaFiles.Mime(attachment.RelativePath);
        if(mime==null)return null;
        return mime=="application/pdf"?"pdf":mime.Split('/')[0];
    }
    internal static string Conflict(Space mode,ProviderPreset preset,IEnumerable<ProjectAttachment> files,string draft) {
        if(mode==Space.Online&&Unsupported(preset,"text")&&(!String.IsNullOrWhiteSpace(draft)||files.Any(file=>file.MediaHash==null)))
            return "当前预设已标记为不支持文本。";
        var unsupported=files.Where(file=>file.MediaHash!=null&&(mode==Space.Local||Unsupported(preset,MediaKind(file)??"")))
            .Select(file=>file.RelativePath).ToArray();
        return unsupported.Length==0?null:"当前模型预设无法发送这些附件："+String.Join("、",unsupported)+"。";
    }
    internal static string Description(Space mode,ProviderPreset preset) {
        if(mode==Space.Local)return "文本由本地引擎支持；工具调用取决于 GGUF 模板；媒体附件仅可在联网模式发送。";
        var parts=new List<string>();
        for(int i=0;i<Keys.Length;i++) {
            string state=State(preset,Keys[i]);
            string label=state=="verified"?"已验证":state=="yes"?"手动标记支持":state=="no"?"手动标记不支持":state=="protocol-no"?"协议不支持":"未知";
            parts.Add(Labels[i]+" "+label);
        }
        return String.Join(" · ",parts);
    }
}
}
