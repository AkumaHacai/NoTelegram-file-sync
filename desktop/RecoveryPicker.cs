using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace TfsDesktop;

public sealed partial class MainWindow
{
    private sealed class RecoveryPicker
    {
        private readonly MainWindow owner;
        private readonly TreePlan[] plans;
        private readonly ComboBox author=new(){HorizontalAlignment=HorizontalAlignment.Stretch};
        internal readonly ComboBox Mode=new(){HorizontalAlignment=HorizontalAlignment.Stretch};
        internal readonly ListView Folders=new(){SelectionMode=ListViewSelectionMode.Multiple,MaxHeight=160};
        private readonly Button toggle=new(){Padding=new Thickness(10,4,10,4)};
        private readonly Button browse=new(){Content=T("Выбрать папку…")};
        private readonly TextBlock summary=Note("",true);
        internal string Summary=>summary.Text;
        private readonly TextBlock path=PathText("");
        internal readonly TextBlock Space=Note("");
        private readonly TextBlock details=Note("");
        private readonly TextBlock error=Note("",true);
        private RecoveryDestination? destination;
        private RecoveryFolder[] entries=[];
        private bool updating;
        internal ContentDialog Dialog {get;}

        internal RecoveryPicker(MainWindow owner,string source,TreePlan[] plans,long account,RecoveryDestination? last)
        {
            this.owner=owner;
            this.plans=plans;
            destination=last;
            var body=new StackPanel{Spacing=8};
            Dialog=owner.FolderDialog(TreeTitle,body,"Скачать");
            if(Dialog.Content is ScrollViewer scroll) scroll.MaxHeight=500;
            author.ItemsSource=plans.Select(p=>p.Author==account?T("Мои папки"):T("Автор {0}",p.Author)).ToArray();
            author.SelectedIndex=0;
            AutomationProperties.SetName(author,T("Чьи папки восстановить"));
            body.Children.Add(Note(source,true));
            if(plans.Length>1) body.Children.Add(author);
            else if(plans[0].Author!=account) body.Children.Add(Note(T("Автор {0}",plans[0].Author)));

            var header=new Grid{ColumnSpacing=6};
            header.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(1,GridUnitType.Star)});
            header.ColumnDefinitions.Add(new ColumnDefinition{Width=GridLength.Auto});
            summary.VerticalAlignment=VerticalAlignment.Center;
            header.Children.Add(summary);
            Grid.SetColumn(toggle,1);
            header.Children.Add(toggle);
            body.Children.Add(header);
            AutomationProperties.SetName(Folders,T("Папки для восстановления"));
            Folders.ItemTemplate=(DataTemplate)owner.PageRoot.Resources["RecoveryFolderRow"];
            Folders.ItemContainerStyle=(Style)owner.PageRoot.Resources["RecoveryFolderContainer"];
            AutomationProperties.SetLiveSetting(summary,Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
            body.Children.Add(Folders);
            Mode.ItemsSource=new[]{T("Скачать на компьютер"),T("Открывать по запросу")};
            Mode.SelectedIndex=0;
            AutomationProperties.SetName(Mode,T("Способ восстановления"));
            body.Children.Add(Mode);
            body.Children.Add(details);
            var location=new Grid{ColumnSpacing=6};
            location.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(1,GridUnitType.Star)});
            location.ColumnDefinitions.Add(new ColumnDefinition{Width=GridLength.Auto});
            var caption=Note(T("Куда сохранить"),true);
            caption.VerticalAlignment=VerticalAlignment.Center;
            location.Children.Add(caption);
            Grid.SetColumn(browse,1);
            location.Children.Add(browse);
            body.Children.Add(location);
            body.Children.Add(path);
            Space.FontSize=13;
            body.Children.Add(Space);
            body.Children.Add(error);
            AutomationProperties.SetLiveSetting(path,Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
            AutomationProperties.SetLiveSetting(error,Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Assertive);
            author.SelectionChanged+=(_,_)=>ListFolders();
            toggle.Click+=(_,_)=>
            {
                if(Folders.SelectedItems.Count==entries.Length) Folders.SelectedItems.Clear();
                else Folders.SelectAll();
            };
            Folders.SelectionChanged+=(_,_)=>Refresh();
            Mode.SelectionChanged+=(_,_)=>Refresh();
            browse.Click+=async (_,_)=>await Browse();
            Dialog.PrimaryButtonClick+=(_,args)=>
            {
                try
                {
                    var (plan,place,online)=Choice();
                    owner.CheckRecoveryPath(place,plan,online);
                }
                catch(Exception ex)
                {
                    args.Cancel=true;
                    ShowError(ErrorMessage(ex));
                }
            };
            ListFolders();
        }

        private void ListFolders()
        {
            if(author.SelectedIndex<0) return;
            updating=true;
            entries=RecoveryFolder.List(plans[author.SelectedIndex]);
            Folders.SelectedItems.Clear();
            Folders.ItemsSource=entries;
            toggle.Visibility=VisibleIf(entries.Length>1);
            if(entries.Length==1) Folders.SelectedIndex=0;
            updating=false;
            Refresh();
        }

        private IEnumerable<RecoveryFolder> Selected() => Folders.SelectedRanges
            .SelectMany(range=>Enumerable.Range(range.FirstIndex,checked((int)range.Length)))
            .Select(index=>entries[index]);

        internal (TreePlan Plan,RecoveryDestination Destination,bool Online) Choice()
        {
            if(destination==null || author.SelectedIndex<0 || Mode.SelectedIndex<0) throw new InvalidDataException();
            return (RecoveryFolder.Select(plans[author.SelectedIndex],Selected()),destination,Mode.SelectedIndex==1);
        }

        private void ShowError(string message)
        {
            error.Text=message;
            error.Visibility=VisibleIf(message.Length>0);
            if(message.Length>0) Dialog.IsPrimaryButtonEnabled=false;
        }

        private void Refresh()
        {
            if(updating) return;
            ShowError("");
            var selected=Selected().ToArray();
            toggle.Content=T(selected.Length==entries.Length?"Снять выделение":"Выбрать все");
            summary.Text=selected.Length==0?T("Выберите папки"):
                T("Выбрано папок {0} из {1}, файлов {2} ({3})",selected.Length,entries.Length,
                    selected.Sum(f=>f.Count),DriveFile.Bytes(selected.Sum(f=>f.Bytes)));
            bool online=Mode.SelectedIndex==1;
            details.Text=T(online?"На NTFS появится отдельная папка NoTFS. Чтобы скачивать файлы при открытии, оставьте NoTFS запущенным.":
                "NoTFS сохранит ваши файлы без перезаписи. Временные данные тоже попадут в выбранную папку.");
            Dialog.PrimaryButtonText=T(online?"Подключить":"Скачать");
            Dialog.IsPrimaryButtonEnabled=destination!=null && selected.Length>0 && browse.IsEnabled;
            path.Visibility=VisibleIf(destination!=null);
            Space.Visibility=VisibleIf(destination!=null);
            Space.Text="";
            if(destination==null) return;
            path.Text=destination.Folder;
            try
            {
                var volume=destination.Drive;
                string free=DriveFile.Bytes(volume.AvailableFreeSpace);
                Space.Text=online || selected.Length==0 ? T("Свободно {0}",free) :
                    T("Свободно {0}. Для новой копии с временными файлами нужно около {1}.",
                        free,DriveFile.Bytes(RecoveryFolder.Estimate(selected)));
                if(online && volume.DriveFormat!="NTFS")
                    ShowError(T("Для открытия по запросу выберите папку на NTFS."));
                else if(!online && volume.DriveFormat is not ("NTFS" or "ReFS"))
                    ShowError(T("Выберите NTFS или ReFS, чтобы Windows могла отметить источник файлов."));
            }
            catch {ShowError(T("Папка или диск изменились. Выберите папку заново."));}
        }

        private async Task Browse()
        {
            browse.IsEnabled=false;
            Dialog.IsPrimaryButtonEnabled=false;
            string? failure=null;
            try
            {
                if(await owner.PickFolderAsync() is {} folder) destination=RecoveryDestination.Capture(folder);
            }
            catch(Exception ex){destination=null;failure=ErrorMessage(ex);}
            finally
            {
                browse.IsEnabled=true;
                Refresh();
                if(failure!=null) ShowError(failure);
            }
        }
    }
}
