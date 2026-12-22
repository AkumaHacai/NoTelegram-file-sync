using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace TfsDesktop;

public sealed partial class MainWindow
{
    private const string ReviewFilesTitle="Выбор файлов…";
    private const string ReviewSecrets="Файлы с возможными секретами";
    private const string ReviewScope="Запомнить выбор для этой папки, чата и режима";
    private const string ReviewNotice="Новые файлы с возможными секретами останутся на ПК до подтверждения.";
    private const string PlainWarning="Пароли и ключи в этих файлах смогут прочитать Telegram и участники чата. Для защиты содержимого используйте зашифрованную копию.";
    private const string BackupWarning="В этих файлах могут быть пароли и ключи. Прочитать их сможет тот, у кого есть копия и ключ восстановления.";
    private const string ReviewReset="Забыть выбор файлов для будущих подключений и копий";
    private readonly Dictionary<long,FileChoice> _reviewedSync=[];

    private static ListView ReviewList(string[] names,string title,bool select=false)
    {
        var list=new ListView {ItemsSource=names,FlowDirection=FlowDirection.LeftToRight,
            SelectionMode=select?ListViewSelectionMode.Multiple:ListViewSelectionMode.None,
            MaxHeight=168,HorizontalAlignment=HorizontalAlignment.Stretch};
        ScrollViewer.SetHorizontalScrollMode(list,ScrollMode.Enabled);
        ScrollViewer.SetHorizontalScrollBarVisibility(list,ScrollBarVisibility.Auto);
        AutomationProperties.SetName(list,title);
        return list;
    }

    private sealed class ReviewEditor
    {
        internal readonly StackPanel Panel=new(){Spacing=10};
        internal readonly CheckBox Dots=new(){Content=Note(T("Имена с точкой в начале (.gitignore)"))};
        internal readonly CheckBox Remember=new(){Content=Note(T(ReviewScope))};
        internal readonly ListView Files;
        internal readonly TextBlock Limit=Note(T("Выберите меньше файлов с секретами."),true);
        internal bool IncludeDots=>Dots.IsChecked==true;
        internal string[] Selected=>Files.SelectedItems.Cast<string>().ToArray();
        internal ReviewEditor(string path,string destination,FileReview review,bool dots,string[] approved,bool remember,bool backup,
            string[]? considered=null)
        {
            Panel.Children.Add(Note(destination,true));
            Panel.Children.Add(PathText(path));
            Dots.IsChecked=dots;
            if(review.Dots.Length!=0 || dots)
            {
                Panel.Children.Add(Dots);
                if(review.Dots.Length!=0)
                {
                    var title=T("Имена с точкой ({0})",review.Dots.Length);
                    Panel.Children.Add(new Expander{Header=Note(title),Content=ReviewList(review.Dots,title),
                        HorizontalAlignment=HorizontalAlignment.Stretch,HorizontalContentAlignment=HorizontalAlignment.Stretch});
                }
            }
            if(review.Secrets.Length==0 && review.Dots.Length==0 && !dots)
                Panel.Children.Add(Note(T("Файлов с точкой или возможными секретами не найдено.")));
            var items=review.Secrets;
            if(considered is {Length:>0})
            {
                var old=considered.ToHashSet(StringComparer.Ordinal);
                int added=items.Count(name=>!old.Contains(name));
                if(added>0)
                {
                    items=items.OrderBy(name=>old.Contains(name)).ToArray();
                    Panel.Children.Add(Note(T("Новые файлы в начале списка ({0}). Они пока не выбраны.",added),true));
                }
            }
            Files=ReviewList(items,T(ReviewSecrets),true);
            if(review.Secrets.Length!=0)
            {
                Panel.Children.Add(Note(T(ReviewSecrets),true));
                Panel.Children.Add(Note(T(backup ? "Отметьте файлы, которые хотите включить в зашифрованную копию." :
                    "Отметьте файлы, которые хотите отправить в чат без шифрования NoTFS.")));
                Panel.Children.Add(Files);
                if(review.Secrets.Any(FileReview.UnderDot))
                    Panel.Children.Add(Note(T("Для файлов внутри папки с точкой включите также имена с точкой.")));
                var known=approved.ToHashSet(StringComparer.Ordinal);
                foreach(var name in review.Secrets.Where(known.Contains)) Files.SelectedItems.Add(name);
            }
            Limit.Visibility=Visibility.Collapsed;
            Panel.Children.Add(Limit);
            Remember.IsChecked=remember;
            Panel.Children.Add(Remember);
            Panel.Children.Add(Note(T(ReviewNotice)));
        }

