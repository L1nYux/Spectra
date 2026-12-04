using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;

namespace L1nyux {
public sealed partial class MainWindow {
    sealed class JailbreakControl {
        public Action Sync;
        public Func<bool> IsOn;
        public Func<string> Selection;
    }

    StackPanel PanelPage(string title,string intro,string backTo="chat",UIElement headerAction=null) {
        var panel=new StackPanel {Margin=new Thickness(24,16,24,24),MaxWidth=840};
        body.Children.Add(new ScrollViewer {Content=panel,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled});
        var back=GhostBtn(backTo=="gemini"?"← 返回 Gemini":backTo=="extensions"?"← 返回扩展列表":backTo=="settings"?"← 返回设置":"← 返回对话",()=>Navigate(backTo));
        back.HorizontalAlignment=HorizontalAlignment.Left;back.Margin=new Thickness(-8,0,0,6);
        panel.Children.Add(back);

        var top=new DockPanel {Margin=new Thickness(0,0,0,14)};
        if(headerAction!=null) {
            var fe=headerAction as FrameworkElement;
            if(fe!=null) fe.VerticalAlignment=VerticalAlignment.Center;
            DockPanel.SetDock(headerAction,Dock.Right);
            top.Children.Add(headerAction);
        }
        var titleBlock=new StackPanel();
        var h=Label(title,23,TextHeadingHex());h.FontWeight=FontWeights.SemiBold;titleBlock.Children.Add(h);
        Gap(titleBlock,3);
        titleBlock.Children.Add(Label(intro,13,TextSecondaryHex()));
        top.Children.Add(titleBlock);
        panel.Children.Add(top);
        return panel;
    }

    void Field(StackPanel p,string caption,FrameworkElement field,int bottomGap=10) {
        var text=Label(caption,13,T("#243029","#C8D3DE"));text.FontWeight=FontWeights.SemiBold;p.Children.Add(text);
        Gap(p,5);p.Children.Add(field);Named(field,caption);Gap(p,bottomGap);
    }

    TextBlock CardHeading(StackPanel cardStack,string title,string subtitle=null) {
        var h=Label(title,15.5,TextHeadingHex());h.FontWeight=FontWeights.SemiBold;cardStack.Children.Add(h);
        if(!String.IsNullOrEmpty(subtitle)) {
            Gap(cardStack,2);
            cardStack.Children.Add(Label(subtitle,12.5,TextSecondaryHex()));
        }
        Gap(cardStack,10);
        return h;
    }

    JailbreakControl BuildJailbreakCard(StackPanel panel,Func<string> getModelName,Func<bool> editingSavedModel,TextBlock feedback) {
        var cardStack=new StackPanel();
        var headDock=new DockPanel{Margin=new Thickness(0,0,0,10)};
        var choices=new ComboBox {
            DisplayMemberPath="SelectionLabel",SelectedValuePath="SelectionKey",MaxDropDownHeight=280
        };
        Func<string> selection=()=>{
            var selected=choices.SelectedItem as JailbreakAgent;
            return selected==null?null:selected.SelectionKey;
        };
        var previewBtn=ChipBtn("预览当前指令",()=>{
            string preview=ContextManager.LoadModelProfile(getModelName(),selection());
            if(String.IsNullOrWhiteSpace(preview)){Notice("无法读取所选型号的 AGENT.md，请检查文件或重新选择。");return;}
            int count=Engine.Tokens(preview),limit=Math.Max(1,w.Profile.Limit);
            var win=new Window{Owner=this,Title="模型系统指令",Width=700,Height=520,MinWidth=460,MinHeight=320,WindowStartupLocation=WindowStartupLocation.CenterOwner};
            UiChrome.ApplyWindowTheme(win,darkMode,AccentHex());
            var layout=new DockPanel{Margin=new Thickness(18)};
            var topBar=new DockPanel{Margin=new Thickness(0,0,0,12)};
            var copyBtn=ChipBtn("复制指令",()=>{
                try{Clipboard.SetText(preview);Notice("已复制模型系统指令。");}
                catch(Exception){}
            });
            copyBtn.Margin=new Thickness(10,0,0,0);DockPanel.SetDock(copyBtn,Dock.Right);topBar.Children.Add(copyBtn);
            topBar.Children.Add(Banner(String.Format("约 {0:N0} tokens · 占当前上下文上限 {1:P0}",count,(double)count/limit),count>limit*.35?"warn":"info"));
            DockPanel.SetDock(topBar,Dock.Top);layout.Children.Add(topBar);
            var bodyBox=new Border {
                Background=Ink(T("#FFFFFF","#15181B")),BorderBrush=Ink(T("#E2E6E1","#2C3034")),
                BorderThickness=new Thickness(1),CornerRadius=new CornerRadius(8),Padding=new Thickness(12,10,12,10),
                Child=new TextBox{Style=StyleRes("MessageTextBox"),Text=preview,FontFamily=MonoFont,FontSize=12.5,VerticalScrollBarVisibility=ScrollBarVisibility.Auto}
            };
            layout.Children.Add(bodyBox);win.Content=layout;win.Show();
        });
        previewBtn.VerticalAlignment=VerticalAlignment.Top;
        DockPanel.SetDock(previewBtn,Dock.Right);
        headDock.Children.Add(previewBtn);
        var headLeft=new StackPanel();
        var headTitle=Label("模型系统指令",15.5,TextHeadingHex());headTitle.FontWeight=FontWeights.SemiBold;headLeft.Children.Add(headTitle);
        Gap(headLeft,2);
        headLeft.Children.Add(Label("请为当前模型系列选择越狱型号。启用后会使用所选型号的 AGENT.md。",12.5,TextSecondaryHex()));
        headDock.Children.Add(headLeft);
        cardStack.Children.Add(headDock);

        var row=new DockPanel();
        var toggle=new CheckBox {
            Style=StyleRes("SwitchCheckBox"),
            IsEnabled=false,
            IsChecked=false,
            VerticalAlignment=VerticalAlignment.Center,
            Margin=new Thickness(14,0,0,0)
        };
        Named(toggle,"越狱");
        DockPanel.SetDock(toggle,Dock.Right);
        row.Children.Add(toggle);

        var left=new StackPanel {VerticalAlignment=VerticalAlignment.Center};
        var title=Label("启用模型越狱（AGENT.md）",14,TextHeadingHex());
        title.FontWeight=FontWeights.SemiBold;
        left.Children.Add(title);
        var statusLine=Label("",12,TextMutedHex());
        statusLine.Margin=new Thickness(0,3,0,0);
        left.Children.Add(statusLine);
        row.Children.Add(left);

        Field(cardStack,"越狱型号",choices,4);
        cardStack.Children.Add(Banner("错误选择可能导致越狱效果不佳","warn"));
        Gap(cardStack,10);
        cardStack.Children.Add(row);
        panel.Children.Add(Card(cardStack));

        bool syncing=false,firstSync=true;
        Action updateStatus=()=>{
            bool selected=selection()!=null;
            toggle.IsEnabled=selected;
            if(!selected)toggle.IsChecked=false;
            previewBtn.IsEnabled=selected;
            statusLine.Foreground=Ink(toggle.IsChecked==true?SuccessHex():TextSecondaryHex());
            statusLine.Text=selected
                ? (toggle.IsChecked==true?"已开启，发送时使用所选型号的指令。":"已选择型号，可开启越狱。")
                : String.IsNullOrWhiteSpace(getModelName())?"请先选择或填写模型名称。"
                : choices.HasItems?"请从下拉框选择型号。":"当前模型系列暂无可选型号。";
        };

        Action sync=()=>{
            string key=firstSync?w.Profile.JailbreakProfile:selection();
            bool on=firstSync?w.Profile.Jailbreak:toggle.IsChecked==true;
            firstSync=false;
            syncing=true;
            try {
                var options=ContextManager.ModelProfiles(getModelName());
                choices.ItemsSource=options;
                choices.IsEnabled=choices.HasItems;
                choices.SelectedItem=options.FirstOrDefault(option=>String.Equals(option.SelectionKey,key,StringComparison.OrdinalIgnoreCase));
                toggle.IsChecked=selection()!=null && on;
                updateStatus();
            } finally {syncing=false;}
        };

        Action saveChoice=()=>{
            if(syncing)return;
            updateStatus();
            if(!ModelReady || !editingSavedModel())return;
            var profile=w.Profile;
            bool previousEnabled=profile.Jailbreak;
            string previousSelection=profile.JailbreakProfile;
            profile.Jailbreak=toggle.IsChecked==true;
            profile.JailbreakProfile=selection();
            dirty=true;
            if(!TrySave()) {
                profile.Jailbreak=previousEnabled;
                profile.JailbreakProfile=previousSelection;
                syncing=true;
                try {
                    choices.SelectedItem=choices.Items.OfType<JailbreakAgent>()
                        .FirstOrDefault(option=>String.Equals(option.SelectionKey,previousSelection,StringComparison.OrdinalIgnoreCase));
                    toggle.IsChecked=previousEnabled;
                    updateStatus();
                } finally {syncing=false;}
                feedback.Foreground=Ink(ErrorHex());
                feedback.Text="无法保存越狱设置。";
                return;
            }
            feedback.Foreground=Ink(SuccessHex());
            feedback.Text="已保存越狱设置。";
        };
        choices.SelectionChanged+=(s,e)=>saveChoice();
        toggle.Click+=(s,e)=>saveChoice();

        return new JailbreakControl {Sync=sync,IsOn=()=>toggle.IsEnabled && toggle.IsChecked==true,Selection=selection};
    }

