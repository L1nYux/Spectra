using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;

namespace L1nyux {
public enum UsageTab { Overview, Models, Efficiency }
public enum UsageRange { All, Days30, Days7 }

public sealed class UsageTurn {
    public DateTime LocalDate;
    public string Model;
    public long Input;
    public long Output;
    public long Cached;
    public long TtftMs;
    public double TokensPerSec;
    public int ToolCount;
    public int ToolErrors;
}

public sealed class UsageChatSource {
    public string ChatId;
    public string ProjectId;
    public string UpdatedAtUtc;
    public bool NeedsDiskRead;
    public UsageTurn[] Turns;
}

public sealed class ModelUsageSummary {
    public string Model;
    public long Input;
    public long Output;
    public long Total;
    public long Cached;
    public int Turns;
    public double Share;
    public double CacheRate;
}

public sealed class DailyUsageBucket {
    public DateTime Date;
    public long Total;
    public int Messages;
    public Dictionary<string,long> ByModel;
    public DailyUsageBucket() {
        ByModel=new Dictionary<string,long>(StringComparer.OrdinalIgnoreCase);
    }
}

public sealed class UsageReport {
    public int SessionCount;
    public int MessageCount;
    public long TotalInput;
    public long TotalOutput;
    public long TotalTokens;
    public long TotalCached;
    public int ActiveDays;
    public double CacheHitRate;
    public string TopModel;
    public double AvgTokensPerSec;
    public long AvgTtftMs;
    public int TotalToolCalls;
    public int FailedToolCalls;
    public Dictionary<DateTime,DailyUsageBucket> DailyMap;
    public List<DailyUsageBucket> ActiveDaysList;
    public List<ModelUsageSummary> Models;
    public UsageReport() {
        DailyMap=new Dictionary<DateTime,DailyUsageBucket>();
        ActiveDaysList=new List<DailyUsageBucket>();
        Models=new List<ModelUsageSummary>();
    }
}

public static class UsageStats {
    public const string GeneralProjectKey="__general__";

    internal static DateTime ParseLocalDate(string primaryUtc,string fallbackUtc) {
        DateTime dt;
        if(!String.IsNullOrEmpty(primaryUtc) &&
           DateTime.TryParse(primaryUtc,CultureInfo.InvariantCulture,DateTimeStyles.RoundtripKind,out dt))
            return dt.ToLocalTime().Date;
        if(!String.IsNullOrEmpty(fallbackUtc) &&
           DateTime.TryParse(fallbackUtc,CultureInfo.InvariantCulture,DateTimeStyles.RoundtripKind,out dt))
            return dt.ToLocalTime().Date;
        return DateTime.UtcNow.ToLocalTime().Date;
    }

    internal static UsageTurn FromTurn(Turn selected,string chatUpdatedUtc) {
        if(selected==null)return null;
        long cached=selected.CachedInput;
        long ttft=0;
        double tps=0;
        if(selected.Metrics!=null) {
            if(selected.Metrics.KvReusedTokens>cached)cached=selected.Metrics.KvReusedTokens;
            ttft=selected.Metrics.TtftMs;
            tps=selected.Metrics.TokensPerSec;
        }
        int tools=0;
        int errors=0;
        if(selected.ToolSteps!=null) {
            tools=selected.ToolSteps.Count;
            for(int i=0;i<selected.ToolSteps.Count;i++) {
                if(selected.ToolSteps[i]!=null && selected.ToolSteps[i].IsError)errors++;
            }
        }
        return new UsageTurn {
            LocalDate=ParseLocalDate(selected.TimestampUtc,chatUpdatedUtc),
            Model=String.IsNullOrWhiteSpace(selected.Model)?"未知模型":selected.Model.Trim(),
            Input=Math.Max(0L,selected.Input),
            Output=Math.Max(0L,selected.Output),
            Cached=Math.Max(0L,cached),
            TtftMs=Math.Max(0L,ttft),
            TokensPerSec=tps>0?tps:0.0,
            ToolCount=tools,
            ToolErrors=errors
        };
    }

