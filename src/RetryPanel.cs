using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace L1nyux {
public sealed partial class MainWindow {
    bool CanRetry(Chat chat,RetryItem item) {
        if(!chat.Retries.Contains(item))return false;
        if(item.Request.ProjectId==chat.ProjectId)return true;
        Notice("请先切回原项目，再重试或取回这条消息。");return false;
    }

    void AddRetryCards(Panel host) {
        if(Chat.Retries.Count==0)return;
        var chat=Chat;
        var section=new StackPanel{Margin=new Thickness(4,0,4,12)};
        var heading=Label("待重试 · "+chat.Retries.Count+" 条",13,TextHeadingHex());
        heading.FontWeight=FontWeights.SemiBold;heading.Margin=new Thickness(0,0,0,6);section.Children.Add(heading);
        foreach(var item in chat.Retries) {
            var content=new StackPanel();
            var input=Label(ContextManager.Excerpt(item.Input.User,150),13,TextHeadingHex());
            if(input.Text.Length>0)content.Children.Add(input);
            string files=String.Join("、",item.Input.Attachments.Select(file=>file.RelativePath));
            string info=String.Join(" · ",new[]{item.Input.Model,ContextManager.Excerpt(files,120)}.Where(value=>!String.IsNullOrWhiteSpace(value)));
            if(info.Length>0){var details=Label(info,12,TextSecondaryHex());details.Margin=new Thickness(0,3,0,0);content.Children.Add(details);}
            var error=Label(ContextManager.Excerpt(item.Error,260),12,WarnHex());error.Margin=new Thickness(0,4,0,0);content.Children.Add(error);
            AddRetryText(content,"已收到的回复",item.Input.Answer);
            AddRetryText(content,"已收到的思考内容",item.Input.Reasoning);
            if(item.Request.ToolEffectsPossible)
                content.Children.Add(Label("这轮已获批的工具可能已修改文件、启动命令或变更外部状态。重试会重新生成，可能再次请求执行这些操作。",12,WarnHex()));
            var checkpoint=DiskPersistence?CheckpointManager.Find(w,chat,item.Input.Id):null;
            if(item.ChangedFiles||checkpoint!=null)content.Children.Add(Label("这轮已有文件改动。请先查看聊天区下方的检查点。",12,WarnHex()));
            var actions=new WrapPanel{Margin=new Thickness(0,7,0,0)};content.Children.Add(actions);
            bool ready=pendingChat==null&&item.Request.ProjectId==chat.ProjectId;
            var retry=ChipBtn("重试",()=>RetryWithOriginalModel(item));retry.IsEnabled=ready;
            var change=GhostBtn("换模型重试",()=>PickRetryModel(item));change.IsEnabled=ready;
            var returnToDraft=GhostBtn("加入草稿",()=>ReturnRetryToDraft(chat,item));returnToDraft.IsEnabled=ready;
            foreach(var button in new[]{retry,change,returnToDraft}){button.Margin=new Thickness(0,0,7,0);actions.Children.Add(button);}
            if(item.Request.ProjectId!=chat.ProjectId)content.Children.Add(Label("切回原项目后可继续处理。",12,TextSecondaryHex()));
            section.Children.Add(Card(content,11,8));
        }
        host.Children.Add(section);
    }

    void AddRetryText(Panel content,string title,string text) {
        if(String.IsNullOrEmpty(text))return;
        var preview=new TextBox{IsReadOnly=true,Text=text,Style=StyleRes("MessageTextBox"),TextWrapping=TextWrapping.Wrap,
            VerticalScrollBarVisibility=ScrollBarVisibility.Auto,MaxHeight=240};
        content.Children.Add(new Expander{Header=title,Content=preview,Margin=new Thickness(0,4,0,0)});
    }

    void RetryWithOriginalModel(RetryItem item) {
        if(!CanRetry(Chat,item))return;
        if(Local) {
            if(!String.IsNullOrWhiteSpace(item.Request.ModelPath)&&System.IO.File.Exists(item.Request.ModelPath)) {
                SendRequest(item,null,new ModelFile{Name=item.Input.Model,Path=item.Request.ModelPath});return;
            }
        } else {
            var preset=w.Presets.FirstOrDefault(p=>p.Id==item.Request.PresetId&&p.Model==item.Input.Model&&
                p.Endpoint==item.Request.Endpoint&&p.Protocol==item.Request.Protocol);
            if(preset!=null){SendRequest(item,preset,null);return;}
        }
        PickRetryModel(item);
    }

    async void PickRetryModel(RetryItem item) {
        var workspace=w;var chat=Chat;
        if(!CanRetry(chat,item))return;
        if(!Local) {
            var snapshot=Engine.RequestSnapshot(workspace,chat);var captured=snapshot.Current();
            captured.Attachments=item.Input.Attachments;
            captured.NextRequestExclusions.Clear();captured.NextRequestExclusions.UnionWith(item.Request.Exclusions??new string[0]);
            ChooseSendPreset(item.Input.User,ContextManager.DraftFiles(snapshot,captured),item);return;
        }
        Notice("正在查找本地 GGUF 模型…");
        try {
            var profile=workspace.Profile;
            var models=await Task.Run(()=>ModelCatalog.Scan(profile)).ConfigureAwait(false);
            await Dispatcher.InvokeAsync(()=>{
                if(closing||w!=workspace||Chat!=chat||page!="chat")return;
                if(models.Count==0){Notice("未发现 GGUF 模型，请在模型设置中选择权重文件。");return;}
                Notice("");
                ShowPalette("换模型重试","搜索本地模型",models.Select(model=>new PaletteItem(model.Name,
                    "文本 · 工具取决于模板",()=>SendRequest(item,null,model))).ToList());
            });
        } catch(Exception error){
            if(!Dispatcher.HasShutdownStarted)Dispatcher.Invoke(new Action(()=>{if(!closing&&w==workspace&&Chat==chat)Notice(error.Message);}));
        }
    }

    void ReturnRetryToDraft(Chat chat,RetryItem item) {
        if(pendingChat!=null||!CanRetry(chat,item))return;
        string previousDraft=chat.Draft;
        var previousFiles=chat.Attachments;
        int index=chat.Retries.IndexOf(item);
        chat.RestoreInput(item.Input.User,item.Input.Attachments);
        chat.Retries.RemoveAt(index);
        try {
            if(DiskPersistence)Store.SaveChatDraft(w,chat);else save(w);
        } catch(Exception error) {
            chat.Draft=previousDraft;chat.Attachments=previousFiles;chat.Retries.Insert(index,item);
            Notice("无法将这条消息放回输入框。"+error.Message);return;
        }
        Render();if(composer!=null)composer.Focus();
    }
}
}
