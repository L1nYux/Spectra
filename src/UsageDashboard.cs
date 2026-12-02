using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace L1nyux {
public sealed partial class MainWindow {
    UsageTab usageTab=UsageTab.Overview;
    UsageRange usageRange=UsageRange.All;
    string usageProjectFilter=null;
    bool usageShowAllModels=false;
    CancellationTokenSource usageLoadCts;

    void CancelUsageLoad() {
        var cts=usageLoadCts;
        usageLoadCts=null;
        if(cts!=null) {
            try {cts.Cancel();} catch(ObjectDisposedException) {}
            try {cts.Dispose();} catch(Exception) {}
        }
    }

    static readonly string[] OnlineModelPalette={
        "#60A5FA","#3B82F6","#7C8EA6","#2563EB","#38BDF8","#2DD4BF","#818CF8","#F59E0B"
    };
    static readonly string[] LocalModelPalette={
        "#34D399","#10B981","#2DD4BF","#60A5FA","#38BDF8","#818CF8","#A78BFA","#F59E0B"
    };

    string ModelSeriesHex(int index) {
        string[] palette=Local?LocalModelPalette:OnlineModelPalette;
        return palette[Math.Abs(index)%palette.Length];
    }

    Border BuildUsageDashboard() {
        CancelUsageLoad();
        var sources=UsageStats.CaptureSources(w);
        bool needsDisk=sources.Any(s=>s.NeedsDiskRead);

        var cardSurface=root.Resources["SurfaceBg"] as Brush ?? Ink(T("#FFFFFF","#161B22"));
        var cardBorder=root.Resources["BorderSubtle"] as Brush ?? Ink(T("#E2E6E1","#262E38"));
        var card=new Border {
            Background=cardSurface,
            BorderBrush=cardBorder,
            BorderThickness=new Thickness(1),
            CornerRadius=new CornerRadius(14),
            Padding=new Thickness(16,14,16,14),
            Margin=new Thickness(0,0,0,12)
        };
        VisualEffects.AttachPrismRim(card,()=>VisualEffects.ParseColor(AccentTextHex(),Colors.Gray),()=>root.Resources["BorderSubtle"] as Brush ?? cardBorder);

        var outer=new StackPanel();
        card.Child=outer;

        var toolbar=new Grid();
        toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width=new GridLength(1,GridUnitType.Star) });
        toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width=GridLength.Auto });
        toolbar.RowDefinitions.Add(new RowDefinition { Height=GridLength.Auto });
        toolbar.RowDefinitions.Add(new RowDefinition { Height=GridLength.Auto });
        outer.Children.Add(toolbar);

        var tabGroup=new StackPanel {
            Orientation=Orientation.Horizontal,
            Margin=new Thickness(0,2,8,2),
            VerticalAlignment=VerticalAlignment.Center,
            HorizontalAlignment=HorizontalAlignment.Left
        };
        Grid.SetRow(tabGroup,0);
        Grid.SetColumn(tabGroup,0);
        toolbar.Children.Add(tabGroup);

        var rightGroup=new WrapPanel {
            Orientation=Orientation.Horizontal,
            Margin=new Thickness(0,2,0,2),
            VerticalAlignment=VerticalAlignment.Center,
            HorizontalAlignment=HorizontalAlignment.Right
        };
        Grid.SetRow(rightGroup,0);
        Grid.SetColumn(rightGroup,1);
        toolbar.Children.Add(rightGroup);

        bool narrowToolbar=false;
        toolbar.SizeChanged+=(s,e)=>{
            bool nextNarrow=e.NewSize.Width<530;
            if(nextNarrow==narrowToolbar)return;
            narrowToolbar=nextNarrow;
            if(nextNarrow) {
                Grid.SetRow(rightGroup,1);
                Grid.SetColumn(rightGroup,0);
                Grid.SetColumnSpan(rightGroup,2);
                rightGroup.HorizontalAlignment=HorizontalAlignment.Left;
                rightGroup.Margin=new Thickness(0,6,0,2);
            } else {
                Grid.SetRow(rightGroup,0);
                Grid.SetColumn(rightGroup,1);
                Grid.SetColumnSpan(rightGroup,1);
                rightGroup.HorizontalAlignment=HorizontalAlignment.Right;
                rightGroup.Margin=new Thickness(0,2,0,2);
            }
        };

        var contentHost=new Grid { Margin=new Thickness(0,12,0,0) };
        outer.Children.Add(contentHost);

        Action refreshView=null;
        var tabButtons=new List<KeyValuePair<UsageTab,Button>>();
        var rangeButtons=new List<KeyValuePair<UsageRange,Button>>();

        Action stylePills=()=>{
            Brush activeBg=root.Resources["SurfaceHoverBg"] as Brush ?? Ink(T("#EAEFEA","#252C36"));
            Brush activeBorder=root.Resources["BorderDefault"] as Brush ?? Ink(T("#CFD6D0","#36404D"));
            Brush activeFg=Ink(TextPrimaryHex());
            Brush idleFg=Ink(TextMutedHex());
            foreach(var pair in tabButtons) {
                bool on=pair.Key==usageTab;
                pair.Value.Background=on?activeBg:Brushes.Transparent;
                pair.Value.BorderBrush=on?activeBorder:Brushes.Transparent;
                pair.Value.Foreground=on?activeFg:idleFg;
                pair.Value.FontWeight=on?FontWeights.SemiBold:FontWeights.Medium;
            }
            foreach(var pair in rangeButtons) {
                bool on=pair.Key==usageRange;
                pair.Value.Background=on?activeBg:Brushes.Transparent;
                pair.Value.BorderBrush=on?activeBorder:Brushes.Transparent;
                pair.Value.Foreground=on?activeFg:idleFg;
                pair.Value.FontWeight=on?FontWeights.SemiBold:FontWeights.Medium;
            }
        };

        Func<string,Button> makePill=label=>{
            return new Button {
                Style=StyleRes("GhostButton"),
                Content=label,
                MinHeight=26,
                Padding=new Thickness(10,3,10,3),
                FontSize=12.5,
                Margin=new Thickness(0,0,4,0)
            };
        };

        var tabDefs=new[] {
            new KeyValuePair<UsageTab,string>(UsageTab.Overview,"概览"),
            new KeyValuePair<UsageTab,string>(UsageTab.Models,"模型"),
            new KeyValuePair<UsageTab,string>(UsageTab.Efficiency,"效率")
        };
        foreach(var def in tabDefs) {
            var target=def.Key;
            var btn=makePill(def.Value);
            btn.Click+=(s,e)=>{
                if(usageTab==target)return;
                usageTab=target;
                usageShowAllModels=false;
                stylePills();
                refreshView();
            };
            tabButtons.Add(new KeyValuePair<UsageTab,Button>(target,btn));
            tabGroup.Children.Add(btn);
        }

        // Project filter ComboBox
        var filterKeys=new List<string> { null };
        var filterLabels=new List<string> { "全部项目" };
        if(w.Projects!=null && w.Projects.Items!=null) {
            foreach(var proj in w.Projects.Items) {
                if(proj==null)continue;
                filterKeys.Add(proj.Id);
                filterLabels.Add(proj.Name);
            }
            bool hasGeneral=sources.Any(s=>w.Projects.Find(s.ProjectId)==null);
            if(w.Projects.Items.Count>0 && hasGeneral) {
                filterKeys.Add(UsageStats.GeneralProjectKey);
                filterLabels.Add("常规对话");
            }
        }
        int selectedFilterIdx=filterKeys.IndexOf(usageProjectFilter);
        if(selectedFilterIdx<0) { usageProjectFilter=null; selectedFilterIdx=0; }

        var projectCombo=new ComboBox {
            ItemsSource=filterLabels,
            SelectedIndex=selectedFilterIdx,
            MinHeight=26,
            Height=26,
            FontSize=12,
            Padding=new Thickness(6,2,6,2),
            MinWidth=104,
            MaxWidth=168,
            Margin=new Thickness(0,0,8,0),
            VerticalAlignment=VerticalAlignment.Center
        };
        Named(projectCombo,"用量筛选项目");
        projectCombo.SelectionChanged+=(s,e)=>{
            int idx=projectCombo.SelectedIndex;
            if(idx>=0 && idx<filterKeys.Count) {
                usageProjectFilter=filterKeys[idx];
                refreshView();
            }
        };
        rightGroup.Children.Add(projectCombo);

        var rangeDefs=new[] {
            new KeyValuePair<UsageRange,string>(UsageRange.All,"全部"),
            new KeyValuePair<UsageRange,string>(UsageRange.Days30,"30 天"),
            new KeyValuePair<UsageRange,string>(UsageRange.Days7,"7 天")
        };
        foreach(var def in rangeDefs) {
            var target=def.Key;
            var btn=makePill(def.Value);
            btn.Click+=(s,e)=>{
                if(usageRange==target)return;
                usageRange=target;
                stylePills();
                refreshView();
            };
            rangeButtons.Add(new KeyValuePair<UsageRange,Button>(target,btn));
            rightGroup.Children.Add(btn);
        }

        stylePills();

        refreshView=()=>{
            var report=UsageStats.Aggregate(sources,w,usageProjectFilter,usageRange,DateTime.Now.Date);
            contentHost.Children.Clear();
            UIElement view;
            if(usageTab==UsageTab.Overview)view=BuildOverviewContent(report);
            else if(usageTab==UsageTab.Models)view=BuildModelsContent(report,refreshView);
            else view=BuildEfficiencyContent(report);
            contentHost.Children.Add(view);
        };

        refreshView();

        if(needsDisk) {
            var cts=new CancellationTokenSource();
            usageLoadCts=cts;
            var token=cts.Token;
            var mode=w.Mode;
            Task.Run(()=>{
                try {
                    UsageStats.LoadDiskSources(mode,sources,token);
                } catch(OperationCanceledException) {
                    return;
                }
                if(token.IsCancellationRequested || closing)return;
                Dispatcher.BeginInvoke(new Action(()=>{
                    if(closing || token.IsCancellationRequested || !contentHost.IsLoaded)return;
                    refreshView();
                }));
            });
        }

        return card;
    }

    Border MakeKpiCard(string title,string value,string subtitle,string valueTooltip=null) {
        var subtle=root.Resources["SurfaceSubtleBg"] as Brush ?? Ink(T("#F8F9F7","#1C222B"));
        var border=root.Resources["BorderSubtle"] as Brush ?? Ink(T("#E2E6E1","#262E38"));
        var box=new Border {
            Background=subtle,
            BorderBrush=border,
            BorderThickness=new Thickness(1),
            CornerRadius=new CornerRadius(10),
            Padding=new Thickness(12,10,12,10),
            Margin=new Thickness(3)
        };
        var stack=new StackPanel();
        var titleBlock=Label(title,11.5,TextMutedHex());
        titleBlock.TextWrapping=TextWrapping.NoWrap;
        titleBlock.TextTrimming=TextTrimming.CharacterEllipsis;
        stack.Children.Add(titleBlock);

        var valBlock=new TextBlock {
            Text=value,
            FontSize=subtitle==null?20:19,
            FontWeight=FontWeights.SemiBold,
            Foreground=Ink(TextHeadingHex()),
            TextWrapping=TextWrapping.NoWrap,
            TextTrimming=TextTrimming.CharacterEllipsis,
            Margin=new Thickness(0,4,0,0)
        };
        if(!String.IsNullOrEmpty(valueTooltip))valBlock.ToolTip=valueTooltip;
        stack.Children.Add(valBlock);

        if(!String.IsNullOrEmpty(subtitle)) {
            var subBlock=new TextBlock {
                Text=subtitle,
                FontSize=11,
                Foreground=Ink(TextMutedHex()),
                TextWrapping=TextWrapping.NoWrap,
                TextTrimming=TextTrimming.CharacterEllipsis,
                Margin=new Thickness(0,3,0,0)
            };
            stack.Children.Add(subBlock);
        }
        box.Child=stack;
        return box;
    }

    UIElement BuildOverviewContent(UsageReport report) {
        var rootStack=new StackPanel();

        var kpiGrid=new UniformGrid {
            Columns=3,
            Margin=new Thickness(-3,0,-3,10)
        };
        kpiGrid.SizeChanged+=(s,e)=>{
            int cols=e.NewSize.Width<430?2:3;
            if(kpiGrid.Columns!=cols)kpiGrid.Columns=cols;
        };

        string tokenSub="暂无用量";
        if(report.TotalTokens>0) {
            double inPct=(double)report.TotalInput/report.TotalTokens;
            double outPct=(double)report.TotalOutput/report.TotalTokens;
            tokenSub="输入 "+UsageStats.FormatPercent(inPct)+" · 输出 "+UsageStats.FormatPercent(outPct);
        }
        string topModel=String.IsNullOrEmpty(report.TopModel)?"暂无":report.TopModel;

        kpiGrid.Children.Add(MakeKpiCard("会话数",report.SessionCount.ToString("N0",CultureInfo.InvariantCulture),null));
        kpiGrid.Children.Add(MakeKpiCard("消息数",report.MessageCount.ToString("N0",CultureInfo.InvariantCulture),null));
        kpiGrid.Children.Add(MakeKpiCard("Token 总量",UsageStats.FormatTokens(report.TotalTokens),tokenSub,
            report.TotalTokens>0?String.Format(CultureInfo.InvariantCulture,"输入 {0:N0} · 输出 {1:N0}",report.TotalInput,report.TotalOutput):null));
        kpiGrid.Children.Add(MakeKpiCard("活跃天数",report.ActiveDays.ToString("N0",CultureInfo.InvariantCulture),null));
        kpiGrid.Children.Add(MakeKpiCard("缓存命中率",report.TotalInput>0?UsageStats.FormatPercent(report.CacheHitRate):"0.0%",null));
        var modelCard=MakeKpiCard("最常用模型",topModel,null,topModel);
        var modelText=(TextBlock)((StackPanel)modelCard.Child).Children[1];
        modelText.FontSize=15.5;
        modelText.Margin=new Thickness(0,7,0,0);
        kpiGrid.Children.Add(modelCard);

        rootStack.Children.Add(kpiGrid);
        rootStack.Children.Add(BuildActivityHeatmap(report));
        return rootStack;
    }

    UIElement BuildActivityHeatmap(UsageReport report) {
        const int weeks=26;
        const int rows=7;
        DateTime today=DateTime.Now.Date;
        int endDow=(int)today.DayOfWeek;
        DateTime gridEnd=today.AddDays(6-endDow);
        DateTime gridStart=gridEnd.AddDays(-(weeks*rows-1));

        long maxScore=0;
        bool useTokens=report.TotalTokens>0;
        foreach(var kv in report.DailyMap) {
            if(kv.Key<gridStart || kv.Key>today)continue;
            long val=useTokens?kv.Value.Total:kv.Value.Messages;
            if(val>maxScore)maxScore=val;
        }

        Color emptyBg=VisualEffects.ParseColor(T("#EAEFEA","#1F252D"),Colors.Gray);
        Color accent=VisualEffects.ParseColor(AccentTextHex(),Color.FromRgb(96,165,250));
        Color surface=VisualEffects.ParseColor(T("#F4F6F4","#141920"),Colors.Black);
        Brush[] levelBrushes=new Brush[5];
        levelBrushes[0]=new SolidColorBrush(emptyBg); levelBrushes[0].Freeze();
        double[] weights=new double[]{ 0, 0.24, 0.46, 0.72, 1.0 };
        for(int lvl=1;lvl<=4;lvl++) {
            var b=new SolidColorBrush(VisualEffects.Blend(surface,accent,weights[lvl]));
            b.Freeze();
            levelBrushes[lvl]=b;
        }
        Brush hoverBorder=Ink(AccentTextHex());

        var heatmap=new UniformGrid {
            Rows=rows,
            Columns=weeks,
            Height=126
        };
        heatmap.SizeChanged+=(s,e)=>{
            double wdt=e.NewSize.Width;
            if(wdt<=1)return;
            double target=Math.Max(78.0,Math.Min(148.0,(wdt/weeks)*rows));
            if(Math.Abs(heatmap.Height-target)>0.8)heatmap.Height=target;
        };

        for(int r=0;r<rows;r++) {
            for(int c=0;c<weeks;c++) {
                DateTime day=gridStart.AddDays(c*rows+r);
                bool future=day>today;
                DailyUsageBucket bucket=null;
                if(!future)report.DailyMap.TryGetValue(day,out bucket);

                int level=0;
                if(bucket!=null) {
                    long val=useTokens?bucket.Total:bucket.Messages;
                    if(val>0 && maxScore>0) {
                        double ratio=(double)val/maxScore;
                        level=ratio>=0.75?4:ratio>=0.45?3:ratio>=0.18?2:1;
                    } else if(bucket.Messages>0) {
                        level=1;
                    }
                }

                string tip;
                if(future)tip=day.ToString("yyyy年M月d日",CultureInfo.InvariantCulture);
                else if(bucket==null)tip=day.ToString("yyyy年M月d日",CultureInfo.InvariantCulture)+"\n无活动";
                else tip=String.Format(CultureInfo.InvariantCulture,"{0}\n{1} 条消息 · {2} tokens",
                    day.ToString("yyyy年M月d日",CultureInfo.InvariantCulture),bucket.Messages,UsageStats.FormatTokens(bucket.Total));

                var tile=new Border {
                    Margin=new Thickness(1.5),
                    CornerRadius=new CornerRadius(3),
                    Background=levelBrushes[level],
                    BorderThickness=new Thickness(1),
                    BorderBrush=Brushes.Transparent,
                    Opacity=future?0.35:1.0,
                    ToolTip=tip
                };
                if(!future) {
                    tile.MouseEnter+=(s,e)=>{ tile.BorderBrush=hoverBorder; };
                    tile.MouseLeave+=(s,e)=>{ tile.BorderBrush=Brushes.Transparent; };
                }
                heatmap.Children.Add(tile);
            }
        }
        return heatmap;
    }

    UIElement BuildModelsContent(UsageReport report,Action refresh) {
        var stack=new StackPanel();
        if(report.Models.Count==0) {
            var empty=new Border {
                Background=root.Resources["SurfaceSubtleBg"] as Brush ?? Ink(T("#F8F9F7","#1C222B")),
                BorderBrush=root.Resources["BorderSubtle"] as Brush ?? Ink(T("#E2E6E1","#262E38")),
                BorderThickness=new Thickness(1),
                CornerRadius=new CornerRadius(10),
                Padding=new Thickness(18,26,18,26)
            };
            var msg=Label("暂无模型用量记录。开始对话后，这里将展示每日 Token 消耗与模型占比。",13,TextMutedHex());
            msg.TextAlignment=TextAlignment.Center;
            empty.Child=msg;
            stack.Children.Add(empty);
            return stack;
        }

        // Map each model to its palette color consistently across chart & breakdown
        var modelColorMap=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        for(int i=0;i<report.Models.Count;i++) {
            modelColorMap[report.Models[i].Model]=ModelSeriesHex(i);
        }

        stack.Children.Add(BuildStackedDailyChart(report,modelColorMap));
        Gap(stack,12);

        int limit=usageShowAllModels?report.Models.Count:Math.Min(8,report.Models.Count);
        for(int i=0;i<limit;i++) {
            var m=report.Models[i];
            string hex;
            if(!modelColorMap.TryGetValue(m.Model,out hex))hex=ModelSeriesHex(i);

            var row=new Grid { Margin=new Thickness(0,4,0,4) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width=GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width=new GridLength(1,GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width=GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width=GridLength.Auto });

            var swatch=new Border {
                Width=10,Height=10,CornerRadius=new CornerRadius(3),
                Background=Ink(hex),
                VerticalAlignment=VerticalAlignment.Center,
                Margin=new Thickness(0,0,9,0)
            };
            Grid.SetColumn(swatch,0);
            row.Children.Add(swatch);

            var name=new TextBlock {
                Text=m.Model,
                FontSize=12.5,
                FontWeight=FontWeights.SemiBold,
                Foreground=Ink(TextPrimaryHex()),
                TextTrimming=TextTrimming.CharacterEllipsis,
                VerticalAlignment=VerticalAlignment.Center,
                Margin=new Thickness(0,0,8,0),
                ToolTip=m.Model
            };
            Grid.SetColumn(name,1);
            row.Children.Add(name);

            string detailText;
            if(m.Total>0) {
                detailText=UsageStats.FormatTokens(m.Input)+" in · "+UsageStats.FormatTokens(m.Output)+" out";
                if(m.Cached>0)detailText+=" · "+((int)Math.Round(m.CacheRate*100.0))+"% 缓存";
            } else {
                detailText=m.Turns+" 轮对话";
            }
            var detail=new TextBlock {
                Text=detailText,
                FontSize=11.5,
                FontFamily=MonoFont,
                Foreground=Ink(TextMutedHex()),
                VerticalAlignment=VerticalAlignment.Center,
                Margin=new Thickness(0,0,10,0)
            };
            Grid.SetColumn(detail,2);
            row.Children.Add(detail);

            var share=new TextBlock {
                Text=UsageStats.FormatPercent(m.Share),
                FontSize=12.5,
                FontFamily=MonoFont,
                FontWeight=FontWeights.SemiBold,
                Foreground=Ink(TextPrimaryHex()),
                MinWidth=44,
                TextAlignment=TextAlignment.Right,
                VerticalAlignment=VerticalAlignment.Center
            };
            Grid.SetColumn(share,3);
            row.Children.Add(share);

            stack.Children.Add(row);
        }

        if(report.Models.Count>8) {
            var toggle=ChipBtn(usageShowAllModels?"收起模型列表":"展开全部 "+report.Models.Count+" 个模型",()=>{
                usageShowAllModels=!usageShowAllModels;
                refresh();
            });
            toggle.HorizontalAlignment=HorizontalAlignment.Left;
            toggle.Margin=new Thickness(0,6,0,0);
            stack.Children.Add(toggle);
        }

        return stack;
    }

    UIElement BuildStackedDailyChart(UsageReport report,Dictionary<string,string> modelColorMap) {
        const double plotHeight=152.0;
        var days=report.ActiveDaysList.Skip(Math.Max(0,report.ActiveDaysList.Count-12)).ToList();
        bool useTokens=report.TotalTokens>0;

        long rawMax=0;
        foreach(var d in days) {
            long val=useTokens?d.Total:d.Messages;
            if(val>rawMax)rawMax=val;
        }
        long yMax=UsageStats.NiceCeiling(rawMax);

        var chartGrid=new Grid();
        chartGrid.ColumnDefinitions.Add(new ColumnDefinition { Width=GridLength.Auto });
        chartGrid.ColumnDefinitions.Add(new ColumnDefinition { Width=new GridLength(1,GridUnitType.Star) });
        chartGrid.RowDefinitions.Add(new RowDefinition { Height=new GridLength(plotHeight) });
        chartGrid.RowDefinitions.Add(new RowDefinition { Height=GridLength.Auto });

        // Y-axis tick labels (5 labels: 100%, 75%, 50%, 25%, 0)
        var tickGrid=new Grid { Height=plotHeight, Margin=new Thickness(0,0,10,0) };
        double[] fracs=new double[]{ 1.0, 0.75, 0.5, 0.25, 0.0 };
        for(int i=0;i<5;i++) {
            long tickVal=(long)Math.Round(yMax*fracs[i]);
            var lbl=new TextBlock {
                Text=tickVal==0?"0":(useTokens?UsageStats.FormatTokens(tickVal):tickVal.ToString(CultureInfo.InvariantCulture)),
                FontSize=11,
                FontFamily=MonoFont,
                Foreground=Ink(TextMutedHex()),
                HorizontalAlignment=HorizontalAlignment.Right,
                VerticalAlignment=i==0?VerticalAlignment.Top:i==4?VerticalAlignment.Bottom:VerticalAlignment.Top
            };
            if(i>0 && i<4)lbl.Margin=new Thickness(0,plotHeight*(1.0-fracs[i])-7,0,0);
            tickGrid.Children.Add(lbl);
        }
        Grid.SetColumn(tickGrid,0);
        Grid.SetRow(tickGrid,0);
        chartGrid.Children.Add(tickGrid);

        // Plot canvas with subtle horizontal gridlines and bars
        var plotArea=new Grid { Height=plotHeight };
        Brush lineBrush=Ink(T("#EAEFEA","#222933"));
        for(int i=0;i<5;i++) {
            var line=new Border {
                Height=1,
                Background=lineBrush,
                VerticalAlignment=i==4?VerticalAlignment.Bottom:VerticalAlignment.Top,
                IsHitTestVisible=false
            };
            if(i>0 && i<4)line.Margin=new Thickness(0,plotHeight*(1.0-fracs[i]),0,0);
            plotArea.Children.Add(line);
        }

        var barsUniform=new UniformGrid {
            Rows=1,
            Columns=days.Count,
            Height=plotHeight,
            VerticalAlignment=VerticalAlignment.Bottom
        };
        var xLabels=new UniformGrid {
            Rows=1,
            Columns=days.Count,
            Margin=new Thickness(0,6,0,0)
        };

        bool compactDates=days.Count>=8;
        foreach(var d in days) {
            long dayVal=useTokens?d.Total:d.Messages;
            double barH=yMax>0&&dayVal>0?Math.Max(4.0,plotHeight*((double)dayVal/yMax)):0.0;
            if(barH>plotHeight)barH=plotHeight;

            var colHost=new Grid {
                Margin=new Thickness(3,0,3,0),
                Background=Brushes.Transparent
            };

            if(barH>0) {
                var barFrame=new Border {
                    Height=barH,
                    VerticalAlignment=VerticalAlignment.Bottom,
                    CornerRadius=new CornerRadius(4,4,0,0),
                    ClipToBounds=true
                };

                var segStack=new StackPanel {
                    Orientation=Orientation.Vertical,
                    VerticalAlignment=VerticalAlignment.Bottom
                };

                if(useTokens && d.ByModel.Count>0) {
                    var orderedSegs=d.ByModel
                        .Where(kv=>kv.Value>0)
                        .OrderBy(kv=>{
                            int idx=report.Models.FindIndex(m=>String.Equals(m.Model,kv.Key,StringComparison.OrdinalIgnoreCase));
                            return idx<0?Int32.MaxValue:idx;
                        })
                        .ToList();
                    // Render secondary segments on top, primary segment at bottom matching Image 2
                    orderedSegs.Reverse();
                    double used=0;
                    for(int k=0;k<orderedSegs.Count;k++) {
                        var seg=orderedSegs[k];
                        string hex;
                        if(!modelColorMap.TryGetValue(seg.Key,out hex))hex=ModelSeriesHex(k);
                        double segH=(k==orderedSegs.Count-1)
                            ?Math.Max(1.0,barH-used)
                            :Math.Max(1.0,barH*((double)seg.Value/d.Total));
                        used+=segH;
                        segStack.Children.Add(new Border {
                            Height=segH,
                            Background=Ink(hex)
                        });
                    }
                } else {
                    segStack.Children.Add(new Border {
                        Height=barH,
                        Background=Ink(AccentTextHex())
                    });
                }

                barFrame.Child=segStack;
                colHost.Children.Add(barFrame);
            }

            // Build day hover tooltip
            var tipLines=new List<string> {
                d.Date.ToString("yyyy年M月d日",CultureInfo.InvariantCulture)+" · "+
                (useTokens?UsageStats.FormatTokens(d.Total)+" tokens":d.Messages+" 条消息")
            };
            if(useTokens) {
                foreach(var seg in d.ByModel.Where(kv=>kv.Value>0).OrderByDescending(kv=>kv.Value).Take(5)) {
                    tipLines.Add(seg.Key+": "+UsageStats.FormatTokens(seg.Value));
                }
            }
            colHost.ToolTip=String.Join("\n",tipLines.ToArray());
            colHost.MouseEnter+=(s,e)=>{ colHost.Opacity=0.86; };
            colHost.MouseLeave+=(s,e)=>{ colHost.Opacity=1.0; };
            barsUniform.Children.Add(colHost);

            var xLbl=new TextBlock {
                Text=compactDates?d.Date.ToString("M/d",CultureInfo.InvariantCulture):d.Date.ToString("M月d日",CultureInfo.InvariantCulture),
                FontSize=10.5,
                Foreground=Ink(TextMutedHex()),
                HorizontalAlignment=HorizontalAlignment.Center,
                TextTrimming=TextTrimming.CharacterEllipsis
            };
            xLabels.Children.Add(xLbl);
        }

        plotArea.Children.Add(barsUniform);
        Grid.SetColumn(plotArea,1);
        Grid.SetRow(plotArea,0);
        chartGrid.Children.Add(plotArea);

        Grid.SetColumn(xLabels,1);
        Grid.SetRow(xLabels,1);
        chartGrid.Children.Add(xLabels);

        return chartGrid;
    }

    UIElement BuildEfficiencyContent(UsageReport report) {
        var stack=new StackPanel();

        var kpiGrid=new UniformGrid {
            Columns=2,
            Margin=new Thickness(-3,0,-3,10)
        };

        string tpsText=report.AvgTokensPerSec>0?report.AvgTokensPerSec.ToString("0.0",CultureInfo.InvariantCulture)+" tok/s":"暂无数据";
        string ttftText=report.AvgTtftMs>0?report.AvgTtftMs.ToString("N0",CultureInfo.InvariantCulture)+" ms":"暂无数据";
        string cacheSub=report.TotalInput>0?"累计输入命中率 "+UsageStats.FormatPercent(report.CacheHitRate):"暂无输入记录";
        string toolVal=report.TotalToolCalls.ToString("N0",CultureInfo.InvariantCulture)+" 次";
        string toolSub=report.TotalToolCalls==0
            ?"尚未触发工作区工具"
            :"成功率 "+UsageStats.FormatPercent((double)(report.TotalToolCalls-report.FailedToolCalls)/report.TotalToolCalls);

        kpiGrid.Children.Add(MakeKpiCard("平均生成速度",tpsText,"含记录指标的回复平均值"));
        kpiGrid.Children.Add(MakeKpiCard("平均首字延迟",ttftText,"从发送至首字响应耗时"));
        kpiGrid.Children.Add(MakeKpiCard("缓存节省 Token",UsageStats.FormatTokens(report.TotalCached),cacheSub));
        kpiGrid.Children.Add(MakeKpiCard("工具调用",toolVal,toolSub));
        stack.Children.Add(kpiGrid);

        // Active engine & capacity summary strip
        var activePreset=Local?null:ProjectTemplates.TemplatePreset(w,Chat)??w.ActivePreset();
        int capacity=Local?w.Profile.Limit:(activePreset==null?128000:activePreset.ContextLimit);
        string activeModel=ModelReady?ProjectTemplates.ModelName(w,Chat):"未选择模型";
        string engineLabel=Local?"本地离线 GGUF 引擎":(activePreset!=null?activePreset.Name+" ("+(activePreset.Protocol=="anthropic"?"Anthropic":"OpenAI")+")":"HTTPS API 引擎");

        var summaryBox=new Border {
            Background=root.Resources["SurfaceSubtleBg"] as Brush ?? Ink(T("#F8F9F7","#1C222B")),
            BorderBrush=root.Resources["BorderSubtle"] as Brush ?? Ink(T("#E2E6E1","#262E38")),
            BorderThickness=new Thickness(1),
            CornerRadius=new CornerRadius(10),
            Padding=new Thickness(12,10,12,10)
        };
        var row=new DockPanel();
        var configBtn=GhostBtn("模型设置",()=>Navigate("settings"));
        configBtn.MinHeight=28;
        configBtn.Padding=new Thickness(10,3,10,3);
        configBtn.FontSize=12;
        DockPanel.SetDock(configBtn,Dock.Right);
        row.Children.Add(configBtn);

        var infoStack=new StackPanel { VerticalAlignment=VerticalAlignment.Center };
        var topLine=Label("当前引擎 · "+engineLabel,12,TextMutedHex());
        var bottomLine=new TextBlock {
            Text=activeModel+" · 上下文上限 "+capacity.ToString("N0",CultureInfo.InvariantCulture)+" tokens",
            FontSize=12.5,
            FontWeight=FontWeights.SemiBold,
            Foreground=Ink(TextPrimaryHex()),
            TextTrimming=TextTrimming.CharacterEllipsis,
            Margin=new Thickness(0,3,8,0)
        };
        infoStack.Children.Add(topLine);
        infoStack.Children.Add(bottomLine);
        row.Children.Add(infoStack);
        summaryBox.Child=row;
        stack.Children.Add(summaryBox);

        return stack;
    }
}
}