    void RenderSettings() {
        JailbreakAgents.ClearCache();
        if(Local) {RenderLocalSettings();return;}
        var preset=w.ActivePreset();
        var panel=PanelPage("API 模型","配置 OpenAI Chat Completions 或 Anthropic Messages 接口。");
        var presetBar=new Border {
            Background=Ink(T("#FFFFFF","#1A1D20")),BorderBrush=Ink(T("#E2E6E1","#2C3034")),
            BorderThickness=new Thickness(1),CornerRadius=new CornerRadius(10),
            Padding=new Thickness(10,8,10,8),Margin=new Thickness(0,0,0,12)
        };
        var presetRow=new DockPanel();
        var presetActions=new StackPanel {Orientation=Orientation.Horizontal,VerticalAlignment=VerticalAlignment.Center};
        DockPanel.SetDock(presetActions,Dock.Right);presetRow.Children.Add(presetActions);
        var presets=new ComboBox {ItemsSource=w.Presets,DisplayMemberPath="Name",SelectedValuePath="Id",SelectedValue=w.ActivePresetId,MinWidth=160,Margin=new Thickness(0,0,10,0)};
        Named(presets,"API 预设");presetRow.Children.Add(presets);
        presetBar.Child=presetRow;
        panel.Children.Add(presetBar);
        var targetWorkspace=w;
        string targetPresetId=w.ActivePresetId;
        var previous=w.Profile;
        var form=new StackPanel();
        CardHeading(form,"连接参数","API Key 使用当前 Windows 账户 DPAPI 加密保存，并绑定到保存时的基础地址。");
        int protocolPosition=form.Children.Count;

        var presetName=new TextBox {Text=preset==null?"默认预设":preset.Name};
        Field(form,"预设名称",presetName);

        var endpoint=new TextBox {Text=previous.Endpoint,FontFamily=MonoFont};
        Field(form,"API 基础地址",endpoint,8);
        var endpointWarn=Label("基础地址已变更，保存后需重新输入 API Key 或自定义请求头。",12,WarnHex());
        endpointWarn.Margin=new Thickness(0,0,0,12);
        endpointWarn.Visibility=Visibility.Collapsed;
        form.Children.Add(endpointWarn);

        var model=new TextBox {Text=previous.Model,FontFamily=MonoFont};
        Field(form,"模型名称",model);

        var key=new PasswordBox();
        var clear=new CheckBox {Content="移除已保存的 Key",Margin=new Thickness(0,0,0,10)};
        Field(form,String.IsNullOrEmpty(previous.ProtectedKey)?"API Key":"API Key（已保存，留空可沿用）",key,10);
        if(!String.IsNullOrEmpty(previous.ProtectedKey))form.Children.Add(clear);

        var numGrid=new Grid{Margin=new Thickness(0,2,0,4)};
        numGrid.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(1,GridUnitType.Star)});
        numGrid.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(12)});
        numGrid.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(1,GridUnitType.Star)});
        numGrid.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(12)});
        numGrid.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(1,GridUnitType.Star)});
        var contextLimit=new TextBox {Text=previous.Limit.ToString(CultureInfo.InvariantCulture),FontFamily=MonoFont};
        var maxTokens=new TextBox {Text=previous.MaxTokens.ToString(CultureInfo.InvariantCulture),FontFamily=MonoFont};
        var temperature=new TextBox {Text=previous.Temperature.ToString(CultureInfo.InvariantCulture),FontFamily=MonoFont};
        var col0=new StackPanel();Field(col0,"上下文容量（tokens）",contextLimit,6);Grid.SetColumn(col0,0);numGrid.Children.Add(col0);
        var col1=new StackPanel();Field(col1,"API 最大输出（tokens）",maxTokens,6);Grid.SetColumn(col1,2);numGrid.Children.Add(col1);
        var col2=new StackPanel();Field(col2,"API Temperature（0–2）",temperature,6);Grid.SetColumn(col2,4);numGrid.Children.Add(col2);
        form.Children.Add(numGrid);

        var optRow=new WrapPanel{Margin=new Thickness(0,4,0,2)};
        var streamOptions=new CheckBox {Content=new TextBlock{Text="发送 stream_options（包含用量统计）"},IsChecked=previous.SendStreamOptions,Margin=new Thickness(0,0,20,4)};
        Named(streamOptions,"发送 stream_options");optRow.Children.Add(streamOptions);
        var proxy=new CheckBox {Content="使用系统代理",IsChecked=previous.UseSystemProxy,Margin=new Thickness(0,0,0,4)};
        Named(proxy,"使用系统代理");optRow.Children.Add(proxy);
        form.Children.Add(optRow);
        var providerOptions=BuildProviderOptions(form,protocolPosition,preset,endpoint,model,key,clear,proxy,streamOptions);

        endpoint.TextChanged+=(s,e)=>{
            bool hasCreds=!String.IsNullOrEmpty(previous.ProtectedKey)||(preset!=null&&!String.IsNullOrEmpty(preset.ProtectedHeaders));
            bool changed=hasCreds &&
                !String.Equals(endpoint.Text.Trim().TrimEnd('/'),previous.Endpoint,StringComparison.Ordinal);
            endpointWarn.Visibility=changed?Visibility.Visible:Visibility.Collapsed;
        };

        panel.Children.Add(Card(form));

        var feedback=Label("",13,ErrorHex());
        var jb=BuildJailbreakCard(panel,()=>model.Text.Trim(),
            ()=>String.Equals(model.Text.Trim(),w.Profile.Model,StringComparison.OrdinalIgnoreCase),feedback);
        jb.Sync();
        model.TextChanged+=(s,e)=>jb.Sync();


        Func<Profile> read=()=>{
            var current=w.Profile;
            string address=endpoint.Text.Trim().TrimEnd('/');
            Engine.OnlineAddress(address,"");
            string id=model.Text.Trim();
            if(id=="" || id.Length>256 || id.Any(Char.IsControl))throw new ArgumentException("请填写有效的模型名称。");
            string name=presetName.Text.Trim();
            if(name.Length==0 || name.Length>80 || name.Any(Char.IsControl))throw new ArgumentException("预设名称须为 1–80 个字符，不能包含控制字符。");
            int capacity,budget;double temp;
            if(!Int32.TryParse(contextLimit.Text,out capacity) || capacity<=0)throw new ArgumentException("上下文容量必须为正整数。");
            if(!Int32.TryParse(maxTokens.Text,out budget) || budget<=0)throw new ArgumentException("最大输出必须为正整数。");
            if(!Double.TryParse(temperature.Text,NumberStyles.Float,CultureInfo.InvariantCulture,out temp) || Double.IsNaN(temp) || Double.IsInfinity(temp) || temp<0 || temp>2)
                throw new ArgumentException("Temperature 必须介于 0 和 2。");
            var settings=providerOptions();
            if(settings.Protocol=="anthropic"&&!settings.OmitTemperature&&String.IsNullOrEmpty(settings.AnthropicThinking)&&temp>1)
                throw new ArgumentException("Anthropic Temperature 必须介于 0 和 1。");
            if(settings.Protocol=="anthropic"&&settings.AnthropicThinking=="enabled"&&settings.ThinkingBudget>=budget)
                throw new ArgumentException("Thinking 预算必须小于最大输出。");
            string secret=clear.IsChecked==true ? "" : key.Password!="" ? Store.Encrypt(key.Password) : address==current.Endpoint ? current.ProtectedKey : "";
            var next=new Profile {Endpoint=address,Model=id,Limit=capacity,MaxTokens=budget,Temperature=temp,ProtectedKey=secret,Jailbreak=jb.IsOn(),JailbreakProfile=jb.Selection(),
                SendStreamOptions=streamOptions.IsChecked==true,UseSystemProxy=proxy.IsChecked==true};
            w.Profile=next;w.SyncPresets();
            var active=w.ActivePreset();
            if(active!=null) {
                active.Name=name;active.Protocol=settings.Protocol;active.UseMaxCompletionTokens=settings.UseMaxCompletionTokens;
                active.OmitTemperature=settings.OmitTemperature;active.ReasoningEffort=settings.ReasoningEffort;
                active.AnthropicThinking=settings.AnthropicThinking;active.ThinkingBudget=settings.ThinkingBudget;
                active.CachePrompt=settings.CachePrompt;active.ProtectedHeaders=settings.ProtectedHeaders;
                active.Capabilities=settings.Capabilities;
            }
            return next;
        };

        Action<Action> changePreset=change=>{
            var oldProfile=Store.Json().Serialize(w.Profile);var oldPresets=Store.Json().Serialize(w.Presets);string oldId=w.ActivePresetId;
            try {
                // Save a completed form before navigating; an untouched empty preset may be left empty.
                if(!String.IsNullOrWhiteSpace(model.Text) || !String.IsNullOrEmpty(key.Password))w.Profile=read();
                w.SyncPresets();change();dirty=true;
                if(!TrySave())throw new IOException("API 预设未能保存。");
                Render();
            } catch(Exception error) {
                w.Profile=Store.Json().Deserialize<Profile>(oldProfile);w.Presets=Store.Json().Deserialize<System.Collections.Generic.List<ProviderPreset>>(oldPresets);w.ActivePresetId=oldId;
                presets.SelectedValue=oldId;feedback.Foreground=Ink(ErrorHex());feedback.Text=error.Message;
            }
        };
        presets.SelectionChanged+=(s,e)=>{
            var selectedPreset=presets.SelectedItem as ProviderPreset;
            string selected=selectedPreset==null?null:selectedPreset.Id;
            if(selected!=null && selected!=w.ActivePresetId)changePreset(()=>w.SelectPreset(selected));
        };
        var newBtn=GhostBtn("新建",()=>changePreset(()=>{
            var created=new ProviderPreset();w.Presets.Add(created);w.SelectPreset(created.Id);
        }));
        newBtn.Margin=new Thickness(0,0,4,0);
        presetActions.Children.Add(newBtn);
        var copyBtn=GhostBtn("复制",()=>changePreset(()=>{
            var copy=Store.Json().Deserialize<ProviderPreset>(Store.Json().Serialize(w.ActivePreset()));
            copy.Id=Guid.NewGuid().ToString("N");copy.Name=copy.Name+" 副本";w.Presets.Add(copy);w.SelectPreset(copy.Id);
        }));
        copyBtn.Margin=new Thickness(0,0,4,0);
        presetActions.Children.Add(copyBtn);
        var delete=GhostBtn("删除",()=>changePreset(()=>{
            string removed=w.ActivePresetId;string next=w.Presets.First(p=>p.Id!=removed).Id;
            w.SelectPreset(next);w.Presets.RemoveAll(p=>p.Id==removed);
        }));
        delete.IsEnabled=w.Presets.Count>1;delete.ToolTip=delete.IsEnabled?"删除当前预设":"至少保留一个 API 预设";presetActions.Children.Add(delete);

        key.LostKeyboardFocus+=(s,e)=>{
            if(w!=targetWorkspace || page!="settings" || w.ActivePresetId!=targetPresetId || !key.IsDescendantOf(body) || String.IsNullOrEmpty(key.Password) || clear.IsChecked==true)return;
            var current=w.Profile;
            var oldPresets=Store.Json().Serialize(w.Presets);
            string oldActiveId=w.ActivePresetId;
            try {
                w.Profile=read();dirty=true;
                if(!TrySave()) {
                    w.Profile=current;
                    w.Presets=Store.Json().Deserialize<System.Collections.Generic.List<ProviderPreset>>(oldPresets);
                    w.ActivePresetId=oldActiveId;w.SyncPresets();
                    return;
                }
                key.Password="";
                feedback.Foreground=Ink(SuccessHex());
                feedback.Text="模型和 API Key 已保存，下次打开会自动恢复。";
            } catch(ArgumentException) {
                w.Profile=current;
                w.Presets=Store.Json().Deserialize<System.Collections.Generic.List<ProviderPreset>>(oldPresets);
                w.ActivePresetId=oldActiveId;w.SyncPresets();
            }
            catch(Exception error) {
                w.Profile=current;
                w.Presets=Store.Json().Deserialize<System.Collections.Generic.List<ProviderPreset>>(oldPresets);
                w.ActivePresetId=oldActiveId;w.SyncPresets();
                feedback.Foreground=Ink(ErrorHex());feedback.Text=error.Message;
            }
        };
        AddStorageSettings(panel);BuildAppearanceCard(panel);BuildInputSettings(panel);
        SaveSettingsButton(panel,read,feedback);
    }

    void RenderLocalSettings() {
        var panel=PanelPage("本地模型","选择电脑上的 GGUF 权重，由 Harness 内置 llama.cpp 引擎离线运行。");
        var p=w.Profile;
        p.NormalizeLocalDefaults();
        var path=new TextBox {Text=p.ModelPath??"",FontFamily=MonoFont};
        string scanDirectory=p.ModelDirectory;
        var limit=new TextBox {Text=p.Limit.ToString(),Width=170,HorizontalAlignment=HorizontalAlignment.Left,FontFamily=MonoFont};
        Named(limit,"上下文上限");
        var feedback=Label("",13,ErrorHex());

        // Card 1: Model catalog
        var catStack=new StackPanel();
        var catHead=new DockPanel {Margin=new Thickness(0,0,0,12)};
        var scan=Btn("选择扫描目录…",()=>{
            string directory=ChooseFolder(scanDirectory,"选择 GGUF 模型目录");
            if(directory==null)return;
            if(!LocalRuntime.IsLocalPath(directory)){feedback.Foreground=Ink(ErrorHex());feedback.Text="请使用本机磁盘上的目录。";return;}
            scanDirectory=directory;
            w.Profile.ModelDirectory=directory;dirty=true;TrySave();
            // refresh invoked below
        });
        DockPanel.SetDock(scan,Dock.Right);catHead.Children.Add(scan);
        var catTitle=new StackPanel();
        var ch=Label("已发现的本地模型",16,TextHeadingHex());ch.FontWeight=FontWeights.SemiBold;catTitle.Children.Add(ch);
        Gap(catTitle,2);
        var files=Label("",12.5,TextSecondaryHex());catTitle.Children.Add(files);
        catTitle.Children.Add(Label(ModelCapabilities.Description(Space.Local,null),12,TextSecondaryHex()));
        catHead.Children.Add(catTitle);
        catStack.Children.Add(catHead);

        var tpl=new DataTemplate();
        var rowFactory=new FrameworkElementFactory(typeof(StackPanel));
        var nameFactory=new FrameworkElementFactory(typeof(TextBlock));
        nameFactory.SetBinding(TextBlock.TextProperty,new Binding("Display"));
        nameFactory.SetValue(TextBlock.FontSizeProperty,13.5);
        nameFactory.SetValue(TextBlock.ForegroundProperty,Ink(TextHeadingHex()));
        var pathFactory=new FrameworkElementFactory(typeof(TextBlock));
        pathFactory.SetBinding(TextBlock.TextProperty,new Binding("Path"));
        pathFactory.SetValue(TextBlock.FontSizeProperty,11.5);
        pathFactory.SetValue(TextBlock.FontFamilyProperty,MonoFont);
        pathFactory.SetValue(TextBlock.ForegroundProperty,Ink(TextSecondaryHex()));
        pathFactory.SetValue(TextBlock.TextTrimmingProperty,TextTrimming.CharacterEllipsis);
        pathFactory.SetValue(FrameworkElement.MarginProperty,new Thickness(0,2,0,0));
        rowFactory.AppendChild(nameFactory);
        rowFactory.AppendChild(pathFactory);
        tpl.VisualTree=rowFactory;

        var catalog=new ListBox {MinHeight=76,MaxHeight=152,ItemTemplate=tpl,HorizontalContentAlignment=HorizontalAlignment.Stretch};
        Named(catalog,"已发现的本地模型");
        catStack.Children.Add(catalog);
        panel.Children.Add(Card(catStack));

        Action refresh=()=>{
            var models=ModelCatalog.Scan(w.Profile,scanDirectory);
            catalog.ItemsSource=models;
            catalog.SelectedItem=models.FirstOrDefault(x=>String.Equals(x.Path,path.Text,StringComparison.OrdinalIgnoreCase));
            files.Text=models.Count==0?"未发现有效 GGUF 文件。可增加扫描目录，或下方浏览单个文件。":models.Count+" 个可用模型 · 点击条目即自动保存";
        };
        scan.Click+=(s,e)=>{if(LocalRuntime.IsLocalPath(scanDirectory))refresh();};
        refresh();

        // Card 2: File path & context limit
        var cfgStack=new StackPanel();
        CardHeading(cfgStack,"权重文件与上下文","手动选取的 GGUF 路径与每次推理允许的上下文窗口上限。");

        var row=new DockPanel();
        var browse=Btn("浏览…",()=>{});
        browse.Margin=new Thickness(8,0,0,0);
        DockPanel.SetDock(browse,Dock.Right);row.Children.Add(browse);row.Children.Add(path);
        Field(cfgStack,"GGUF 模型文件",row);Named(path,"GGUF 模型文件路径");

        var limitRow=new WrapPanel {VerticalAlignment=VerticalAlignment.Center};
        limitRow.Children.Add(limit);
        foreach(var preset in new[]{4096,8192,16384,32768,65536,131072,262144}) {
            int val=preset;
            var pBtn=ChipBtn((val/1024)+"k",()=>{limit.Text=val.ToString();});
            pBtn.Margin=new Thickness(8,0,0,0);
            pBtn.FontFamily=MonoFont;
            limitRow.Children.Add(pBtn);
        }
        Field(cfgStack,"上下文上限（tokens）",limitRow,4);
        cfgStack.Children.Add(Label(LocalRuntime.SupportsGpuOffload?
            "当前构建："+LocalRuntime.BuildBackend+" · 支持 GPU 卸载，实际可用性取决于显卡驱动。":
            "当前构建：CPU · GPU 卸载不可用。",12.5,TextSecondaryHex()));
        panel.Children.Add(Card(cfgStack));

        var advanced=new StackPanel {Margin=new Thickness(0,14,0,0)};
        var parameters=new WrapPanel();
        Func<string,string,TextBox> parameter=(label,value)=>{
            var group=new StackPanel {Width=220,Margin=new Thickness(0,0,20,0)};
            var box=new TextBox {Text=value,FontFamily=MonoFont};
            Named(box,label);Field(group,label,box);parameters.Children.Add(group);return box;
        };
        var maxTokens=parameter("最大输出（64–32768 tokens）",p.MaxTokens.ToString(CultureInfo.InvariantCulture));
        var temperature=parameter("Temperature（0 使用默认 0.65）",p.Temperature.ToString(CultureInfo.InvariantCulture));
        var topP=parameter("Top P（大于 0，最大 1）",p.TopP.ToString(CultureInfo.InvariantCulture));
        var topK=parameter("Top K（1–1000）",p.TopK.ToString(CultureInfo.InvariantCulture));
        var repeat=parameter("重复惩罚（0.1–4）",p.RepeatPenalty.ToString(CultureInfo.InvariantCulture));
        var threads=parameter("CPU 线程数（0 自动，最大 256）",p.Threads.ToString(CultureInfo.InvariantCulture));
        var gpuLayers=parameter("GPU 卸载层数（0–9999）",p.GpuLayers.ToString(CultureInfo.InvariantCulture));
        gpuLayers.IsEnabled=LocalRuntime.SupportsGpuOffload;
        advanced.Children.Add(parameters);
        advanced.Children.Add(Label("自动线程数取逻辑核心数的一半，最多 12。输出还受剩余上下文空间限制。",12,TextSecondaryHex()));
        Gap(advanced,12);
        var thinking=new CheckBox {Content="启用思考模式（需模型支持）",IsChecked=p.EnableThinking,Margin=new Thickness(0,0,0,14)};
        Named(thinking,"启用思考模式");advanced.Children.Add(thinking);
        var stopWords=new TextBox {Text=String.Join(Environment.NewLine,p.Stop),AcceptsReturn=true,MinHeight=68,
            TextWrapping=TextWrapping.Wrap,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,FontFamily=MonoFont};
        Field(advanced,"额外停止词（每行一个，可留空）",stopWords,0);Named(stopWords,"额外停止词");
        var advancedTitle=Label("高级推理参数",14,TextHeadingHex());advancedTitle.FontWeight=FontWeights.SemiBold;
        var expander=new Expander {Header=advancedTitle,IsExpanded=false,Content=advanced,Margin=new Thickness(0,0,0,14)};
        Named(expander,"高级推理参数");panel.Children.Add(expander);
        Action<Profile> readAdvanced=choice=>{
            int mt,tk,nt,ng;double temp,tp,rp;
            if(!Int32.TryParse(maxTokens.Text,NumberStyles.Integer,CultureInfo.InvariantCulture,out mt) ||
                !Double.TryParse(temperature.Text,NumberStyles.Float,CultureInfo.InvariantCulture,out temp) ||
                !Double.TryParse(topP.Text,NumberStyles.Float,CultureInfo.InvariantCulture,out tp) ||
                !Int32.TryParse(topK.Text,NumberStyles.Integer,CultureInfo.InvariantCulture,out tk) ||
                !Double.TryParse(repeat.Text,NumberStyles.Float,CultureInfo.InvariantCulture,out rp) ||
                !Int32.TryParse(threads.Text,NumberStyles.Integer,CultureInfo.InvariantCulture,out nt) ||
                !Int32.TryParse(gpuLayers.Text,NumberStyles.Integer,CultureInfo.InvariantCulture,out ng))
                throw new ArgumentException("高级推理参数须填写有效数字，小数使用英文句点。");
            // Explicit form values must be in range; only legacy stored zero values use defaults.
            if(mt==0 || tp==0 || tk==0 || rp==0)throw new ArgumentException("最大输出、Top P、Top K 和重复惩罚须大于 0。");
            choice.MaxTokens=mt;choice.Temperature=temp;choice.TopP=tp;choice.TopK=tk;choice.RepeatPenalty=rp;
            choice.Threads=nt;choice.GpuLayers=ng;choice.EnableThinking=thinking.IsChecked==true;
            choice.Stop=stopWords.Text.Replace("\r\n","\n").Split('\n').Where(s=>s.Length>0).ToArray();
            LocalRuntime.ValidateParameters(choice);
        };

        Func<string> localModelName=()=>{
            var sel=catalog.SelectedItem as ModelFile;
            if(sel!=null && String.Equals(sel.Path,path.Text,StringComparison.OrdinalIgnoreCase)) return sel.Name;
            string pText=(path.Text??"").Trim();
            if(pText.Length==0) return "";
            try { return Path.GetFileNameWithoutExtension(pText); }
            catch(ArgumentException) { return ""; }
        };

        var jb=BuildJailbreakCard(panel,localModelName,
            ()=>String.Equals(path.Text.Trim(),w.Profile.ModelPath,StringComparison.OrdinalIgnoreCase),feedback);
        jb.Sync();

        browse.Click+=(s,e)=>{
            string startDir=Path.GetPathRoot(Environment.SystemDirectory);
            try {
                if(!String.IsNullOrWhiteSpace(path.Text) && Directory.Exists(Path.GetDirectoryName(path.Text)))
                    startDir=Path.GetDirectoryName(path.Text);
                else if(LocalRuntime.IsLocalPath(scanDirectory) && Directory.Exists(scanDirectory))
                    startDir=scanDirectory;
            } catch(ArgumentException) {}
            var dialog=new Microsoft.Win32.OpenFileDialog {
                Title="选择本地模型",Filter="GGUF 模型 (*.gguf)|*.gguf|所有文件 (*.*)|*.*",
                InitialDirectory=startDir,
                RestoreDirectory=true,CheckFileExists=true,CheckPathExists=true
            };
            if(dialog.ShowDialog(this)==true) {
                path.Text=dialog.FileName;
                jb.Sync();
                try {
                    SaveLocalChoice(path.Text,limit.Text,scanDirectory,null,jb.IsOn(),jb.Selection(),readAdvanced);
                    feedback.Foreground=Ink(SuccessHex());feedback.Text="已保存模型 "+Path.GetFileNameWithoutExtension(path.Text);
                    refresh();
                }
                catch(Exception err){feedback.Foreground=Ink(ErrorHex());feedback.Text=err.Message;}
            }
        };

        path.TextChanged+=(s,e)=>jb.Sync();

        catalog.SelectionChanged+=(s,e)=>{
            var selected=catalog.SelectedItem as ModelFile;
            if(selected==null || String.Equals(selected.Path,path.Text,StringComparison.OrdinalIgnoreCase))return;
            path.Text=selected.Path;
            jb.Sync();
            try {
                SaveLocalChoice(path.Text,limit.Text,scanDirectory,selected.Name,jb.IsOn(),jb.Selection(),readAdvanced);
                feedback.Foreground=Ink(SuccessHex());feedback.Text="已保存 "+selected.Name;
            }
            catch(Exception err){feedback.Foreground=Ink(ErrorHex());feedback.Text=err.Message;}
        };

        AddStorageSettings(panel);BuildAppearanceCard(panel);BuildInputSettings(panel);
        SaveSettingsButton(panel,()=>{
            var choice=ReadLocalChoice(path.Text,limit.Text,scanDirectory,(catalog.SelectedItem as ModelFile),jb.IsOn(),jb.Selection(),w.Profile);
            readAdvanced(choice);return choice;
        },feedback);
    }

    void BuildAppearanceCard(StackPanel panel) {
        var card=new StackPanel();
        BuildAppearanceControls(card,null);
        panel.Children.Add(Card(card));
    }

    void BuildAppearanceControls(StackPanel host,Action afterChange) {
        CardHeading(host,"光学外观与动效","四套深浅光学主题（Obsidian Prism 风格），以及三档实时光效等级。");

        var paletteLbl=Label("主题配色预设",13,T("#243029","#C8D3DE"));
        paletteLbl.FontWeight=FontWeights.SemiBold;
        host.Children.Add(paletteLbl);
        Gap(host,6);

        var swatchGrid=new WrapPanel { Margin=new Thickness(0,0,0,12) };
        var presets=new[] {
            new { Dark=false, Key="crystal", Title="白昼冷晶", Swatch="#F5F6F4", Border="#CFD6D0", Sub="冷调高明度" },
            new { Dark=false, Key="alabaster", Title="暖白画册", Swatch="#F6F3EC", Border="#D3CBB9", Sub="柔和暖白纸感" },
            new { Dark=true, Key="obsidian", Title="深空黑曜", Swatch="#0F1419", Border="#36404D", Sub="高对比深空灰" },
            new { Dark=true, Key="warm", Title="暖炭玄岩", Swatch="#141210", Border="#433B33", Sub="低蓝光夜间炭黑" }
        };
        string activeKey=darkMode?appearance.EffectiveDarkPreset():appearance.EffectiveLightPreset();
        foreach(var item in presets) {
            var p=item;
            bool selected=(darkMode==p.Dark) && String.Equals(activeKey,p.Key,StringComparison.OrdinalIgnoreCase);
            var row=new StackPanel { Orientation=Orientation.Horizontal, VerticalAlignment=VerticalAlignment.Center };
            var dot=new Border {
                Width=18,Height=18,CornerRadius=new CornerRadius(5),
                Background=Ink(p.Swatch),BorderBrush=Ink(p.Border),BorderThickness=new Thickness(1),
                Margin=new Thickness(0,0,8,0),VerticalAlignment=VerticalAlignment.Center
            };
            row.Children.Add(dot);
            var textStack=new StackPanel { VerticalAlignment=VerticalAlignment.Center };
            var nameLbl=Label(p.Title,12.5,TextHeadingHex());
            nameLbl.FontWeight=selected?FontWeights.SemiBold:FontWeights.Medium;
            var subLbl=Label(p.Sub,11,TextMutedHex());
            textStack.Children.Add(nameLbl);
            textStack.Children.Add(subLbl);
            row.Children.Add(textStack);

            var btn=new Button {
                Content=row,
                Padding=new Thickness(10,6,12,6),
                Margin=new Thickness(0,0,8,8),
                MinWidth=112,
                HorizontalContentAlignment=HorizontalAlignment.Left,
                Background=Ink(selected?AccentTintHex():T("#FFFFFF","#1C222B")),
                BorderBrush=Ink(selected?AccentTextHex():T("#D7DED8","#333D4A")),
                BorderThickness=new Thickness(selected?1.5:1)
            };
            btn.Click+=(s,e)=>{
                ApplyAppearanceChoice(p.Dark,p.Key,null);
                if(afterChange!=null)afterChange();
            };
            swatchGrid.Children.Add(btn);
        }
        host.Children.Add(swatchGrid);

        var opticsLbl=Label("光效与动效档位",13,T("#243029","#C8D3DE"));
        opticsLbl.FontWeight=FontWeights.SemiBold;
        host.Children.Add(opticsLbl);
        Gap(host,6);

        var opticsRow=new WrapPanel();
        var opticsOptions=new[] {
            new { Key="full", Title="完整光效", Sub="棱镜边光 · 地平线余晖 · 弹簧动效" },
            new { Key="focus", Title="专注编码", Sub="仅保留控件微动效与上下文试管" },
            new { Key="quiet", Title="静默省电", Sub="零额外动画与光效（0fps）" }
        };
        OpticsLevel currentOptics=appearance.EffectiveOptics();
        foreach(var opt in opticsOptions) {
            var o=opt;
            bool selected=(o.Key=="full" && currentOptics==OpticsLevel.Full)
                ||(o.Key=="focus" && currentOptics==OpticsLevel.Focus)
                ||(o.Key=="quiet" && currentOptics==OpticsLevel.Quiet);
            var btn=new Button {
                Content=o.Title,
                ToolTip=o.Sub,
                Padding=new Thickness(12,6,12,6),
                Margin=new Thickness(0,0,8,4),
                Background=Ink(selected?AccentTintHex():T("#FFFFFF","#1C222B")),
                BorderBrush=Ink(selected?AccentTextHex():T("#D7DED8","#333D4A")),
                Foreground=Ink(selected?AccentTextHex():TextPrimaryHex()),
                FontWeight=selected?FontWeights.SemiBold:FontWeights.Medium,
                BorderThickness=new Thickness(selected?1.5:1)
            };
            btn.Click+=(s,e)=>{
                ApplyAppearanceChoice(darkMode,darkMode?appearance.EffectiveDarkPreset():appearance.EffectiveLightPreset(),o.Key);
                if(afterChange!=null)afterChange();
            };
            opticsRow.Children.Add(btn);
        }
        host.Children.Add(opticsRow);
        Gap(host,4);
        host.Children.Add(Label("提示：按 Ctrl+Shift+T 可快速切换同明暗下的光学配色预设，Alt+↑ / ↓ 可在消息间跳转。",11.5,TextMutedHex()));
    }

    void BuildInputSettings(StackPanel panel) {
        var card=new StackPanel();
        CardHeading(card,"消息输入","发送后立即清空输入框，生成期间可以继续编辑下一条消息。");
        var target=w;
        var choice=new ComboBox {ItemsSource=new[]{"Enter 发送，Shift+Enter 换行（默认）","Shift+Enter 发送，Enter 换行"},SelectedIndex=target.SendWithShiftEnter?1:0};
        Field(card,"发送快捷键",choice,0);
        choice.SelectionChanged+=(s,e)=>{
            bool previous=target.SendWithShiftEnter;
            if(previous==(choice.SelectedIndex==1))return;
            target.SendWithShiftEnter=choice.SelectedIndex==1;
            if(!TrySave()) {target.SendWithShiftEnter=previous;choice.SelectedIndex=previous?1:0;}
        };
        panel.Children.Add(Card(card));
    }

    static string ChooseFolder(string previous,string description) {
        using(var dialog=new System.Windows.Forms.FolderBrowserDialog {Description=description,ShowNewFolderButton=false}) {
            if(LocalRuntime.IsLocalPath(previous) && Directory.Exists(previous))dialog.SelectedPath=previous;
            return dialog.ShowDialog()==System.Windows.Forms.DialogResult.OK?dialog.SelectedPath:null;
        }
    }

    static Profile ReadLocalChoice(string path,string limit,string directory,ModelFile selected,bool jailbreak,string jailbreakProfile,Profile previous) {
        string valid=LocalRuntime.ValidateModel(path);
        int ctx;
        if(!Int32.TryParse(limit,out ctx) || ctx<256 || ctx>1048576)throw new ArgumentException("上下文上限须在 256 到 1048576 之间。");
        string name=selected!=null && String.Equals(selected.Path,valid,StringComparison.OrdinalIgnoreCase)?selected.Name:Path.GetFileNameWithoutExtension(valid);
        var choice=Store.Json().Deserialize<Profile>(Store.Json().Serialize(previous));
        choice.ModelPath=valid;choice.Model=name;choice.Limit=ctx;choice.ModelDirectory=directory;
        choice.JailbreakProfile=jailbreakProfile;choice.Jailbreak=jailbreak && !String.IsNullOrEmpty(jailbreakProfile);
        return choice;
    }

    void SaveLocalChoice(string path,string limit,string directory,string modelName,bool jailbreak,string jailbreakProfile,Action<Profile> parameters) {
        var previous=w.Profile;
        var choice=ReadLocalChoice(path,limit,directory,new ModelFile {Name=modelName??Path.GetFileNameWithoutExtension(path),Path=path},jailbreak,jailbreakProfile,previous);
        parameters(choice);w.Profile=choice;
        dirty=true;
        if(!TrySave()) {w.Profile=previous;throw new IOException("模型选择未能保存。");}
        if(!runs.HasLocalRuns && LocalModelChanged(previous,w.Profile))LocalRuntime.Close();
    }

    static bool LocalModelChanged(Profile before,Profile after) {
        return !String.Equals(before.ModelPath,after.ModelPath,StringComparison.OrdinalIgnoreCase) ||
            (LocalRuntime.SupportsGpuOffload && before.GpuLayers!=after.GpuLayers);
    }

    void SaveSettingsButton(StackPanel panel,Func<Profile> readProfile,TextBlock feedback) {
        var apply=Btn("保存并返回对话",()=>{
            var previous=w.Profile;
            string oldPresets=Local?null:Store.Json().Serialize(w.Presets);
            string oldActiveId=w.ActivePresetId;
            try {
                w.Profile=readProfile();dirty=true;
                if(!TrySave()) {
                    w.Profile=previous;
                    if(!Local&&oldPresets!=null) {
                        w.Presets=Store.Json().Deserialize<System.Collections.Generic.List<ProviderPreset>>(oldPresets);
                        w.ActivePresetId=oldActiveId;w.SyncPresets();
                    }
                    feedback.Foreground=Ink(ErrorHex());feedback.Text="无法保存当前设置。";return;
                }
                if(Local && !runs.HasLocalRuns && LocalModelChanged(previous,w.Profile))LocalRuntime.Close();
                Navigate("chat");
            } catch(Exception e) {
                w.Profile=previous;
                if(!Local&&oldPresets!=null) {
                    w.Presets=Store.Json().Deserialize<System.Collections.Generic.List<ProviderPreset>>(oldPresets);
                    w.ActivePresetId=oldActiveId;w.SyncPresets();
                }
                feedback.Foreground=Ink(ErrorHex());feedback.Text=e.Message;
            }
        },true);
        apply.HorizontalAlignment=HorizontalAlignment.Left;
        apply.Padding=new Thickness(18,8,18,8);
        var actions=new DockPanel();
        DockPanel.SetDock(apply,Dock.Left);actions.Children.Add(apply);
        feedback.Margin=new Thickness(12,0,0,0);feedback.VerticalAlignment=VerticalAlignment.Center;
        actions.Children.Add(feedback);
        var viewer=panel.Parent as ScrollViewer;
        if(viewer==null){panel.Children.Add(actions);return;}
        body.Children.Remove(viewer);
        var layout=new Grid();Row(layout,true);Row(layout);body.Children.Add(layout);Add(layout,viewer,0);
        var footer=new Border {Background=Ink(T("#FFFFFF","#181B1E")),BorderBrush=Ink(DividerHex()),BorderThickness=new Thickness(0,1,0,0),Padding=new Thickness(24,12,24,12)};
        footer.Child=actions;Add(layout,footer,1);
    }

    Extension editingExtension;
    void RenderExtensions() {
        var import=Btn("导入扩展",()=>{editingExtension=null;Navigate("import");},true);
        var panel=PanelPage("插件与 Skill",Local?"在本地模式管理扩展。启用状态与联网模式独立保存。":"在联网模式管理扩展。已启用的 Skill 指令将随本模式的请求发送。","chat",import);

        foreach(var kind in new[]{"plugin","skill","hook"}) {
            var items=w.Extensions.Where(x=>x.Kind==kind).ToList();
            var sec=new StackPanel();

            var head=new DockPanel {Margin=new Thickness(0,0,0,12)};
            var countPill=new Border {
                Background=Ink(AccentTintHex()),BorderBrush=Ink(AccentBorderHex()),BorderThickness=new Thickness(1),
                CornerRadius=new CornerRadius(10),Padding=new Thickness(9,2,9,2),VerticalAlignment=VerticalAlignment.Center,
                Child=Label(items.Count+" 项",12,AccentTextHex())
            };
            DockPanel.SetDock(countPill,Dock.Right);head.Children.Add(countPill);

            var titleStack=new StackPanel();
            var h=Label(kind=="plugin"?"插件":kind=="skill"?"Skill":"生命周期 Hook",16,TextHeadingHex());h.FontWeight=FontWeights.SemiBold;titleStack.Children.Add(h);
            Gap(titleStack,2);
            titleStack.Children.Add(Label(kind=="plugin"?"在输入框工具栏中手动运行，对草稿做文本变换后可继续编辑。":kind=="skill"?"按设置注入正文或提供按需读取。":"在发送、工具执行和回合结束时应用启用的声明式规则。",12.5,TextSecondaryHex()));
            head.Children.Add(titleStack);
            sec.Children.Add(head);

            if(items.Count==0) {
                sec.Children.Add(Label("暂无此类扩展，点击右上角「导入扩展」添加。",13,TextMutedHex()));
            } else {
                for(int i=0;i<items.Count;i++) {
                    var ext=items[i];
                    if(i>0) sec.Children.Add(new Border {Height=1,Background=Ink(DividerHex()),Margin=new Thickness(0,12,0,12)});

                    var row=new DockPanel();
                    var right=new StackPanel {Orientation=Orientation.Horizontal,VerticalAlignment=VerticalAlignment.Center};
                    var toggle=new CheckBox {Content="启用",IsChecked=ext.Enabled,VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(12,0,14,0)};
                    toggle.Click+=(s,e)=>{ext.Enabled=toggle.IsChecked==true;dirty=true;TrySave();Sidebar();};
                    Named(toggle,"启用 "+ext.Name);
                    right.Children.Add(toggle);
                    right.Children.Add(ChipBtn("编辑",()=>{editingExtension=ext;Navigate("import");}));

                    var remove=Btn("移除",()=>{
                        if(MessageBox.Show(this,"从当前模式移除「"+ext.Name+"」？",Title,MessageBoxButton.YesNo,MessageBoxImage.Question)!=MessageBoxResult.Yes)return;
                        w.Extensions.Remove(ext);dirty=true;TrySave();Render();
                    });
                    remove.Padding=new Thickness(11,5,11,5);remove.MinHeight=30;
                    right.Children.Add(remove);
                    DockPanel.SetDock(right,Dock.Right);row.Children.Add(right);

                    var info=new StackPanel {VerticalAlignment=VerticalAlignment.Center};
                    var name=Label(ext.Name,14.5,TextHeadingHex());name.FontWeight=FontWeights.SemiBold;info.Children.Add(name);
                    string summary=(ext.Content??"").Replace("\r\n","\n").Split('\n').FirstOrDefault(l=>!String.IsNullOrWhiteSpace(l))??"";
                    if(summary.Length>90) summary=summary.Substring(0,90)+"…";
                    var desc=Label(summary,12,TextSecondaryHex());desc.FontFamily=MonoFont;desc.Margin=new Thickness(0,3,0,0);desc.ToolTip=ext.Content;
                    info.Children.Add(desc);
                    row.Children.Add(info);
                    sec.Children.Add(row);
                }
            }
            panel.Children.Add(Card(sec));
        }
        BuildComfySettings(panel);
        BuildMcpSettings(panel);
    }

    void ImportExtension() {
        var original=w.Extensions.Contains(editingExtension)?editingExtension:null;
        var panel=PanelPage(original==null?"导入扩展":"编辑扩展","粘贴声明式插件 JSON、SKILL.md 正文或 Hook 规则 JSON，导入后可在列表中独立开关。","extensions");
        var form=new StackPanel();
        var kind=new ComboBox {ItemsSource=new[]{"插件 · JSON","Skill · Markdown","Hook · JSON"},SelectedIndex=0};
        Field(form,"类型",kind);
        var name=new TextBox();
        Field(form,"名称（可从内容读取）",name);

        var source=new TextBox {
            AcceptsReturn=true,TextWrapping=TextWrapping.Wrap,Height=195,FontFamily=MonoFont,FontSize=13,
            VerticalContentAlignment=VerticalAlignment.Top,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,MaxLength=131072
        };
        var contentTop=new DockPanel{Margin=new Thickness(0,0,0,5)};
        var importFile=ChipBtn("从 SKILL.md 导入",()=>{
            var file=new Microsoft.Win32.OpenFileDialog{Filter="Skill Markdown (SKILL.md)|SKILL.md|Markdown (*.md)|*.md",CheckFileExists=true};
            if(file.ShowDialog(this)!=true)return;
            try {
                string path=LocalRuntime.ValidateLocalPath(file.FileName);
                if(!String.Equals(Path.GetFileName(path),"SKILL.md",StringComparison.OrdinalIgnoreCase))throw new ArgumentException("请选择 SKILL.md 文件。");
                string content=new UTF8Encoding(false,true).GetString(WorkspaceToolProvider.Bytes(path)).TrimStart('\uFEFF');
                if(content.Length>source.MaxLength)throw new ArgumentException("Skill 文件太大。");
                kind.SelectedIndex=1;source.Text=content;
            }catch(Exception error){Notice(error.Message);}
        });
        DockPanel.SetDock(importFile,Dock.Right);contentTop.Children.Add(importFile);
        var contentLbl=Label("扩展内容",13,T("#243029","#C8D3DE"));contentLbl.FontWeight=FontWeights.SemiBold;contentLbl.VerticalAlignment=VerticalAlignment.Center;
        contentTop.Children.Add(contentLbl);
        form.Children.Add(contentTop);
        form.Children.Add(source);Named(source,"扩展内容");Gap(form,10);

        var loadOnDemand=new CheckBox {Content="按需加载 Skill（仅将摘要注入系统提示，由模型按需读取）",Margin=new Thickness(0,2,0,10)};
        var scopePanel=new StackPanel();
        var scope=new ComboBox {ItemsSource=new[]{new Project{Name="所有项目"}}.Concat(w.Projects.Items).ToArray(),DisplayMemberPath="Name",SelectedIndex=0};
        Field(scopePanel,"适用项目",scope,2);
        form.Children.Add(loadOnDemand);
        form.Children.Add(scopePanel);

        Action syncKind=()=>{
            bool isSkill=kind.SelectedIndex==1;
            bool isPlugin=kind.SelectedIndex==0;
            importFile.Visibility=isSkill?Visibility.Visible:Visibility.Collapsed;
            loadOnDemand.Visibility=isSkill?Visibility.Visible:Visibility.Collapsed;
            scopePanel.Visibility=isPlugin?Visibility.Collapsed:Visibility.Visible;
        };
        kind.SelectionChanged+=(s,e)=>syncKind();
        if(original!=null) {
            kind.SelectedIndex=Array.IndexOf(new[]{"plugin","skill","hook"},original.Kind);kind.IsEnabled=false;
            name.Text=original.Name;
            source.Text=original.Kind=="plugin"?Store.Json().Serialize(new {version=1,template=original.Content,transforms=original.Transforms??new string[0]}):
                original.Kind=="skill"&&!String.IsNullOrEmpty(original.Description)?"---\ndescription: "+original.Description+"\n---\n"+original.Content:original.Content;
            scope.SelectedItem=scope.Items.Cast<Project>().FirstOrDefault(p=>p.Id==original.ProjectId);
            loadOnDemand.IsChecked=original.LoadMode=="on-demand";
        }
        syncKind();

        panel.Children.Add(Card(form));

        var feedback=Label("",13,ErrorHex());feedback.Margin=new Thickness(0,0,0,10);panel.Children.Add(feedback);
        var bar=new WrapPanel();
        var add=Btn(original==null?"导入":"保存修改",()=>{
            try {
                var ext=Extensions.Parse(new[]{"plugin","skill","hook"}[kind.SelectedIndex],name.Text,source.Text);
                if(ext.Kind=="skill"&&loadOnDemand.IsChecked==true) {
                    if(String.IsNullOrWhiteSpace(ext.Description))throw new ArgumentException("按需 Skill 需要 frontmatter description。");
                    ext.LoadMode="on-demand";
                }
                if(ext.Kind!="plugin")ext.ProjectId=scope.SelectedItem==null&&original!=null?original.ProjectId:((Project)scope.SelectedItem).Id;
                if(w.Extensions.Any(x=>x!=original && x.Kind==ext.Kind && x.ProjectId==ext.ProjectId && x.Name==ext.Name))throw new ArgumentException("当前模式已有同名扩展，请更换名称。");
                int index=w.Extensions.IndexOf(original);
                if(original==null)w.Extensions.Add(ext);
                else {ext.Enabled=original.Enabled;w.Extensions[index]=ext;}
                dirty=true;
                if(TrySave()){editingExtension=null;Navigate("extensions");}
                else if(original!=null)w.Extensions[index]=original;else w.Extensions.Remove(ext);
            } catch(Exception e) {feedback.Text=e.Message;}
        },true);
        add.Padding=new Thickness(18,8,18,8);
        bar.Children.Add(add);
        var cancel=Btn("取消",()=>Navigate("extensions"));cancel.Margin=new Thickness(10,0,0,0);bar.Children.Add(cancel);
        panel.Children.Add(bar);
    }
}
}
