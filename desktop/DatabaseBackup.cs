using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace TfsDesktop;

public sealed partial class MainWindow
{
    private const string DatabaseTitle="Экспорт базы данных";
    private async Task<string?> PickDatabaseFile(params string[] types)
    {
        var picker=new FileOpenPicker();
        foreach(var type in types) picker.FileTypeFilter.Add(type);
        InitializeWithWindow.Initialize(picker,WindowNative.GetWindowHandle(this));
        return (await picker.PickSingleFileAsync())?.Path;
    }

    private Task CreateDatabaseBackup()=>CreateDatabaseBackup(null);

    private async Task CreateDatabaseBackup(Target? selected)
    {
        Progress.Visibility=Visibility.Collapsed;
        var body=new StackPanel{Spacing=8};
        var engine=new ComboBox{ItemsSource=new[]{"PostgreSQL","MySQL","MariaDB","SQL Server"},SelectedIndex=0,
            HorizontalAlignment=HorizontalAlignment.Stretch};
        body.Children.Add(engine);
        var name=new TextBox{Header=T("Имя базы"),MaxLength=128};
        var endpoint=new TextBox{MaxLength=110};
        var user=new TextBox{Header=T("Имя пользователя базы"),MaxLength=128};
        var fields=new Grid{ColumnSpacing=8};
        fields.ColumnDefinitions.Add(new ColumnDefinition());
        fields.ColumnDefinitions.Add(new ColumnDefinition());
        fields.Children.Add(endpoint);
        Grid.SetColumn(user,1);
        fields.Children.Add(user);
        body.Children.Add(name);
        body.Children.Add(fields);
        var options=new StackPanel{Spacing=8};
        body.Children.Add(options);
        var dialog=FolderDialog(DatabaseTitle,body,"Далее");
        string? tool=null,defaults=null;
        void Ready()=>dialog.IsPrimaryButtonEnabled=tool!=null && name.Text.Trim()!="" && endpoint.Text.Trim()!="" &&
            (engine.SelectedIndex==3 || user.Text.Trim()!="");
        void ChangeEngine()
        {
            int index=engine.SelectedIndex;
            tool=defaults=null;
            options.Children.Clear();
            endpoint.Header=T(index==3?"Экземпляр SQL Server":"Порт на этом ПК");
            endpoint.Text=index switch {0=>"5432",3=>@"(localdb)\MSSQLLocalDB",_=>"3306"};
            user.Visibility=VisibleIf(index!=3);
            Grid.SetColumnSpan(endpoint,index==3?2:1);
            user.Text=index==0?"postgres":"";
            options.Children.Add(Note(T(index switch
            {
                0=>"Используется файл pgpass.conf текущего пользователя.",
                3=>"Используется учётная запись Windows. Серверу нужна запись во временную папку.",
                _=>"Согласованный снимок доступен для InnoDB. Не меняйте структуру таблиц во время экспорта."
            })));
            var exe=DatabaseSource.Tools[index];
            AddPathPicker(options,T("Выбрать {0}…",exe),async ()=>
            {
                var path=await PickDatabaseFile(".exe");
                if(path!=null && !exe.Equals(Path.GetFileName(path),StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException(DatabaseSource.Invalid);
                return path;
            },p=>{tool=p;Ready();});
            if(index is 1 or 2) AddPathPicker(options,"Файл клиента INI или CNF (необязательно)…",
                ()=>PickDatabaseFile(".ini",".cnf"),p=>defaults=p);
            Ready();
        }
        engine.SelectionChanged+=(_,_)=>ChangeEngine();
        foreach(var box in new[]{name,endpoint,user}) box.TextChanged+=(_,_)=>Ready();
        ChangeEngine();
        if(await dialog.ShowAsync()!=ContentDialogResult.Primary || tool==null) return;
        var values=(name.Text.Trim(),endpoint.Text.Trim(),user.Text.Trim());
        var db=await Task.Run(()=>DatabaseSource.Select(tool,values.Item1,values.Item2,values.Item3,defaults));
        if((selected??await ChooseStorage(db.Label,backup:true)) is not {} target) return;
        UseStorage(target);
        var description=Destination(target);
        Schedule(target,WithName(DatabaseTitle,db.Name),async job=>
        {
            using var stage=new BackupStage(CloudRoots().Concat(_folders.Values));
            job.Report(T(DatabaseTitle));
            await db.Export(stage.Path,job.Token);
            await PrepareBackup(stage.Path,target,description,job,database:db);
        });
    }
}
