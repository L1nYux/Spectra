using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace L1nyux {
public sealed partial class MainWindow {
    void AddStorageSettings(StackPanel panel) {
        if(!DiskPersistence)return;
        var link=GhostBtn("存储与缓存管理",()=>Navigate("storage"));
        link.HorizontalAlignment=HorizontalAlignment.Left;link.Margin=new Thickness(0,2,0,10);panel.Children.Add(link);
    }

    static string StorageBytes(long bytes) {
        if(bytes<1024)return bytes+" B";
        if(bytes<1024L*1024)return (bytes/1024d).ToString("0.#")+" KiB";
        if(bytes<1024L*1024*1024)return (bytes/1048576d).ToString("0.#")+" MiB";
        return (bytes/1073741824d).ToString("0.##")+" GiB";
    }

    async void RenderStorage() {
        int version=renderVersion;
        var panel=PanelPage("存储与缓存","查看本地、联网与 Gemini 的用量，清理未引用的附件、已删除会话的数据和旧版运行时。",
            GeminiPage?"gemini":"settings");
        var table=new Grid{Margin=new Thickness(12,4,12,4)};
        table.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(1,GridUnitType.Star)});
        table.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(90)});
        table.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(90)});
        var tableWrapper=new Border{BorderBrush=Ink(DividerHex()),BorderThickness=new Thickness(1),CornerRadius=new CornerRadius(8),Child=table};
        panel.Children.Add(tableWrapper);
        Action<int,int,string,bool> cell=(column,row,value,heading)=>{
            var text=Label(value,heading?12:13,heading?TextSecondaryHex():TextHeadingHex());
            text.Margin=new Thickness(0,7,0,7);if(column>0)text.TextAlignment=TextAlignment.Right;
            if(heading)text.FontWeight=FontWeights.SemiBold;
            Grid.SetColumn(text,column);Add(table,text,row);
        };
        var controls=new WrapPanel{Margin=new Thickness(0,12,0,0)};panel.Children.Add(controls);
        var status=Label("正在计算磁盘占用…",12,TextSecondaryHex());status.Margin=new Thickness(0,8,0,0);panel.Children.Add(status);
        StorageReport shown=null;
        var refresh=GhostBtn("刷新",()=>Render());refresh.Margin=new Thickness(8,0,0,0);
        var clean=Btn("清理可回收文件",async()=>{
            if(shown==null||shown.Reclaimable==0||operation!=null)return;
            if(compactingContext||workspaces.Values.Any(workspace=>workspace.Chats.Any(chat=>runs.Find(workspace.Mode,chat.Id)!=null))||unsavedRunResults.Count>0) {
                status.Text="请在所有对话生成结束并保存后清理。";return;
            }
            if(dirty&&!TrySave())return;
            string question="永久删除当前可回收文件？预计释放 "+StorageBytes(shown.Reclaimable)+"。";
            if(MessageBox.Show(this,question,"清理存储与缓存",MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No)!=MessageBoxResult.Yes)return;
            using(var cancel=new CancellationTokenSource()) {
                operation=cancel;controls.IsEnabled=false;status.Text="正在清理…";
                try {
                    var result=await Task.Run(()=>Store.ManageStorage(true,cancel.Token));
                    storageResult="已释放 "+StorageBytes(result.Removed)+"。"+(result.Skipped==0?"":" 已跳过 "+result.Skipped+" 个不可移除的文件。");
                } catch(OperationCanceledException) {storageResult="清理已停止。";}
                catch(Exception error){storageResult="无法清理存储。"+error.Message;}
                finally{operation=null;}
            }
            if(!closing)Render();
        },true);
        clean.IsEnabled=false;controls.IsEnabled=false;controls.Children.Add(clean);controls.Children.Add(refresh);
        if(!DiskPersistence){status.Text="当前会话使用测试存储。";return;}
        try {
            shown=await Task.Run(()=>Store.ManageStorage(false,CancellationToken.None));
            if(closing||version!=renderVersion)return;
            Row(table);cell(0,0,"数据",true);cell(1,0,"磁盘占用",true);cell(2,0,"可清理",true);
            foreach(var item in shown.Rows) {
                int index=table.RowDefinitions.Count;Row(table);
                cell(0,index,item.Name,false);cell(1,index,StorageBytes(item.Total),false);cell(2,index,StorageBytes(item.Reclaimable),false);
            }
            clean.IsEnabled=shown.Reclaimable>0;
            status.Text=storageResult??(shown.Reclaimable==0?"当前没有可清理的文件。":"共可释放 "+StorageBytes(shown.Reclaimable)+"。仍被对话或恢复备份引用的文件将保留。");
            storageResult=null;
        } catch(Exception error){status.Text="无法统计磁盘占用。"+error.Message;}
        finally{controls.IsEnabled=true;}
    }
    string storageResult;
}
}
