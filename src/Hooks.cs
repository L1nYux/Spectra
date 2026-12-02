using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
namespace L1nyux {
public enum HookEvent { PreSend, PreToolUse, PostToolUse, OnTurnComplete }
public sealed class HookDecision {
    public bool Blocked {get;set;} public string Text {get;set;}
}
public sealed class HookRunner {
    public sealed class Rule {public string Event {get;set;}public string ToolPattern {get;set;}public string Action {get;set;}public string Value {get;set;}}
    readonly List<Rule> rules;
    public HookRunner(IEnumerable<Extension> extensions) {
        rules=extensions.Where(e=>e.Enabled&&e.Kind=="hook").SelectMany(e=>Store.Json().Deserialize<List<Rule>>(e.Content)).ToList();
    }
    public static void Validate(string source) {
        var items=Store.Json().Deserialize<List<Rule>>(source);
        if(items==null||items.Count<1||items.Count>30)throw new ArgumentException("Hook 需要 1 到 30 条规则。");
        foreach(var rule in items) {
            if(rule==null||!Enum.GetNames(typeof(HookEvent)).Contains(rule.Event)||String.IsNullOrWhiteSpace(rule.Value))
                throw new ArgumentException("Hook 缺少有效的 Event 或 Value。");
            if(rule.Action!="block_regex"&&rule.Action!="append_reminder"&&rule.Action!="run_check")
                throw new ArgumentException("Hook Action 须为 block_regex、append_reminder 或 run_check。");
            if(rule.Action=="run_check") {
                if(rule.Event!="PostToolUse"&&rule.Event!="OnTurnComplete")throw new ArgumentException("run_check 仅可用于工具执行后或回合结束。");
                var args=Store.Json().Deserialize<Dictionary<string,object>>(rule.Value);
                if(args==null||!args.ContainsKey("executable")||!args.ContainsKey("args"))throw new ArgumentException("run_check 的 Value 须为包含 executable 和 args 的 JSON。");
            }
            if(!String.IsNullOrEmpty(rule.ToolPattern))Match("",rule.ToolPattern);
            if(rule.Action=="block_regex")Match("",rule.Value);
        }
    }
    public IEnumerable<ToolCallRequest> Checks(HookEvent phase,string tool) {
        return rules.Where(r=>r.Action=="run_check"&&r.Event==phase.ToString()&&
            (String.IsNullOrEmpty(r.ToolPattern)||Match(tool??"",r.ToolPattern))).Select(r=>new ToolCallRequest{
                CallId=Guid.NewGuid().ToString("N"),Name="command_run",ArgumentsJson=r.Value,FromHook=true});
    }
    public HookDecision Run(HookEvent phase,string tool,string input) {
        string text=input??"";
        foreach(var rule in rules.Where(r=>r.Event==phase.ToString())) {
            if(!String.IsNullOrEmpty(rule.ToolPattern)&&!Match(tool??"",rule.ToolPattern))continue;
            if(rule.Action=="block_regex"&&Match(text,rule.Value))return new HookDecision {Blocked=true,Text="已被 "+phase+" Hook 拦截。"};
            if(rule.Action=="append_reminder")text+="\n\n"+rule.Value;
        }
        return new HookDecision{Text=text};
    }
    static bool Match(string value,string pattern){if(String.IsNullOrEmpty(pattern)||pattern.Length>256)throw new ArgumentException("Hook 正则长度须为 1..256。");return Regex.IsMatch(value,pattern,RegexOptions.CultureInvariant,TimeSpan.FromMilliseconds(100));}
}
}