        internal void Validate(ContentDialog dialog)
        {
            void Update()
            {
                var files=Selected;
                bool tooMany=files.Length!=0 && !FileReview.ValidApprovals(files,true);
                Limit.Visibility=VisibleIf(tooMany);
                dialog.IsPrimaryButtonEnabled=!tooMany && (IncludeDots || !files.Any(FileReview.UnderDot));
            }
            Files.SelectionChanged+=(_,_)=>Update();
            Dots.Checked+=(_,_)=>Update();
            Dots.Unchecked+=(_,_)=>Update();
            Update();
        }
    }

    private ContentDialog SecretDialog(string path,Target target,string[] names,bool backup,CheckBox? remember=null,bool manual=false)
    {
        var panel=new StackPanel{Spacing=10};
        panel.Children.Add(Note(Destination(target),true));
        panel.Children.Add(PathText(path));
        panel.Children.Add(Note(T(backup?BackupWarning:PlainWarning),true));
        if(backup && names.Select(Path.GetFileName).Any(name=>name!=null && (!FileReview.EnvironmentName(name) ||
            Path.GetExtension(name).ToLowerInvariant() is ".key" or ".pem" or ".ppk" or ".pfx" or ".p12")))
            panel.Children.Add(Note(T("Старые версии NoTFS не смогут восстановить копию с этими файлами.")));
        panel.Children.Add(ReviewList(names,T(ReviewSecrets)));
        if(remember!=null) panel.Children.Add(remember);
        else if(!manual) panel.Children.Add(Note(T("Разрешение включает будущие изменения этих файлов в данном подключении или расписании.")));
        var dialog=FolderDialog(backup?"Включить выбранные файлы в копию?":"Отправить файлы с возможными секретами?",
            panel,backup?"Включить в копию":"Разрешить отправку");
        dialog.DefaultButton=ContentDialogButton.Close;
        return dialog;
    }

    private sealed record ReviewedFiles(FileRules Rules,FileChoice Choice,bool? Remember,string Profile,DriveClient Owner);

