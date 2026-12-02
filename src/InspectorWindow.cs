using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace L1nyux {
public sealed class RequestTrace {
    public ContextBreakdown Context {get;set;}
    public List<string> Requests {get;set;}
    public List<TurnMetrics> Steps {get;set;}
    public RequestTrace(){Requests=new List<string>();Steps=new List<TurnMetrics>();}
    public void Capture(ChatRequest request,string protectedKey) {
        string key=String.IsNullOrEmpty(protectedKey)?"":Store.Decrypt(protectedKey);
        var messages=request.Messages.Select(m=>new {m.role,content=Diagnostics.RedactText(m.content,key),m.tool_call_id,
            tool_calls=m.tool_calls==null?null:RedactJson(Store.Json().Serialize(m.tool_calls),key)}).ToArray();
        string json=Store.Json().Serialize(new {messages,tools=RedactJson(request.ToolsJson,key)});
        if(Requests.Sum(s=>s.Length)+json.Length<=1024*1024)Requests.Add(json);
    }
    static object RedactJson(string value,string key) {
        if(String.IsNullOrEmpty(value))return null;
        string redacted=Diagnostics.RedactText(value,key);
        try{return Store.Json().DeserializeObject(redacted);}catch(ArgumentException){return redacted;}
    }
}

public sealed class InspectorWindow : Window {
    public InspectorWindow(Turn turn,bool dark) : this(turn,dark,null) {}

    public InspectorWindow(Turn turn,bool dark,string accentHex) {
        turn=turn??new Turn();
        Title="回合详情";Width=780;Height=560;MinWidth=480;MinHeight=340;
        WindowStartupLocation=WindowStartupLocation.CenterOwner;
        UiChrome.ApplyWindowTheme(this,dark,accentHex);

        var metrics=turn.Metrics??new TurnMetrics();
        RequestTrace trace=null;string traceError=null;
        try {trace=turn.Trace;}
        catch(Exception error){traceError="无法读取请求轨迹。"+Diagnostics.SafeText(error.Message);}
        var steps=turn.ToolSteps??new List<ToolStep>();
        string accentColor=dark?"#34D399":"#1B5E44";
        if(String.Equals(accentHex,"#1D4ED8",StringComparison.OrdinalIgnoreCase) || String.Equals(accentHex,"#2563EB",StringComparison.OrdinalIgnoreCase))
            accentColor=dark?"#60A5FA":"#1D4ED8";
        else if(String.Equals(accentHex,"#B45309",StringComparison.OrdinalIgnoreCase) || String.Equals(accentHex,"#C26A1B",StringComparison.OrdinalIgnoreCase))
            accentColor=dark?"#F59E0B":"#B45309";
        string successColor=dark?"#34D399":"#17523B";
        string errorColor=dark?"#F87171":"#9B2C1D";

        var layout=new DockPanel {Margin=new Thickness(16,14,16,16)};

        // Top summary card
        var summaryCard=new Border {
            CornerRadius=new CornerRadius(12),BorderThickness=new Thickness(1),
            Padding=new Thickness(16,12,16,12),Margin=new Thickness(0,0,0,12)
        };
        summaryCard.SetResourceReference(Border.BackgroundProperty,"SurfaceBg");
        summaryCard.SetResourceReference(Border.BorderBrushProperty,"BorderSubtle");

        var summaryDock=new DockPanel();
        var leftMeta=new StackPanel {Orientation=Orientation.Horizontal,VerticalAlignment=VerticalAlignment.Center};
        var modelPill=new Border {
            CornerRadius=new CornerRadius(6),Padding=new Thickness(9,3,9,3),
            Background=UiChrome.Ink(dark?"#1C2630":"#EBF2EE"),
            BorderThickness=new Thickness(1)
        };
        modelPill.SetResourceReference(Border.BorderBrushProperty,"BorderSubtle");
        var modelText=new TextBlock {
            Text=String.IsNullOrWhiteSpace(turn.Model)?"模型":turn.Model,
            FontSize=12,FontWeight=FontWeights.SemiBold,Foreground=UiChrome.Ink(accentColor)
        };
        modelPill.Child=modelText;
        leftMeta.Children.Add(modelPill);

        DateTimeOffset when;
        if(!String.IsNullOrEmpty(turn.TimestampUtc) && DateTimeOffset.TryParse(turn.TimestampUtc,out when)) {
            var timeLabel=new TextBlock {
                Text=when.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),
                FontSize=12,FontFamily=UiChrome.MonoFont,Margin=new Thickness(10,0,0,0),
                VerticalAlignment=VerticalAlignment.Center
            };
            timeLabel.SetResourceReference(TextBlock.ForegroundProperty,"TextMuted");
            leftMeta.Children.Add(timeLabel);
        }
        DockPanel.SetDock(leftMeta,Dock.Left);
        summaryDock.Children.Add(leftMeta);

        var statsRow=new WrapPanel {HorizontalAlignment=HorizontalAlignment.Right,VerticalAlignment=VerticalAlignment.Center};
        string speed=metrics.TokensPerSec>0?String.Format("{0:N1} tok/s",metrics.TokensPerSec):"—";
        AddStatChip(statsRow,"总耗时",String.Format("{0:N0} ms",metrics.TotalMs));
        AddStatChip(statsRow,"TTFT",String.Format("{0:N0} ms",metrics.TtftMs));
        AddStatChip(statsRow,"速率",speed);
        AddStatChip(statsRow,"KV 复用",String.Format("{0:N0}",metrics.KvReusedTokens));
        AddStatChip(statsRow,"Token",String.Format("{0:N0} in / {1:N0} out",turn.Input,turn.Output));
        summaryDock.Children.Add(statsRow);
        summaryCard.Child=summaryDock;
        DockPanel.SetDock(summaryCard,Dock.Top);
        layout.Children.Add(summaryCard);

        // Main tabs
        var tabs=new TabControl();

        // Tab 1: Execution Timeline
        var timeline=new StackPanel {Margin=new Thickness(18,16,18,16)};
        bool hasMetrics=metrics.TotalMs>0 || metrics.TtftMs>0 || metrics.GenMs>0 || steps.Count>0;
        if(!hasMetrics) {
            var empty=new TextBlock {
                Text="此回合暂无耗时与工具调用时间线数据。",
                FontSize=13.5,Margin=new Thickness(0,4,0,4)
            };
            empty.SetResourceReference(TextBlock.ForegroundProperty,"TextMuted");
            timeline.Children.Add(empty);
        } else {
            long scaleMax=Math.Max(1,Math.Max(metrics.TotalMs,Math.Max(metrics.TtftMs,metrics.GenMs)));
            foreach(var s in steps) if(s.DurationMs>scaleMax) scaleMax=s.DurationMs;
            AddTimelineRow(timeline,"首个 token (TTFT)",metrics.TtftMs,scaleMax,accentColor,null);
            AddTimelineRow(timeline,"模型生成",metrics.GenMs,scaleMax,accentColor,null);
            if(steps.Count>0) {
                var sep=new Border {Height=1,Margin=new Thickness(0,6,0,12)};
                sep.SetResourceReference(Border.BackgroundProperty,"BorderSubtle");
                timeline.Children.Add(sep);
                var stepHeading=new TextBlock {
                    Text="工具调用 ("+steps.Count+")",FontSize=13,FontWeight=FontWeights.SemiBold,Margin=new Thickness(0,0,0,10)
                };
                stepHeading.SetResourceReference(TextBlock.ForegroundProperty,"TextSecondary");
                timeline.Children.Add(stepHeading);
                foreach(var step in steps) {
                    AddTimelineRow(timeline,step.Name,step.DurationMs,scaleMax,
                        step.IsError?errorColor:successColor,step.IsError?"失败":"完成");
                }
            }
        }
        tabs.Items.Add(new TabItem {Header="执行时间线",Content=new ScrollViewer{Content=timeline,VerticalScrollBarVisibility=ScrollBarVisibility.Auto}});

        // Tab 2: Token & Context Breakdown
        var tokenScroll=new ScrollViewer {VerticalScrollBarVisibility=ScrollBarVisibility.Auto};
        var tokenPanel=new StackPanel {Margin=new Thickness(18,16,18,16)};
        var tokenRow=new WrapPanel {Margin=new Thickness(0,0,0,14)};
        AddStatBlock(tokenPanel,tokenRow,"输入 Tokens",String.Format("{0:N0}",turn.Input)+(turn.Estimated?" (估算)":""));
        AddStatBlock(tokenPanel,tokenRow,"缓存命中",String.Format("{0:N0}",turn.CachedInput));
        AddStatBlock(tokenPanel,tokenRow,"输出 Tokens",String.Format("{0:N0}",turn.Output)+(turn.Estimated?" (估算)":""));
        tokenPanel.Children.Add(tokenRow);

        var ctxDivider=new Border {Height=1,Margin=new Thickness(0,2,0,14)};
        ctxDivider.SetResourceReference(Border.BackgroundProperty,"BorderSubtle");
        tokenPanel.Children.Add(ctxDivider);

        var ctxTitle=new TextBlock {Text="上下文构成拆解",FontSize=14,FontWeight=FontWeights.SemiBold,Margin=new Thickness(0,0,0,10)};
        ctxTitle.SetResourceReference(TextBlock.ForegroundProperty,"TextPrimary");
        tokenPanel.Children.Add(ctxTitle);

        if(trace==null || trace.Context==null) {
            var noCtx=new TextBlock {Text="此回合没有记录上下文构成快照。",FontSize=13};
            noCtx.SetResourceReference(TextBlock.ForegroundProperty,"TextMuted");
            tokenPanel.Children.Add(noCtx);
        } else {
            var cb=trace.Context;
            int totalCtx=Math.Max(1,cb.ModelProfile+cb.ProjectAgentsMd+cb.Skills+cb.History+cb.Attachments+cb.Draft);
            AddBreakdownRow(tokenPanel,"模型指令 (AGENT.md)",cb.ModelProfile,totalCtx);
            AddBreakdownRow(tokenPanel,"项目 AGENTS.md",cb.ProjectAgentsMd,totalCtx);
            AddBreakdownRow(tokenPanel,"已启用 Skill",cb.Skills,totalCtx);
            AddBreakdownRow(tokenPanel,"对话历史",cb.History,totalCtx);
            AddBreakdownRow(tokenPanel,"文件附件",cb.Attachments,totalCtx);
            AddBreakdownRow(tokenPanel,"当前草稿",cb.Draft,totalCtx);
        }
        tokenScroll.Content=tokenPanel;
        tabs.Items.Add(new TabItem {Header="Token 与上下文",Content=tokenScroll});

        // Tab 3: Request Preview
        string prompt=trace==null||trace.Requests.Count==0?(traceError??"此回合没有请求快照。"):String.Join("\n\n",trace.Requests);
        string reqMeta=trace==null||trace.Requests.Count==0?"无请求记录":String.Format("共 {0} 步请求 · {1:N0} 字符",trace.Requests.Count,prompt.Length);
        tabs.Items.Add(new TabItem {Header="请求预览",Content=BuildCodeTab(prompt,reqMeta,"复制请求")});

        // Tab 4: Diagnostics
        string diag=LogExcerpt(turn);
        int diagLines=String.IsNullOrEmpty(diag)?0:diag.Split('\n').Length;
        string diagMeta=diag.StartsWith("此回合",StringComparison.Ordinal)||diag.StartsWith("诊断目录",StringComparison.Ordinal)?"无匹配日志":String.Format("时间窗口内 {0} 条日志",diagLines);
        tabs.Items.Add(new TabItem {Header="诊断",Content=BuildCodeTab(diag,diagMeta,"复制诊断")});

        layout.Children.Add(tabs);
        Content=layout;
    }

    void AddStatChip(Panel host,string label,string value) {
        var wrap=new StackPanel {Orientation=Orientation.Horizontal,Margin=new Thickness(14,2,0,2),VerticalAlignment=VerticalAlignment.Center};
        var k=new TextBlock {Text=label+" ",FontSize=12,VerticalAlignment=VerticalAlignment.Center};
        k.SetResourceReference(TextBlock.ForegroundProperty,"TextMuted");
        var v=new TextBlock {Text=value,FontSize=12.5,FontFamily=UiChrome.MonoFont,FontWeight=FontWeights.SemiBold,VerticalAlignment=VerticalAlignment.Center};
        v.SetResourceReference(TextBlock.ForegroundProperty,"TextPrimary");
        wrap.Children.Add(k);wrap.Children.Add(v);
        host.Children.Add(wrap);
    }

    void AddStatBlock(Panel parent,Panel host,string label,string value) {
        var box=new Border {
            CornerRadius=new CornerRadius(9),BorderThickness=new Thickness(1),
            Padding=new Thickness(14,10,14,10),Margin=new Thickness(0,0,10,6),MinWidth=145
        };
        box.SetResourceReference(Border.BackgroundProperty,"SurfaceSubtleBg");
        box.SetResourceReference(Border.BorderBrushProperty,"BorderSubtle");
        var stack=new StackPanel();
        var k=new TextBlock {Text=label,FontSize=12,Margin=new Thickness(0,0,0,3)};
        k.SetResourceReference(TextBlock.ForegroundProperty,"TextMuted");
        var v=new TextBlock {Text=value,FontSize=15,FontFamily=UiChrome.MonoFont,FontWeight=FontWeights.SemiBold};
        v.SetResourceReference(TextBlock.ForegroundProperty,"TextPrimary");
        stack.Children.Add(k);stack.Children.Add(v);
        box.Child=stack;
        host.Children.Add(box);
    }

    void AddTimelineRow(Panel panel,string name,long ms,long scaleMax,string dotHex,string badge) {
        var row=new StackPanel {Margin=new Thickness(0,0,0,12)};
        var header=new DockPanel {Margin=new Thickness(0,0,0,5)};

        var right=new TextBlock {
            Text=String.Format("{0:N0} ms",ms),FontFamily=UiChrome.MonoFont,FontSize=12.5,
            VerticalAlignment=VerticalAlignment.Center
        };
        right.SetResourceReference(TextBlock.ForegroundProperty,"TextSecondary");
        DockPanel.SetDock(right,Dock.Right);
        header.Children.Add(right);

        var left=new StackPanel {Orientation=Orientation.Horizontal,VerticalAlignment=VerticalAlignment.Center};
        left.Children.Add(new Ellipse {Width=7,Height=7,Fill=UiChrome.Ink(dotHex),Margin=new Thickness(0,0,8,0),VerticalAlignment=VerticalAlignment.Center});
        var title=new TextBlock {Text=name,FontSize=13.5,FontWeight=FontWeights.Medium,VerticalAlignment=VerticalAlignment.Center};
        title.SetResourceReference(TextBlock.ForegroundProperty,"TextPrimary");
        left.Children.Add(title);
        if(!String.IsNullOrEmpty(badge)) {
            var pill=new Border {
                CornerRadius=new CornerRadius(5),Padding=new Thickness(6,1,6,1),Margin=new Thickness(8,0,0,0),
                BorderThickness=new Thickness(1),VerticalAlignment=VerticalAlignment.Center
            };
            pill.SetResourceReference(Border.BackgroundProperty,"ChipBg");
            pill.SetResourceReference(Border.BorderBrushProperty,"ChipBorder");
            pill.Child=new TextBlock {Text=badge,FontSize=11,Foreground=UiChrome.Ink(dotHex)};
            left.Children.Add(pill);
        }
        header.Children.Add(left);
        row.Children.Add(header);

        var bar=new ProgressBar {Height=6,Minimum=0,Maximum=Math.Max(1,scaleMax),Value=Math.Max(0,ms),Foreground=UiChrome.Ink(dotHex)};
        row.Children.Add(bar);
        panel.Children.Add(row);
    }

    void AddBreakdownRow(Panel panel,string name,int tokens,int total) {
        var row=new StackPanel {Margin=new Thickness(0,0,0,10)};
        var top=new DockPanel {Margin=new Thickness(0,0,0,4)};
        var val=new TextBlock {
            Text=String.Format("{0:N0} tokens ({1:P0})",tokens,(double)tokens/total),
            FontFamily=UiChrome.MonoFont,FontSize=12,VerticalAlignment=VerticalAlignment.Center
        };
        val.SetResourceReference(TextBlock.ForegroundProperty,"TextSecondary");
        DockPanel.SetDock(val,Dock.Right);
        top.Children.Add(val);

        var lbl=new TextBlock {Text=name,FontSize=13};
        lbl.SetResourceReference(TextBlock.ForegroundProperty,"TextPrimary");
        top.Children.Add(lbl);
        row.Children.Add(top);
        row.Children.Add(new ProgressBar {Height=5,Minimum=0,Maximum=Math.Max(1,total),Value=Math.Max(0,tokens)});
        panel.Children.Add(row);
    }

    DockPanel BuildCodeTab(string value,string metaText,string buttonLabel) {
        var panel=new DockPanel {Margin=new Thickness(14,12,14,14)};
        var bar=new DockPanel {Margin=new Thickness(0,0,0,10)};
        var copy=new Button {Content=buttonLabel,Padding=new Thickness(11,4,11,4),MinHeight=28};
        var chipStyle=TryFindResource("ChipButton") as Style;
        if(chipStyle!=null) copy.Style=chipStyle;
        copy.Click+=(s,e)=>{
            try {
                Clipboard.SetText(value);
                copy.Content="已复制";
                var reset=new DispatcherTimer {Interval=TimeSpan.FromSeconds(1.5)};
                reset.Tick+=(s2,e2)=>{reset.Stop();copy.Content=buttonLabel;};
                reset.Start();
            } catch(System.Runtime.InteropServices.ExternalException) {}
        };
        DockPanel.SetDock(copy,Dock.Right);
        bar.Children.Add(copy);

        var info=new TextBlock {Text=metaText,FontSize=12.5,FontFamily=UiChrome.MonoFont,VerticalAlignment=VerticalAlignment.Center};
        info.SetResourceReference(TextBlock.ForegroundProperty,"TextMuted");
        bar.Children.Add(info);
        DockPanel.SetDock(bar,Dock.Top);
        panel.Children.Add(bar);

        var box=new TextBox {
            IsReadOnly=true,Text=value,TextWrapping=TextWrapping.Wrap,AcceptsReturn=true,
            FontFamily=UiChrome.MonoFont,FontSize=12.5,Padding=new Thickness(12,10,12,10),
            VerticalContentAlignment=VerticalAlignment.Top,VerticalScrollBarVisibility=ScrollBarVisibility.Auto
        };
        box.SetResourceReference(TextBox.BackgroundProperty,"InputBg");
        box.SetResourceReference(TextBox.ForegroundProperty,"TextPrimary");
        panel.Children.Add(box);
        return panel;
    }

    static string LogExcerpt(Turn turn) {
        DateTimeOffset when;
        if(!DateTimeOffset.TryParse(turn.TimestampUtc,out when))return "此回合没有诊断时间。";
        try {
            var first=when.AddMilliseconds(-(turn.Metrics??new TurnMetrics()).TotalMs-3000);
            var last=when.AddSeconds(3);var dir=Diagnostics.LogDirectory();
            var lines=Directory.GetFiles(dir,"harness-*.jsonl").OrderByDescending(s=>s).Take(2)
                .SelectMany(File.ReadLines).Where(line=>{
                    try{var e=Store.Json().Deserialize<Dictionary<string,object>>(line);DateTimeOffset ts;return e.ContainsKey("timestamp")&&DateTimeOffset.TryParse(Convert.ToString(e["timestamp"]),out ts)&&ts>=first&&ts<=last;}
                    catch(ArgumentException){return false;}
                }).Take(100);
            string result=String.Join("\n",lines);
            return result.Length==0?"此回合时间范围内没有诊断记录。":result;
        }catch(IOException){return "诊断目录不可用。";}catch(UnauthorizedAccessException){return "诊断目录不可访问。";}
    }
}
}
