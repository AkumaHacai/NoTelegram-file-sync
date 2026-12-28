using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace TfsDesktop;

public sealed partial class MainWindow
{
    // One modal remains open from key selection through the explicit confirmation.
    // The destination includes the random leaf. Only its parent is shown in the UI.
    private sealed partial class RestoreDialog
    {
        private readonly DriveFile file;
        private readonly Func<Task<string?>> pickFolder;
        private readonly Func<KeyInput,string,CancellationToken,Task<RestorePreview>> check;
        private readonly ContentControl host = new() { HorizontalContentAlignment=HorizontalAlignment.Stretch };
        private readonly StackPanel form = new() { Spacing=14, Width=392 };
        private readonly TextBox folder = new() { IsReadOnly=true, FlowDirection=FlowDirection.LeftToRight };
        private readonly TextBlock error = Note("");
        private readonly CancellationTokenSource lifetime = new();
        private Task? pending;
        private bool busy;
        private bool retryPage;

        internal readonly ContentDialog Dialog;
        internal KeyInput Key { get; private set; } = null!;
        internal string? Destination { get; private set; }
        internal RestorePreview? Preview { get; private set; }
        private bool Confirming => Preview is { Space.Ready:true };
        // The proxy command has the same short Russian label, but means "Test".
        private static string CheckLabel => Locale.Current==0 ? "Проверить" : T("Проверить копию");

        internal RestoreDialog(MainWindow owner, DriveFile file, Func<Task<string?>> pickKey,
            Func<Task<string?>> pickFolder, Func<KeyInput,string,CancellationToken,Task<RestorePreview>> check)
        {
            this.file=file;
            this.pickFolder=pickFolder;
            this.check=check;
            Dialog=new ContentDialog
            {
                XamlRoot=owner.PageRoot.XamlRoot, RequestedTheme=owner.PageRoot.RequestedTheme,
                Language=owner.PageRoot.Language, FlowDirection=owner.Manager.FlowDirection,
                CloseButtonText=T("Отмена"), DefaultButton=ContentDialogButton.Primary, Content=host
            };
            AutomationProperties.SetAutomationId(Dialog,"BackupRestore");
            form.Children.Add(Caption(file));

            var picker=new StackPanel { Spacing=6 };
            picker.Children.Add(Note(T("Папка назначения")));
            var row=Columns(8,Star,GridLength.Auto);
            AutomationProperties.SetName(folder,T("Папка назначения"));
            AutomationProperties.SetAutomationId(folder,"RestoreFolder");
            row.Children.Add(folder);
            Add(row,FolderButton("Обзор…","RestoreBrowse"),1);
            picker.Children.Add(row);
            form.Children.Add(picker);

            var location = new ComboBox
            {
                ItemsSource=new[]{T("Ключ на компьютере"),T("Ключ в «Избранном»"),T("Ключ в чате с копией")},
                SelectedIndex=Math.Max(0,Array.IndexOf(Modes,file.KeyMode)),
                HorizontalAlignment=HorizontalAlignment.Stretch
            };
            AutomationProperties.SetName(location,T("Ключи копий"));
            AutomationProperties.SetAutomationId(location,"RestoreKeyLocation");
            var fields=new StackPanel { Spacing=8 };
            form.Children.Add(location);
            form.Children.Add(fields);
            // The caption is only a hint. A user can always choose another key source.
            void ChangeLocation()
            {
                if (location.SelectedIndex<0) return;
                Key?.TakePassword();
                fields.Children.Clear();
                // PasswordChanged can arrive after this control is detached
                // or after a check has already replaced the form with its result.
                KeyInput? input=null;
                input=new KeyInput(fields,Modes[location.SelectedIndex],true,pickKey,()=>
                {
                    if(input==Key && !busy && ReferenceEquals(host.Content,form)) Edited();
                });
                Key=input;
                Edited();
            }
            ChangeLocation();
            location.SelectionChanged+=(_,_)=>ChangeLocation();

            AutomationProperties.SetLiveSetting(error,AutomationLiveSetting.Assertive);
            AutomationProperties.SetAutomationId(error,"RestoreError");
            form.Children.Add(error);
            Setup();

            Dialog.PrimaryButtonClick+=(_,args)=>
            {
                if (!busy && Confirming) return;
                args.Cancel=true;
                if (!busy && Key.Ready && Destination!=null) pending=CheckAsync();
            };
            Dialog.SecondaryButtonClick+=(_,args)=>
            {
                args.Cancel=true;
                if (!busy)
                {
                    Setup();
                    FocusStep();
                }
            };
            Dialog.CloseButtonClick+=(_,args)=>
            {
                if(!retryPage || busy) return;
                args.Cancel=true;
                Setup();
                FocusStep();
            };
            Dialog.Closing+=(_,_)=>lifetime.Cancel();
        }