    public static List<UsageChatSource> CaptureSources(Workspace w) {
        var list=new List<UsageChatSource>();
        if(w==null || w.Chats==null)return list;
        foreach(var c in w.Chats) {
            if(c==null || !String.IsNullOrEmpty(c.TrashedAtUtc))continue;
            var src=new UsageChatSource {
                ChatId=c.Id,
                ProjectId=c.ProjectId,
                UpdatedAtUtc=c.UpdatedAtUtc
            };
            if(c.Index==null) {
                var turns=new List<UsageTurn>();
                if(c.Turns!=null) {
                    foreach(var t in c.Turns) {
                        var chosen=ReplyVersions.SelectedReply(c,t);
                        var ut=FromTurn(chosen,c.UpdatedAtUtc);
                        if(ut!=null) {
                            if(chosen!=t && String.IsNullOrEmpty(chosen.TimestampUtc) && !String.IsNullOrEmpty(t.TimestampUtc))
                                ut.LocalDate=ParseLocalDate(t.TimestampUtc,c.UpdatedAtUtc);
                            turns.Add(ut);
                        }
                    }
                }
                src.Turns=turns.ToArray();
            } else {
                src.NeedsDiskRead=true;
                src.Turns=new UsageTurn[0];
            }
            list.Add(src);
        }
        return list;
    }

    public static void LoadDiskSources(Space mode,IList<UsageChatSource> sources,CancellationToken token) {
        if(sources==null)return;
        for(int i=0;i<sources.Count;i++) {
            token.ThrowIfCancellationRequested();
            var src=sources[i];
            if(src==null || !src.NeedsDiskRead)continue;
            try {
                src.Turns=Store.ReadUsageTurns(mode,src.ChatId,src.UpdatedAtUtc);
                src.NeedsDiskRead=false;
            } catch(IOException) {
            } catch(InvalidDataException) {
            } catch(UnauthorizedAccessException) {
            } catch(ArgumentException) {
            } catch(InvalidOperationException) {
            }
        }
    }

