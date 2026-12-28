using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace TfsDesktop;

public sealed partial class MainWindow
{
    private readonly Dictionary<long,(string Identity,FileRules Rules,bool ReceiveSaved)> _connections=[];
    private FileRules SyncRules(long id)=>_connections.TryGetValue(id,out var connection)?connection.Rules:_automation.SyncRules;

    private sealed class RuleEditor
    {
        internal readonly StackPanel Panel=new(){Spacing=4};
        private readonly CheckBox scripts,programs,dots;
        private readonly CheckBox? databases;
        internal readonly TextBox Masks;

        internal RuleEditor(FileRules rules,bool backup)
        {
            CheckBox Option(string label,bool value)
            {
                var field=new CheckBox { Content=Note(T(label)),IsChecked=value };
                Panel.Children.Add(field);
                return field;
            }
            Panel.Children.Add(Note(T(backup ? "Для новых зашифрованных копий и расписаний." :
                "Для новых подключений. Участники чата смогут прочитать файлы.")));
            scripts=Option("Скрипты (.js, .ps1, .cmd)",rules.Scripts);
            programs=Option("Программы (.exe)",rules.Programs);
            dots=Option("Имена с точкой в начале (.gitignore)",rules.DotNames);
            if(backup)
                databases=Option("Базы данных (.db, .sqlite, .accdb)",rules.Databases);
            Panel.Children.Add(Note(T("Файлы .env и ключи выбираются отдельно для каждой папки и чата.")));
            var title=T("Исключить файлы и папки по имени");
            Panel.Children.Add(Note(title));
            Masks=new TextBox {PlaceholderText="*.log, cache, temp*",Text=rules.Masks,MaxLength=4160,
                FlowDirection=FlowDirection.LeftToRight};
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(Masks,title);
            Masks.RegisterPropertyChangedCallback(TextBox.TextProperty,(_,_)=>{
                if(Masks.Description==null || !Read().Valid(backup)) return;
                Masks.Description=null;
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(Masks,"");
            });
            Panel.Children.Add(Masks);
            Panel.Children.Add(Note(T("До 32 имён через запятую, каждое до 128 символов. Указывайте имена без путей. Звёздочка заменяет любые символы.")));
        }

        internal FileRules Read()=>new(scripts.IsChecked==true,programs.IsChecked==true,dots.IsChecked==true,
            databases?.IsChecked==true,false,Masks.Text.Trim());
    }

    private static void ShowSelection(StackPanel panel,FileRules rules)
    {
        if(rules.Expanded)
        {
            var names=new List<string>();
            if(rules.Scripts) names.Add(T("Скрипты (.js, .ps1, .cmd)"));
            if(rules.Programs) names.Add(T("Программы (.exe)"));
            if(rules.DotNames) names.Add(T("Имена с точкой в начале (.gitignore)"));
            panel.Children.Add(Note(T("В отправку включены дополнительные типы файлов."),true));
            panel.Children.Add(Note(string.Join(Environment.NewLine,names)));
        }
        ShowSecrets(panel,rules);
        if(rules.Exclude.Length>0) panel.Children.Add(Note(T("Исключения ({0})",rules.Exclude.Length)));
    }
}