        internal async Task<bool> ShowAsync()
        {
            bool accepted=false;
            try
            {
                var result=await Dialog.ShowAsync();
                accepted=result==ContentDialogResult.Primary && Confirming && !busy;
                return accepted;
            }
            finally
            {
                lifetime.Cancel();
                if (!accepted) Key.TakePassword();
                if (pending!=null) await pending;
                lifetime.Dispose();
            }
        }

        private void Setup()
        {
            Preview=null;
            retryPage=false;
            Dialog.CloseButtonText=T("Отмена");
            Dialog.Title=T("Восстановление из копии");
            Dialog.PrimaryButtonText=CheckLabel;
            Dialog.SecondaryButtonText="";
            host.Content=form;
            Update();
        }

        private void Edited()
        {
            error.Visibility=Visibility.Collapsed;
            error.Text="";
            Preview=null;
            Update();
        }

        private void Update()
        {
            host.IsEnabled=!busy;
            Dialog.IsPrimaryButtonEnabled=!busy && Key.Ready && Destination!=null;
            Dialog.IsSecondaryButtonEnabled=!busy;
        }

        private void FocusStep()
        {
            // Disabling a pending action moves WinUI focus to Cancel. Restore
            // keyboard navigation inside the new page when the reply arrives.
            if (lifetime.IsCancellationRequested || !Dialog.IsLoaded) return;
            Dialog.UpdateLayout();
            if ((FocusManager.FindFirstFocusableElement(host) ??
                FocusManager.FindFirstFocusableElement(Dialog)) is UIElement first)
                first.Focus(FocusState.Programmatic);
        }

        private Button FolderButton(string label,string id)
        {
            var button=new Button { Content=T(label) };
            AutomationProperties.SetAutomationId(button,id);
            button.Click+=(_,_)=>{ if (!busy) pending=ChooseFolderAsync(); };
            return button;
        }

        private async Task ChooseFolderAsync()
        {
            bool recheck=Preview!=null;
            busy=true;
            Update();
            try
            {
                if (await pickFolder() is not {} path || lifetime.IsCancellationRequested) return;
                Destination=path;
                folder.Text=Path.GetDirectoryName(path)!;
                ToolTipService.SetToolTip(folder,folder.Text);
                Edited();
            }
            catch(Exception ex)
            {
                Destination=null;
                folder.Text="";
                ToolTipService.SetToolTip(folder,null);
                if (!lifetime.IsCancellationRequested) ShowError(ex);
                return;
            }
            finally
            {
                busy=false;
                Update();
                FocusStep();
            }
            if (recheck) await CheckAsync();
        }

        private void ShowError(Exception ex)
        {
            Setup();
            if(ex is TemporaryDriveException && ex.Message is not (ProxyProfile.NoRoute or
                ProxyProfile.TgWsMissing or ProxyProfile.SystemMissing) && RestoreProblem.From(ex)?.Part==null)
            {
                retryPage=true;
                Dialog.Title=T("Telegram не ответил");
                Dialog.PrimaryButtonText=T("Проверить снова");
                Dialog.CloseButtonText=T("Назад");
                var body=new StackPanel {Width=340,Spacing=12};
                var caption=Columns(12,GridLength.Auto,Star);
                caption.Children.Add(new FontIcon {Glyph="\uE8B7",FontSize=17});
                Add(caption,SingleLine(Note(RestoreReport.CopyName(file),true)),1);
                body.Children.Add(caption);
                var hint=Note(T("Проверьте интернет и настройки прокси."));
                AutomationProperties.SetAutomationId(hint,"RestoreNetwork");
                AutomationProperties.SetLiveSetting(hint,AutomationLiveSetting.Assertive);
                body.Children.Add(hint);
                host.Content=body;
                return;
            }
            error.Text=DriveClient.Display(T(ErrorMessage(ex)));
            error.Visibility=Visibility.Visible;
        }

        private async Task CheckAsync()
        {
            if (busy || Destination is not {} path || !Key.Ready) return;
            busy=true;
            Edited();
            retryPage=false;
            Dialog.CloseButtonText=T("Отмена");
            Dialog.PrimaryButtonText=T("Проверяем…");
            try
            {
                var result=await check(Key,path,lifetime.Token);
                if (lifetime.IsCancellationRequested) return;
                if (!result.Valid) throw new InvalidDataException();
                Preview=result;
                if (result.Space.Ready) Review(result);
                else Shortage(result.Space);
            }
            catch(Exception ex)
            {
                if (!lifetime.IsCancellationRequested) ShowError(ex);
            }
            finally
            {
                busy=false;
                Update();
                FocusStep();
            }
        }
    }
}