    public static UsageReport Aggregate(IList<UsageChatSource> sources,Workspace w,string projectFilter,UsageRange range,DateTime todayLocal) {
        var report=new UsageReport();
        if(sources==null)return report;

        DateTime cutoff;
        if(range==UsageRange.Days7)cutoff=todayLocal.Date.AddDays(-6);
        else if(range==UsageRange.Days30)cutoff=todayLocal.Date.AddDays(-29);
        else cutoff=DateTime.MinValue;

        var modelMap=new Dictionary<string,ModelUsageSummary>(StringComparer.OrdinalIgnoreCase);
        double tpsSum=0;
        int tpsCount=0;
        long ttftSum=0;
        int ttftCount=0;

        for(int i=0;i<sources.Count;i++) {
            var src=sources[i];
            if(src==null || src.Turns==null || src.Turns.Length==0)continue;
            if(!MatchesProject(w,src.ProjectId,projectFilter))continue;

            bool chatMatched=false;
            for(int j=0;j<src.Turns.Length;j++) {
                var t=src.Turns[j];
                if(t==null)continue;
                DateTime day=t.LocalDate.Date;
                if(day<cutoff)continue;

                chatMatched=true;
                report.MessageCount+=2;
                long total=t.Input+t.Output;
                report.TotalInput+=t.Input;
                report.TotalOutput+=t.Output;
                report.TotalTokens+=total;
                report.TotalCached+=t.Cached;
                report.TotalToolCalls+=t.ToolCount;
                report.FailedToolCalls+=t.ToolErrors;

                if(t.TokensPerSec>0) { tpsSum+=t.TokensPerSec; tpsCount++; }
                if(t.TtftMs>0) { ttftSum+=t.TtftMs; ttftCount++; }

                DailyUsageBucket bucket;
                if(!report.DailyMap.TryGetValue(day,out bucket)) {
                    bucket=new DailyUsageBucket { Date=day };
                    report.DailyMap[day]=bucket;
                }
                bucket.Total+=total;
                bucket.Messages+=2;
                long prevDayModel;
                bucket.ByModel.TryGetValue(t.Model,out prevDayModel);
                bucket.ByModel[t.Model]=prevDayModel+total;

                ModelUsageSummary ms;
                if(!modelMap.TryGetValue(t.Model,out ms)) {
                    ms=new ModelUsageSummary { Model=t.Model };
                    modelMap[t.Model]=ms;
                }
                ms.Input+=t.Input;
                ms.Output+=t.Output;
                ms.Total+=total;
                ms.Cached+=t.Cached;
                ms.Turns++;
            }
            if(chatMatched)report.SessionCount++;
        }

        report.ActiveDays=report.DailyMap.Count;
        if(report.TotalInput>0)
            report.CacheHitRate=Math.Min(1.0,(double)report.TotalCached/report.TotalInput);
        if(tpsCount>0)report.AvgTokensPerSec=tpsSum/tpsCount;
        if(ttftCount>0)report.AvgTtftMs=ttftSum/ttftCount;

        report.ActiveDaysList=report.DailyMap.Values.OrderBy(b=>b.Date).ToList();
        report.Models=modelMap.Values
            .OrderByDescending(m=>m.Total)
            .ThenByDescending(m=>m.Turns)
            .ThenBy(m=>m.Model,StringComparer.OrdinalIgnoreCase)
            .ToList();

        for(int i=0;i<report.Models.Count;i++) {
            var m=report.Models[i];
            if(report.TotalTokens>0)m.Share=(double)m.Total/report.TotalTokens;
            else if(report.MessageCount>0)m.Share=(double)(m.Turns*2)/report.MessageCount;
            if(m.Input>0)m.CacheRate=Math.Min(1.0,(double)m.Cached/m.Input);
        }
        if(report.Models.Count>0)report.TopModel=report.Models[0].Model;
        return report;
    }

    static bool MatchesProject(Workspace w,string chatProjectId,string projectFilter) {
        if(String.IsNullOrEmpty(projectFilter))return true;
        bool resolved=w!=null && w.Projects!=null && w.Projects.Find(chatProjectId)!=null;
        if(projectFilter==GeneralProjectKey)return !resolved;
        return String.Equals(chatProjectId,projectFilter,StringComparison.Ordinal);
    }

    public static string FormatTokens(long n) {
        if(n<0)n=0;
        if(n>=1000000000L)return FormatCompact((double)n/1000000000.0,"B");
        if(n>=1000000L)return FormatCompact((double)n/1000000.0,"M");
        if(n>=1000L)return FormatCompact((double)n/1000.0,"k");
        return n.ToString("N0",CultureInfo.InvariantCulture);
    }

    static string FormatCompact(double val,string unit) {
        string rounded=val.ToString("0.0",CultureInfo.InvariantCulture);
        if(rounded.EndsWith(".0",StringComparison.Ordinal))rounded=rounded.Substring(0,rounded.Length-2);
        return rounded+unit;
    }

    public static string FormatPercent(double ratio) {
        if(ratio<0)ratio=0;
        if(ratio>1)ratio=1;
        return (ratio*100.0).ToString("0.0",CultureInfo.InvariantCulture)+"%";
    }

    public static long NiceCeiling(long maxVal) {
        if(maxVal<=0)return 4;
        if(maxVal<=4)return 4;
        double raw=(double)maxVal;
        double mag=Math.Pow(10.0,Math.Floor(Math.Log10(raw)));
        double norm=raw/mag;
        double step;
        if(norm<=1.0)step=1.0;
        else if(norm<=1.2)step=1.2;
        else if(norm<=1.6)step=1.6;
        else if(norm<=2.0)step=2.0;
        else if(norm<=2.4)step=2.4;
        else if(norm<=3.2)step=3.2;
        else if(norm<=4.0)step=4.0;
        else if(norm<=5.0)step=5.0;
        else if(norm<=6.0)step=6.0;
        else if(norm<=8.0)step=8.0;
        else step=10.0;
        long ceil=(long)Math.Ceiling(step*mag);
        long rem=ceil%4;
        if(rem!=0)ceil+=(4-rem);
        return Math.Max(4L,ceil);
    }
}

public static partial class Store {
    sealed class UsageCacheEntry {
        public long Length;
        public DateTime Stamp;
        public UsageTurn[] Turns;
    }

