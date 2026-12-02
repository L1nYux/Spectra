using System;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
namespace L1nyux {
public sealed partial class MainWindow {
    void BuildMcpSettings(StackPanel panel) {
        var section=new StackPanel();
        var head=new DockPanel{Margin=new Thickness(0,0,0,12)};
        var countPill=new Border {
            Background=Ink(AccentTintHex()),BorderBrush=Ink(AccentBorderHex()),BorderThickness=new Thickness(1),
            CornerRadius=new CornerRadius(10),Padding=new Thickness(9,2,9,2),VerticalAlignment=VerticalAlignment.Center,
            Child=Label(w.McpServers.Count+" 项",12,AccentTextHex())
        };
        DockPanel.SetDock(countPill,Dock.Right);head.Children.Add(countPill);
        var titleStack=new StackPanel();
        var h=Label("MCP 工具服务",16,TextHeadingHex());h.FontWeight=FontWeights.SemiBold;titleStack.Children.Add(h);
        Gap(titleStack,2);
        titleStack.Children.Add(Label(Local?"本地模式仅连接 stdio 和 127.0.0.1 服务。":"通过 stdio 或 HTTPS 连接工具服务。每个模式独立保存。",12.5,TextSecondaryHex()));
        head.Children.Add(titleStack);
        section.Children.Add(head);

        var target=w;
        for(int i=0;i<target.McpServers.Count;i++) {
            var item=target.McpServers[i];
            if(i>0) section.Children.Add(new Border{Height=1,Background=Ink(DividerHex()),Margin=new Thickness(0,10,0,10)});
            var row=new DockPanel();
            var right=new StackPanel{Orientation=Orientation.Horizontal,VerticalAlignment=VerticalAlignment.Center};
            var testBtn=ChipBtn("测试连接",async()=>{try{using(var cts=new CancellationTokenSource(TimeSpan.FromSeconds(20)))using(var client=new McpClient(item,target.Mode)){await client.InitializeAsync(cts.Token);Notice("连接成功，发现 "+client.ListTools().Count()+" 个可用工具。");}}catch(Exception error){Notice(error.Message);}});
            testBtn.Margin=new Thickness(8,0,8,0);
            var editor=new Expander {Header="编辑",Margin=new Thickness(0,4,0,0)};
            editor.Expanded+=(s,e)=>{if(editor.Content==null)editor.Content=McpForm(target,item);};
            var removeBtn=ChipBtn("移除",()=>{int index=target.McpServers.IndexOf(item);target.McpServers.RemoveAt(index);dirty=true;if(!TrySave())target.McpServers.Insert(index,item);McpClientPool.Reconcile(target.Mode,target.McpServers);Render();});
            right.Children.Add(testBtn);right.Children.Add(removeBtn);
            DockPanel.SetDock(right,Dock.Right);row.Children.Add(right);

            var left=new StackPanel{Orientation=Orientation.Horizontal,VerticalAlignment=VerticalAlignment.Center};
            var enabled=new CheckBox {Content=new TextBlock{Text=item.Name},IsChecked=item.Enabled,VerticalAlignment=VerticalAlignment.Center};
            enabled.Click+=(s,e)=>{item.Enabled=enabled.IsChecked==true;dirty=true;if(!TrySave()){item.Enabled=!item.Enabled;enabled.IsChecked=item.Enabled;}McpClientPool.Reconcile(target.Mode,target.McpServers);};
            left.Children.Add(enabled);
            left.Children.Add(new Border {
                Background=Ink(T("#F3F5F2","#24282C")),BorderBrush=Ink(T("#D7DED8","#363C42")),BorderThickness=new Thickness(1),
                CornerRadius=new CornerRadius(5),Padding=new Thickness(6,1,6,1),Margin=new Thickness(8,0,0,0),VerticalAlignment=VerticalAlignment.Center,
                Child=Label(item.Transport,11,TextSecondaryHex())
            });
            row.Children.Add(left);
            section.Children.Add(row);section.Children.Add(editor);
        }

        section.Children.Add(new Expander {Header=Label("添加 MCP 服务",14,TextHeadingHex()),Content=McpForm(target,null),Margin=new Thickness(0,12,0,0)});
        panel.Children.Add(Card(section));
    }

