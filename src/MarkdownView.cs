using System;
using System.Diagnostics;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
namespace L1nyux {
public static class MarkdownView {
    static readonly Regex inline=new Regex(@"(?<code>\x60[^\x60]+\x60)|(?<strong>\*\*[^*]+\*\*)|(?<em>\*[^*]+\*)|(?<strike>~~[^~]+~~)|(?<link>\[[^\]\r\n]+\]\([^\s)]+\))",
        RegexOptions.CultureInvariant,TimeSpan.FromMilliseconds(100));
    public static bool SafeLink(string text,out Uri uri) {
        return Uri.TryCreate(text,UriKind.Absolute,out uri)&&(uri.Scheme=="https"||uri.Scheme=="http")&&uri.UserInfo.Length==0;
    }
    static void Inlines(Paragraph block,string source,Brush linkInk,Brush codeBg) {
        int at=0;
        foreach(Match match in inline.Matches(source)) {
            if(match.Index>at)block.Inlines.Add(new Run(source.Substring(at,match.Index-at)));
            string value=match.Value;at=match.Index+match.Length;
            if(match.Groups["code"].Success) {
                block.Inlines.Add(new Run(" "+value.Substring(1,value.Length-2)+" ") {
                    FontFamily=UiChrome.MonoFont,FontSize=13,Background=codeBg
                });
            }
            else if(match.Groups["strong"].Success)block.Inlines.Add(new Bold(new Run(value.Substring(2,value.Length-4))));
            else if(match.Groups["em"].Success)block.Inlines.Add(new Italic(new Run(value.Substring(1,value.Length-2))));
            else if(match.Groups["strike"].Success)block.Inlines.Add(new Run(value.Substring(2,value.Length-4)){TextDecorations=TextDecorations.Strikethrough});
            else {
                int end=value.IndexOf("](",StringComparison.Ordinal);Uri uri;
                if(SafeLink(value.Substring(end+2,value.Length-end-3),out uri)) {
                    var link=new Hyperlink(new Run(value.Substring(1,end-1))){NavigateUri=uri,Foreground=linkInk};
                    link.Click+=(s,e)=>{try{Process.Start(new ProcessStartInfo(uri.AbsoluteUri){UseShellExecute=true});}catch(System.ComponentModel.Win32Exception){}};
                    block.Inlines.Add(link);
                }else block.Inlines.Add(new Run(value));
            }
        }
        if(at<source.Length)block.Inlines.Add(new Run(source.Substring(at)));
    }
    static Paragraph Line(string text,Brush linkInk,Brush codeBg) {
        var paragraph=new Paragraph{Margin=new Thickness(0,0,0,7),LineHeight=22.5};
        try{Inlines(paragraph,text,linkInk,codeBg);}
        catch(RegexMatchTimeoutException){paragraph.Inlines.Clear();paragraph.Inlines.Add(new Run(text));}
        return paragraph;
    }
    public static RichTextBox Render(string text,Brush ink,Brush divider,Brush linkInk=null,Brush selection=null,bool dark=false) {
        var document=new FlowDocument {PagePadding=new Thickness(0)};
        Block ignored=null;int consumed=0;
        AppendBlocks(document,text??"",0,ink,divider,linkInk,dark,ref ignored,ref consumed);
        return CreateView(document,ink,selection);
    }
    internal sealed class StreamView {
        internal readonly RichTextBox View;
        readonly Brush ink,divider,link;
        readonly bool dark;
        string previous="";
        int offset;
        Block stable;
        internal StreamView(Brush ink,Brush divider,Brush link,Brush selection,bool dark) {
            this.ink=ink;this.divider=divider;this.link=link;this.dark=dark;
            View=CreateView(new FlowDocument {PagePadding=new Thickness(0)},ink,selection);
        }
        internal void Update(string value) {
            value=value??"";
            if(!value.StartsWith(previous,StringComparison.Ordinal)){offset=0;stable=null;}
            var blocks=View.Document.Blocks;
            while(blocks.LastBlock!=stable)blocks.Remove(blocks.LastBlock);
            AppendBlocks(View.Document,value,offset,ink,divider,link,dark,ref stable,ref offset);
            previous=value;
        }
    }
    static void AppendBlocks(FlowDocument document,string source,int offset,Brush ink,Brush divider,Brush linkInk,bool dark,ref Block stable,ref int stableOffset) {
        linkInk=linkInk??ink;
        Brush codeBg=UiChrome.Ink(dark?"#202934":"#EDF1EE");
        Brush quoteBg=UiChrome.Ink(dark?"#1A222B":"#F6F8F6");
        Brush tableHeaderBg=UiChrome.Ink(dark?"#1D252F":"#F1F4F1");
        string tail=source.Substring(offset);
        var rows=tail.Replace("\r\n","\n").Split('\n');
        int end=0;
        for(int i=0;i<rows.Length;i++) {
            int first=i;
            string row=rows[i];
            string candidate=row.TrimStart();
            const string fence="\u0060\u0060\u0060";
            if(candidate.StartsWith(fence,StringComparison.Ordinal)) {
                string language=candidate.Substring(fence.Length).Trim();
                var code=new List<string>();
                while(i+1<rows.Length&&!rows[i+1].TrimStart().StartsWith(fence,StringComparison.Ordinal)) {
                    code.Add(rows[++i]);
                }
                if(i+1<rows.Length)i++;
                document.Blocks.Add(Code(String.Join("\n",code),language,dark));
            }
            else if(row.Contains("|")&&i+1<rows.Length&&Regex.IsMatch(rows[i+1],@"^\s*\|?\s*:?-{3,}:?\s*(\|\s*:?-{3,}:?\s*)+\|?\s*$")) {
                var table=new Table {Margin=new Thickness(0,4,0,10),CellSpacing=0};
                var header=row.Trim().Trim('|').Split('|');
                for(int c=0;c<header.Length;c++)table.Columns.Add(new TableColumn());
                var group=new TableRowGroup();table.RowGroups.Add(group);
                AddTableRow(group,header,header.Length,linkInk,codeBg,divider,tableHeaderBg,true);i++;
                while(i+1<rows.Length&&!String.IsNullOrWhiteSpace(rows[i+1])&&rows[i+1].Contains("|"))
                    AddTableRow(group,rows[++i].Trim().Trim('|').Split('|'),header.Length,linkInk,codeBg,divider,null,false);
                document.Blocks.Add(table);
            }
            else if(candidate.Length!=0) {
                string trimmed=candidate;
                var heading=Regex.Match(trimmed,@"^(#{1,4})\s+(.+)");
                if(heading.Success) {
                    var label=Line(heading.Groups[2].Value,linkInk,codeBg);
                    label.FontWeight=FontWeights.SemiBold;
                    label.FontSize=24-2*heading.Groups[1].Length;
                    label.LineHeight=label.FontSize+8;
                    label.Margin=new Thickness(0,10,0,5);
                    document.Blocks.Add(label);
                }else if(Regex.IsMatch(trimmed,@"^(-{3,}|\*{3,}|_{3,})\s*$"))
                    document.Blocks.Add(new BlockUIContainer(new Border{Height=1,Background=divider}){Margin=new Thickness(0,8,0,10)});
                else if(trimmed.StartsWith(">")) {
                    var quote=Line(trimmed.Substring(1).TrimStart(),linkInk,codeBg);
                    quote.BorderBrush=linkInk;quote.BorderThickness=new Thickness(1,0,0,0);
                    quote.Background=quoteBg;quote.Padding=new Thickness(12,6,12,6);quote.Margin=new Thickness(0,4,0,9);
                    document.Blocks.Add(quote);
                }else if(Regex.IsMatch(trimmed,@"^[-+*]\s+")) {
                    var item=Line("•  "+trimmed.Substring(2),linkInk,codeBg);
                    item.Margin=new Thickness(10,0,0,5);
                    document.Blocks.Add(item);
                }else if(Regex.IsMatch(trimmed,@"^\d+\.\s+")) {
                    var item=Line(trimmed,linkInk,codeBg);
                    item.Margin=new Thickness(10,0,0,5);
                    document.Blocks.Add(item);
                }else document.Blocks.Add(Line(row,linkInk,codeBg));
            }
            // Keep the last line and its lookahead mutable (a table delimiter may still arrive).
            if(i<rows.Length-2) {
                for(int n=first;n<=i;n++)end=tail.IndexOf('\n',end)+1;
                stable=document.Blocks.LastBlock;
                stableOffset=offset+end;
            }
        }
        if(document.Blocks.Count==0)document.Blocks.Add(Line("",linkInk,codeBg));
    }
    static RichTextBox CreateView(FlowDocument document,Brush ink,Brush selection) {
        var view=new RichTextBox(document) {
            IsReadOnly=true,IsDocumentEnabled=true,IsUndoEnabled=false,IsInactiveSelectionHighlightEnabled=true,
            Background=Brushes.Transparent,Foreground=ink,BorderThickness=new Thickness(0),Padding=new Thickness(0),
            FontSize=14.5,SelectionBrush=selection??SystemColors.HighlightBrush,SelectionOpacity=0.35,
            HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled,VerticalScrollBarVisibility=ScrollBarVisibility.Disabled,
            FocusVisualStyle=null
        };
        var actions=new ContextMenu();
        actions.Items.Add(new MenuItem{Header="复制所选内容",Command=ApplicationCommands.Copy,CommandTarget=view});
        actions.Items.Add(new MenuItem{Header="全选回复正文",Command=ApplicationCommands.SelectAll,CommandTarget=view});
        view.ContextMenu=actions;
        return view;
    }
    static Section Code(string text,string language,bool dark) {
        var block=new Section {
            Margin=new Thickness(0,6,0,10),Padding=new Thickness(14,10,14,12),
            Background=UiChrome.Ink("#131820"),
            BorderBrush=UiChrome.Ink(dark?"#2A3441":"#222B36"),
            BorderThickness=new Thickness(1)
        };
        int lineCount=String.IsNullOrEmpty(text)?0:text.Split('\n').Length;
        var label=new Paragraph {FontSize=11.5,Foreground=UiChrome.Ink("#8B949E"),Margin=new Thickness(0,0,0,8)};
        label.Inlines.Add(new Run(String.IsNullOrWhiteSpace(language)?"code":language){FontFamily=UiChrome.MonoFont});
        if(lineCount>1) label.Inlines.Add(new Run("  ·  "+lineCount+" 行"){FontFamily=UiChrome.MonoFont,Foreground=UiChrome.Ink("#6E7681")});
        label.Inlines.Add(new Run("    "));
        var copyText=new Run("复制代码");
        var copy=new Hyperlink(copyText){Foreground=UiChrome.Ink("#79C0FF"),Cursor=Cursors.Hand,TextDecorations=null};
        copy.Click+=(s,e)=>{
            try {
                Clipboard.SetText(text);copyText.Text="已复制";
                var reset=new DispatcherTimer {Interval=TimeSpan.FromSeconds(1.5)};
                reset.Tick+=(s2,e2)=>{reset.Stop();copyText.Text="复制代码";};reset.Start();
            }catch(System.Runtime.InteropServices.ExternalException){}
        };
        label.Inlines.Add(copy);
        var bodyRun=new Run(text);
        var body=new Paragraph(bodyRun) {
            FontFamily=UiChrome.MonoFont,
            FontSize=13,LineHeight=19.5,Foreground=UiChrome.Ink("#E6EDF3"),Margin=new Thickness(0)
        };
        if(lineCount>=32) {
            label.Inlines.Add(new Run("    "));
            bool collapsed=false;
            var toggleText=new Run("收起代码");
            var toggle=new Hyperlink(toggleText){Foreground=UiChrome.Ink("#A5D6FF"),Cursor=Cursors.Hand,TextDecorations=null};
            toggle.Click+=(s,e)=>{
                collapsed=!collapsed;
                if(collapsed) {
                    var previewLines=text.Split('\n');
                    string preview=String.Join("\n",previewLines,0,Math.Min(6,previewLines.Length))+"\n… (已折叠 "+(lineCount-6)+" 行，点击展开)";
                    bodyRun.Text=preview;
                    toggleText.Text="展开全部 ("+lineCount+" 行)";
                } else {
                    bodyRun.Text=text;
                    toggleText.Text="收起代码";
                }
            };
            label.Inlines.Add(toggle);
        }
        block.Blocks.Add(label);
        block.Blocks.Add(body);
        return block;
    }
    static void AddTableRow(TableRowGroup group,string[] values,int columns,Brush linkInk,Brush codeBg,Brush rule,Brush rowBg,bool heading) {
        var row=new TableRow();
        if(rowBg!=null)row.Background=rowBg;
        group.Rows.Add(row);
        for(int col=0;col<columns;col++) {
            var paragraph=Line(col<values.Length?values[col].Trim():"",linkInk,codeBg);
            paragraph.Margin=new Thickness(0);
            if(heading)paragraph.FontWeight=FontWeights.SemiBold;
            row.Cells.Add(new TableCell(paragraph) {
                BorderBrush=rule,BorderThickness=new Thickness(0,0,0,1),Padding=new Thickness(10,6,10,6)
            });
        }
    }
}
}