    static readonly Dictionary<string,UsageCacheEntry> usageCache=new Dictionary<string,UsageCacheEntry>(StringComparer.OrdinalIgnoreCase);

    internal static UsageTurn[] ReadUsageTurns(Space mode,string chatId,string fallbackUpdatedUtc) {
        lock(StorageGate) {
            string path=ChatPath(mode,chatId,".events.jsonl");
            var info=new FileInfo(path);
            if(!info.Exists)return new UsageTurn[0];
            UsageCacheEntry cached;
            if(usageCache.TryGetValue(path,out cached) && cached.Length==info.Length && cached.Stamp==info.LastWriteTimeUtc)
                return cached.Turns;

            var events=ReadEvents(path).Events;
            var turns=new List<Turn>();
            var turnIds=new HashSet<string>(StringComparer.Ordinal);
            var versions=new Dictionary<string,Turn>(StringComparer.Ordinal);
            var selection=new Dictionary<string,string>(StringComparer.Ordinal);

            for(int i=0;i<events.Count;i++) {
                var ev=events[i];
                if(ev==null)continue;
                if(ev.Type=="turn_complete") {
                    var t=EventTurn(ev);
                    if(turnIds.Add(t.Id))turns.Add(t);
                } else if(ev.Type=="reply_version" && ev.Payload!=null) {
                    object replyObj;
                    if(ev.Payload.TryGetValue("reply",out replyObj) && replyObj!=null) {
                        var reply=replyObj as Turn ?? Json().ConvertToType<Turn>(replyObj);
                        if(reply!=null) {
                            NormalizeTurn(reply);
                            if(!String.IsNullOrEmpty(reply.Id))versions[reply.Id]=reply;
                        }
                    }
                } else if(ev.Type=="reply_selected" && ev.Payload!=null) {
                    object tidObj,selObj;
                    if(ev.Payload.TryGetValue("turn_id",out tidObj) && ev.Payload.TryGetValue("selected",out selObj)) {
                        string tid=Convert.ToString(tidObj,CultureInfo.InvariantCulture);
                        string sel=Convert.ToString(selObj,CultureInfo.InvariantCulture);
                        if(!String.IsNullOrEmpty(tid))selection[tid]=sel??"";
                    }
                }
            }

            var result=new List<UsageTurn>(turns.Count);
            for(int i=0;i<turns.Count;i++) {
                var orig=turns[i];
                Turn chosen=orig;
                string selId;
                Turn alt;
                if(selection.TryGetValue(orig.Id,out selId) && !String.IsNullOrEmpty(selId) && versions.TryGetValue(selId,out alt))
                    chosen=alt;
                var ut=UsageStats.FromTurn(chosen,fallbackUpdatedUtc);
                if(ut!=null) {
                    if(chosen!=orig && String.IsNullOrEmpty(chosen.TimestampUtc) && !String.IsNullOrEmpty(orig.TimestampUtc))
                        ut.LocalDate=UsageStats.ParseLocalDate(orig.TimestampUtc,fallbackUpdatedUtc);
                    result.Add(ut);
                }
            }

            var arr=result.ToArray();
            if(usageCache.Count>=64 && !usageCache.ContainsKey(path))
                usageCache.Remove(usageCache.Keys.First());
            usageCache[path]=new UsageCacheEntry { Length=info.Length, Stamp=info.LastWriteTimeUtc, Turns=arr };
            return arr;
        }
    }
}
}