    private async Task<ReviewedFiles?> ReviewSelection(string path,Target target,FileRules defaults,bool backup,
        TransferJob? job=null,bool active=false,bool force=false)
    {
        var owner=Client;
        string profile=Profile;
        var token=job?.Token??default;
        using var root=CloudNative.LockRoot(path);
        string identity=CloudNative.RootIdentity(root);
        var scope=SelectionScope.Create(path,identity,target.Id,backup?SelectionMode.Backup:SelectionMode.Sync);
        var review=await owner.ReviewFolderAsync(path,target.Id,defaults,backup,token);
        var store=new FileChoices(PreferencesDirectory,profile);
        var saved=await store.Find(scope);
        if(owner!=_client || _session==null || profile!=Profile) throw new InvalidOperationException(AccessChanged);
        token.ThrowIfCancellationRequested();
        var prior=saved;
        if(active)
        {
            // A remembered preference must never silently expand a running job.
            var session=backup?null:_reviewedSync.GetValueOrDefault(target.Id);
            var known=session?.Scope==scope?session:saved;
            var approved=defaults.ApprovedSecrets;
            prior=new(scope,defaults.DotNames || known?.Dots!=null ? defaults.DotNames:null,
                known?.Considered.Union(approved,StringComparer.Ordinal).ToArray()??approved,approved);
        }
        bool dots=prior?.Dots??(review.Dots.Length!=0 && defaults.DotNames);
        string[] selected=prior?.Approved??[];
        bool? remember=null;
        if(force || review.NeedsReview(prior))
        {
            if(job!=null) await WaitForDialog(token);
            else Progress.Visibility=Visibility.Collapsed;
            var editor=new ReviewEditor(path,Destination(target),review,dots,selected,saved!=null,backup,prior?.Considered);
            var dialog=FolderDialog(ReviewFilesTitle,editor.Panel,"Далее");
            dialog.DefaultButton=ContentDialogButton.Close;
            editor.Validate(dialog);
            if(await dialog.ShowAsync()!=ContentDialogResult.Primary || !dialog.IsPrimaryButtonEnabled) return null;
            token.ThrowIfCancellationRequested();
            dots=editor.IncludeDots;
            selected=editor.Selected;
            remember=editor.Remember.IsChecked==true;
            if(selected.Length!=0 && await SecretDialog(path,target,selected,backup).ShowAsync()!=ContentDialogResult.Primary)
                return null;
            token.ThrowIfCancellationRequested();
        }
        var rules=review.Apply(defaults,dots,selected);
        var choice=new FileChoice(scope,review.Dots.Length!=0 || dots?dots:null,review.Secrets,rules.ApprovedSecrets);
        return new(rules,choice,remember,profile,owner);
    }

    private async Task CommitSelection(ReviewedFiles review)
    {
        if(review.Owner!=_client || _session==null || review.Profile!=Profile) throw new InvalidOperationException(AccessChanged);
        var scope=review.Choice.Scope;
        if(review.Remember is {} remember)
            await new FileChoices(PreferencesDirectory,review.Profile).Replace(scope,remember?review.Choice:null);
        if(scope.Mode==SelectionMode.Sync) _reviewedSync[scope.Chat]=review.Choice;
    }

    // Manually picked files are already an exact selection. A separate
    // confirmation is still required for each folder and destination.
    private async Task<bool> ConfirmManualSecrets(List<string> paths,Target target)
    {
        var owner=Client;
        string profile=Profile;
        var store=new FileChoices(PreferencesDirectory,profile);
        foreach(var group in paths.Where(p=>FileReview.ManualWarning(Path.GetFileName(p)))
            .GroupBy(p=>Path.GetDirectoryName(p)!,StringComparer.OrdinalIgnoreCase))
        {
            using var pin=CloudNative.LockRoot(group.Key);
            var scope=SelectionScope.Create(group.Key,CloudNative.RootIdentity(pin),target.Id,SelectionMode.Upload);
            var saved=await store.Find(scope);
            string[] names=group.Select(p=>Path.GetFileName(p)).Except(saved?.Approved??[],StringComparer.Ordinal).ToArray();
            if(names.Length==0) continue;
            var remember=names.All(FileReview.SecretLeaf)?new CheckBox{Content=Note(T(ReviewScope))}:null;
            var dialog=SecretDialog(group.Key,target,names,false,remember,manual:true);
            if(await dialog.ShowAsync()!=ContentDialogResult.Primary) return false;
            if(owner!=_client || _session==null || profile!=Profile || target!=_destination)
                throw new InvalidOperationException(AccessChanged);
            if(remember?.IsChecked==true)
            {
                string[] approved=[..names,..(saved?.Approved??[])];
                await store.Replace(scope,new(scope,null,approved,approved));
            }
        }
        return true;
    }

    private static void ShowSecrets(StackPanel panel,FileRules rules)
    {
        var files=rules.ApprovedSecrets;
        if(files.Length==0) return;
        string title=T("Разрешены файлы с возможными секретами ({0})",files.Length);
        panel.Children.Add(new Expander{Header=Note(title,true),Content=ReviewList(files,title),
            HorizontalAlignment=HorizontalAlignment.Stretch,HorizontalContentAlignment=HorizontalAlignment.Stretch});
    }
}