    StackPanel McpForm(Workspace target,McpServerConfig item) {
        var form=new StackPanel();
        var name=new TextBox {Text=item==null?"":item.Name};Field(form,"服务名称",name);
        var transport=new ComboBox {ItemsSource=new[]{"stdio","http"},SelectedItem=item==null?"stdio":item.Transport};Field(form,"传输方式",transport);
        var address=new TextBox {FontFamily=MonoFont,Text=item==null?"":item.Transport=="http"?item.Url:item.Command};Field(form,"可执行文件 / HTTP 地址",address);
        var argsGroup=new StackPanel();
        var args=new TextBox {Text=Store.Json().Serialize(item==null?new string[0]:item.Args),FontFamily=MonoFont};Field(argsGroup,"命令参数（JSON 数组）",args);
        form.Children.Add(argsGroup);
        var auth=new StackPanel();
        var headers=new PasswordBox();Field(auth,"认证请求头（JSON 对象，如 {\"Authorization\":\"Bearer …\"}）",headers);
        var clear=new CheckBox {Content="清除已保存的请求头",Visibility=item!=null&&!String.IsNullOrEmpty(item.ProtectedHeaders)?Visibility.Visible:Visibility.Collapsed};
        auth.Children.Add(clear);form.Children.Add(auth);
        if(clear.Visibility==Visibility.Visible)headers.ToolTip="留空沿用当前地址的凭据，更换地址须重新填写。";
        Action show=()=>{
            bool isHttp=Equals(transport.SelectedItem,"http");
            auth.Visibility=isHttp?Visibility.Visible:Visibility.Collapsed;
            argsGroup.Visibility=isHttp?Visibility.Collapsed:Visibility.Visible;
        };
        transport.SelectionChanged+=(s,e)=>show();show();
        var write=new CheckBox {Content="允许发现写工具（执行仍需审批）",IsChecked=item!=null&&item.AllowWrite,Margin=new Thickness(0,4,0,12)};form.Children.Add(write);
        form.Children.Add(Btn(item==null?"添加服务":"保存修改",()=>{
            try {
                bool http=Equals(transport.SelectedItem,"http");
                var config=new McpServerConfig {Name=name.Text.Trim(),Transport=http?"http":"stdio",
                    Url=http?address.Text.Trim():null,Command=http?null:address.Text.Trim(),
                    Args=http?new string[0]:Store.Json().Deserialize<string[]>(args.Text),AllowWrite=write.IsChecked==true};
                if(item!=null){config.Id=item.Id;config.Enabled=item.Enabled;}
                if(http&&headers.Password.Length>0) {
                    McpClient.ParseHeaders(headers.Password);config.ProtectedHeaders=Store.Encrypt(headers.Password);
                } else if(http&&item!=null&&item.Url==config.Url&&clear.IsChecked!=true)config.ProtectedHeaders=item.ProtectedHeaders;
                McpClient.Validate(config,target.Mode);
                if(target.McpServers.Any(c=>c!=item&&String.Equals(c.Name,config.Name,StringComparison.OrdinalIgnoreCase)))throw new ArgumentException("服务名称已存在。");
                int index=item==null?target.McpServers.Count:target.McpServers.IndexOf(item);
                if(item==null)target.McpServers.Add(config);else target.McpServers[index]=config;
                dirty=true;
                if(!TrySave()){if(item==null)target.McpServers.Remove(config);else target.McpServers[index]=item;return;}
                McpClientPool.Reconcile(target.Mode,target.McpServers);Render();
            }catch(Exception e){Notice(e.Message);}
        },true));
        return form;
    }
}
}
