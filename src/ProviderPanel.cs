using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;

namespace L1nyux {
public sealed partial class MainWindow {
    Func<ProviderPreset> BuildProviderOptions(StackPanel form,int protocolPosition,ProviderPreset saved,TextBox endpoint,TextBox model,
        PasswordBox key,CheckBox clearKey,CheckBox proxy,CheckBox streamOptions) {
        saved=saved??new ProviderPreset();
        var protocol=new ComboBox{ItemsSource=new[]{"OpenAI Chat Completions","Anthropic Messages"},SelectedIndex=saved.Protocol=="anthropic"?1:0};
        var protocolFields=new StackPanel();Field(protocolFields,"接口协议",protocol);
        form.Children.Insert(protocolPosition,protocolFields);

        var advanced=new StackPanel{Margin=new Thickness(0,10,0,0)};
        var openAi=new StackPanel();var anthropic=new StackPanel();
        var modern=new CheckBox{Content="使用 max_completion_tokens",IsChecked=saved.UseMaxCompletionTokens,Margin=new Thickness(0,0,0,8)};
        openAi.Children.Add(modern);
        var levels=new[]{"","none","minimal","low","medium","high","xhigh","max"};
        var effort=new ComboBox{ItemsSource=new[]{"服务默认","none","minimal","low","medium","high","xhigh","max"},
            SelectedIndex=Math.Max(0,Array.IndexOf(levels,saved.ReasoningEffort))};
        Field(openAi,"Reasoning Effort",effort);
        var thinking=new ComboBox{ItemsSource=new[]{"关闭","自适应 Thinking","固定 Thinking 预算"},
            SelectedIndex=saved.AnthropicThinking=="adaptive"?1:saved.AnthropicThinking=="enabled"?2:0};
        Field(anthropic,"Thinking 模式",thinking);
        var budget=new TextBox{Text=(saved.ThinkingBudget>=1024?saved.ThinkingBudget:1024).ToString(),FontFamily=MonoFont};
        var budgetRow=new StackPanel();Field(budgetRow,"Thinking 预算（tokens）",budget);anthropic.Children.Add(budgetRow);
        var cache=new CheckBox{Content="缓存可复用提示词前缀",IsChecked=saved.CachePrompt,Margin=new Thickness(0,0,0,10)};
        anthropic.Children.Add(cache);
        advanced.Children.Add(openAi);advanced.Children.Add(anthropic);
        var omit=new CheckBox{Content="使用服务默认 Temperature",IsChecked=saved.OmitTemperature,Margin=new Thickness(0,0,0,10)};
        advanced.Children.Add(omit);
        var headers=new TextBox{AcceptsReturn=true,TextWrapping=TextWrapping.NoWrap,MaxLength=16384,MinHeight=60,MaxHeight=140,
            VerticalScrollBarVisibility=ScrollBarVisibility.Auto,HorizontalScrollBarVisibility=ScrollBarVisibility.Auto,FontFamily=MonoFont};
        Field(advanced,String.IsNullOrWhiteSpace(saved.ProtectedHeaders)?"自定义请求头（每行一个，Header-Name: value）":"自定义请求头（已加密保存，留空沿用）",headers);
        var discardHeaders=new CheckBox{Content="移除已保存的请求头",Visibility=String.IsNullOrWhiteSpace(saved.ProtectedHeaders)?Visibility.Collapsed:Visibility.Visible};
        advanced.Children.Add(discardHeaders);
        var expander=new Expander{Header="协议高级选项",Content=advanced,Margin=new Thickness(0,12,0,0),
            IsExpanded=saved.Protocol=="anthropic"||saved.UseMaxCompletionTokens||!String.IsNullOrEmpty(saved.ReasoningEffort)};
        form.Children.Add(expander);
        var capabilityOptions=BuildCapabilityOptions(form,saved,endpoint,model,protocol);

        Action update=()=>{
            bool claude=protocol.SelectedIndex==1;
            openAi.Visibility=claude?Visibility.Collapsed:Visibility.Visible;
            anthropic.Visibility=claude?Visibility.Visible:Visibility.Collapsed;
            streamOptions.Visibility=claude?Visibility.Collapsed:Visibility.Visible;
            budgetRow.Visibility=thinking.SelectedIndex==2?Visibility.Visible:Visibility.Collapsed;
            omit.IsEnabled=!claude||thinking.SelectedIndex==0;
        };
        protocol.SelectionChanged+=(s,e)=>{
            const string openAiDefault="https://api.openai.com/v1",claudeDefault="https://api.anthropic.com/v1";
            string address=endpoint.Text.Trim().TrimEnd('/');
            if(address==openAiDefault||address==claudeDefault)endpoint.Text=protocol.SelectedIndex==1?claudeDefault:openAiDefault;
            update();
        };
        thinking.SelectionChanged+=(s,e)=>update();update();

        Func<ProviderPreset> read=()=>{
            string address=endpoint.Text.Trim().TrimEnd('/');
            Engine.OnlineAddress(address,"");
            string custom=headers.Text;
            int thinkingTokens=0;
            if(protocol.SelectedIndex==1&&thinking.SelectedIndex==2&&(!Int32.TryParse(budget.Text,out thinkingTokens)||thinkingTokens<1024))
                throw new ArgumentException("Thinking 预算须至少 1024 tokens。");
            if(!String.IsNullOrWhiteSpace(custom))OnlineProviders.ParseHeaders(custom);
            return new ProviderPreset{Endpoint=address,Protocol=protocol.SelectedIndex==1?"anthropic":"openai",Model=model.Text.Trim(),
                ProtectedKey=clearKey.IsChecked==true?"":key.Password!=""?Store.Encrypt(key.Password):address==saved.Endpoint?saved.ProtectedKey:"",
                ProtectedHeaders=discardHeaders.IsChecked==true?"":!String.IsNullOrWhiteSpace(custom)?Store.Encrypt(custom):address==saved.Endpoint?saved.ProtectedHeaders:"",
                UseSystemProxy=proxy.IsChecked==true,SendStreamOptions=streamOptions.IsChecked==true,
                UseMaxCompletionTokens=modern.IsChecked==true,OmitTemperature=omit.IsChecked==true,
                ReasoningEffort=levels[Math.Max(0,effort.SelectedIndex)],ThinkingBudget=thinkingTokens,CachePrompt=cache.IsChecked==true,
                AnthropicThinking=thinking.SelectedIndex==1?"adaptive":thinking.SelectedIndex==2?"enabled":"",
                Capabilities=capabilityOptions.Read()};
        };
        var actions=new WrapPanel{Margin=new Thickness(0,10,0,0)};
        var status=Label("",12,TextSecondaryHex());status.Margin=new Thickness(0,6,0,0);
        Func<bool,System.Threading.Tasks.Task> probe=async choose=>{
            actions.IsEnabled=false;status.Foreground=Ink(TextSecondaryHex());status.Text=choose?"正在读取模型列表…":"正在测试连接…";
            try {
                var config=read();
                using(var cancel=new CancellationTokenSource(TimeSpan.FromSeconds(25))) {
                    if(choose||config.Model.Length==0) {
                        var choices=await OnlineProviders.Models(config,cancel.Token);
                        if(!form.IsDescendantOf(body))return;
                        status.Text="连接成功 · 返回 "+choices.Length+" 个模型";
                        if(choose&&choices.Length>0)ShowPalette("选择 API 模型","搜索模型名称",choices.Select(id=>
                            new PaletteItem(id,"",()=>model.Text=id)).ToList());
                    } else {
                        // Probe the selected model with a bounded one-message request.
                        config.AnthropicThinking="";config.ReasoningEffort="";config.OmitTemperature=true;config.CachePrompt=false;
                        IModelTransport transport=config.Protocol=="anthropic"?(IModelTransport)new AnthropicTransport(config):new OpenAiCompatTransport(config);
                        var result=await transport.StreamAsync(new ChatRequest{MaxTokens=32,Messages=new[]{new Message{role="user",content="Reply with OK."}}},null,cancel.Token);
                        bool verified=!String.IsNullOrWhiteSpace(result.Answer)&&capabilityOptions.Verify(config);
                        status.Text="连接成功 · "+config.Model+(verified?" · 文本已验证，保存后保留":"");
                    }
                }
                status.Foreground=Ink(SuccessHex());
            } catch(OperationCanceledException) {status.Foreground=Ink(ErrorHex());status.Text="连接超时。";}
            catch(Exception error) {status.Foreground=Ink(ErrorHex());status.Text=error.Message;}
            finally{actions.IsEnabled=true;}
        };
        var test=GhostBtn("测试连接",async()=>await probe(false));test.Margin=new Thickness(0,0,8,0);actions.Children.Add(test);
        actions.Children.Add(GhostBtn("拉取模型列表",async()=>await probe(true)));
        form.Children.Add(actions);form.Children.Add(status);
        return read;
    }
    sealed class CapabilityOptions {
        internal Func<Dictionary<string,string>> Read;
        internal Func<ProviderPreset,bool> Verify;
    }
    CapabilityOptions BuildCapabilityOptions(StackPanel form,ProviderPreset saved,TextBox endpoint,TextBox model,ComboBox protocol) {
        var section=new StackPanel{Margin=new Thickness(0,8,0,0)};
        var summary=Label("",12,TextSecondaryHex());section.Children.Add(summary);
        var grid=new Grid{Margin=new Thickness(0,8,0,0)};
        grid.ColumnDefinitions.Add(new ColumnDefinition());grid.ColumnDefinitions.Add(new ColumnDefinition());section.Children.Add(grid);
        var controls=new ComboBox[ModelCapabilities.Keys.Length];
        for(int i=0;i<controls.Length;i++) {
            if(i%2==0)Row(grid);
            var field=new StackPanel{Margin=new Thickness(i%2==0?0:6,0,i%2==0?6:0,0)};
            var selector=new ComboBox{ItemsSource=new[]{"未知","支持","不支持"},SelectedIndex=0};
            controls[i]=selector;
            Field(field,ModelCapabilities.Labels[i],selector);Named(selector,"模型能力 · "+ModelCapabilities.Labels[i]);
            Grid.SetColumn(field,i%2);Add(grid,field,i/2);
        }
        var heading=Label("模型能力",13,TextHeadingHex());heading.FontWeight=FontWeights.SemiBold;
        var holder=new Expander{Header=heading,Content=section,Margin=new Thickness(0,10,0,0)};
        Named(holder,"模型能力");form.Children.Add(holder);
        Func<string> identity=()=>endpoint.Text.Trim().TrimEnd('/')+"\n"+model.Text.Trim()+"\n"+(protocol.SelectedIndex==1?"anthropic":"openai");
        string current=identity();bool verified=ModelCapabilities.State(saved,"text")=="verified",updating=true;
        Func<Dictionary<string,string>> read=()=>{
            var caps=new Dictionary<string,string>(StringComparer.Ordinal);
            for(int i=0;i<controls.Length;i++) {
                if(!controls[i].IsEnabled)continue;
                if(controls[i].SelectedIndex==1)caps[ModelCapabilities.Keys[i]]=i==0&&verified?"verified":"yes";
                if(controls[i].SelectedIndex==2)caps[ModelCapabilities.Keys[i]]="no";
            }
            return caps;
        };
        Action updateSummary=()=>{
            string text=verified?"文本已通过连接测试。":"";
            if(protocol.SelectedIndex==1)text+=(text.Length>0?" ":"")+"此协议的音频和视频不可用。";
            summary.Text=text;summary.Visibility=text.Length>0?Visibility.Visible:Visibility.Collapsed;
        };
        for(int i=0;i<controls.Length;i++) {
            string state=ModelCapabilities.State(saved,ModelCapabilities.Keys[i]);
            controls[i].SelectedIndex=state=="verified"||state=="yes"?1:state=="no"||state=="protocol-no"?2:0;
            controls[i].IsEnabled=state!="protocol-no";
            controls[i].SelectionChanged+=(s,e)=>{
                if(updating)return;
                if(s==controls[0])verified=false;
                updateSummary();
            };
        }
        updating=false;updateSummary();
        Action reset=()=>{
            string next=identity();if(next==current)return;
            current=next;verified=false;updating=true;
            for(int i=0;i<controls.Length;i++) {
                bool blocked=protocol.SelectedIndex==1&&(ModelCapabilities.Keys[i]=="audio"||ModelCapabilities.Keys[i]=="video");
                controls[i].IsEnabled=!blocked;controls[i].SelectedIndex=blocked?2:0;
            }
            updating=false;updateSummary();
        };
        endpoint.TextChanged+=(s,e)=>reset();model.TextChanged+=(s,e)=>reset();protocol.SelectionChanged+=(s,e)=>reset();
        return new CapabilityOptions{Read=read,Verify=config=>{
            if(identity()!=config.Endpoint+"\n"+config.Model+"\n"+config.Protocol)return false;
            updating=true;controls[0].SelectedIndex=1;verified=true;updating=false;updateSummary();return true;
        }};
    }
}
}
