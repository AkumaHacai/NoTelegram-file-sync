using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace TfsDesktop;

public sealed partial class MainWindow
{
    private static string JobTime(DateTimeOffset time)=>time.ToLocalTime().ToString("g");
    private static string RetryLabel(DateTimeOffset time)=>T("Повтор запланирован на {0}",JobTime(time));
    private string DueText(DateTimeOffset due)=>due<=DateTimeOffset.UtcNow && _transfers.Active ?
        T("Ожидает завершения другой передачи."):NextLabel(due);

    private static string JobStatusText(JobStatus status)=>T(status switch
    {
        JobStatus.Completed=>"Готово", JobStatus.Interrupted=>"Прервано",
        JobStatus.Warning=>"Требует внимания",JobStatus.Cancelled=>"Отменено",
        JobStatus.Running=>"Выполняется",_=>"Ошибка"
    });

    private static string LastResult(JobRun run)=>T("Последний запуск — {0}. {1}",JobTime(run.Started),JobStatusText(run.Status));

    private static string ReasonText(JobReason reason)=>T(reason switch
    {
        JobReason.None=>"",
        JobReason.Offline=>"Telegram не ответил. Проверьте сеть и прокси.",
        JobReason.Connection=>"Не удалось восстановить выбранное подключение. Проверьте настройки прокси.",
        JobReason.Unconfirmed=>"Telegram не подтвердил отправку. При повторе NoTFS сначала сверит сообщения.",
        JobReason.Changed=>"Состав копии изменился или ключ не подходит. Проверьте папку и последнюю копию в чате.",
        JobReason.Replaced=>"Папка была заменена. Подключите её заново.",
        JobReason.Access=>"Проверьте доступ к папке и права отправки в чат.",
        JobReason.Missing=>"Папка или файл недоступны. Проверьте диск и путь.",
        JobReason.Storage=>"Не удалось сохранить состояние задания. Проверьте свободное место и доступ к профилю.",
        JobReason.Busy=>"Часть файлов занята другими программами.",
        JobReason.Skipped=>"Некоторые файлы не вошли в этот запуск.",
        JobReason.Conflict=>"Обнаружены разные версии. Проверьте файлы перед следующей синхронизацией.",
        JobReason.Verification=>"Восстановление не подтверждено. Сохраните ключ и проверьте копию вручную.",
        JobReason.Stopped=>"Задание остановлено до подтверждения результата.",
        JobReason.Export=>DatabaseSource.Failed,
        JobReason.Throttled=>"Telegram ограничил частоту запросов. Повторите позже.",
        JobReason.Space=>"Недостаточно места. Проверьте свободное место на диске с папкой и на системном диске.",
        JobReason.MassEdit=>"Изменились сразу 20 файлов или больше. Синхронизация приостановлена. Проверьте файлы перед отправкой.",
        _=>"Не удалось выполнить операцию. Повторите попытку."
    });

    private static string JobKindText(JobRun run)=>T(run.Binding.Kind switch
    {
        JobKind.Sync=>"Синхронизация",JobKind.Export=>DatabaseTitle,_=>"Резервная копия"
    });

    private static Grid HistoryRow(JobRun run)
    {
        var grid=new Grid{ColumnSpacing=12,Margin=new Thickness(0,6,0,6),HorizontalAlignment=HorizontalAlignment.Stretch};
        grid.ColumnDefinitions.Add(new ColumnDefinition{Width=GridLength.Auto});
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        var icon=new FontIcon{FontSize=17,Glyph=run.Status switch
        {
            JobStatus.Completed=>"\uE73E",JobStatus.Running=>"\uE895",JobStatus.Failed=>"\uE783",
            JobStatus.Warning=>"\uE7BA",_=>"\uE769"
        }};
        var text=new StackPanel{Spacing=3};
        string kind=JobKindText(run);
        string title=$"{JobStatusText(run.Status)}   {JobTime(run.Started)}";
        var label=Note($"{kind}   {run.Binding.Folder}");
        label.TextTrimming=TextTrimming.CharacterEllipsis;
        label.MaxLines=1;
        text.Children.Add(Note(title,true));
        text.Children.Add(label);
        Grid.SetColumn(text,1);
        grid.Children.Add(icon);
        grid.Children.Add(text);
        AutomationProperties.SetName(grid,title+" "+label.Text);
        return grid;
    }

    private StackPanel HistoryDetails(JobRun run,ScheduleItem? current)
    {
        var panel=new StackPanel{Spacing=5};
        var totals=run.Totals;
        var name=run.Binding.Saved?T("Избранное"):run.Binding.Destination;
        panel.Children.Add(Note($"{run.Binding.Folder}   /   {name}",true));
        string trigger=T(run.Start switch
        {
            JobStart.Manual=>"Вручную",JobStart.BusyFiles=>"Повтор для занятых файлов",
            JobStart.Interval when run.Binding.Kind==JobKind.Sync=>"Автоматически",
            JobStart.Interval=>"По интервалу",_=>"По расписанию"
        });
        panel.Children.Add(Note(trigger+(run.Retries>0?"   "+T("Повторов — {0}",run.Retries):"")));
        if(run.Previous!=JobReason.None && run.Previous!=run.Reason)
            panel.Children.Add(Note(T(run.Previous switch
            {
                JobReason.Offline or JobReason.Connection=>"При прошлой попытке не было связи с Telegram.",
                JobReason.Unconfirmed=>"При прошлой попытке Telegram не подтвердил отправку.",
                _=>"Прошлая попытка не завершилась."
            })));
        if(run.Due is {} due && run.Started-due>=TimeSpan.FromMinutes(1))
            panel.Children.Add(Note(T("Задание запущено с задержкой. Плановое время — {0}",JobTime(due))));
        if(run.Finished is {} finished && run.Status!=JobStatus.Interrupted)
            panel.Children.Add(Note(T("Завершено в {0}",JobTime(finished))));
        if(run.Reason!=JobReason.None) panel.Children.Add(Note(ReasonText(run.Reason),true));
        if(run.Status is JobStatus.Completed or JobStatus.Warning || totals!=new JobTotals())
        {
            panel.Children.Add(Note(run.Binding.Kind==JobKind.Sync ?
                T("Отправлено {0}, скачано {1}, конфликтов {2}, пропущено {3}.",totals.Sent,totals.Downloaded,totals.Conflicts,totals.Skipped):
                T("В копии файлов {0}, частей {1}, пропущено {2}.",totals.Sent,totals.Parts,totals.Skipped)));
            if(totals.Verified==true) panel.Children.Add(Note(T("Данные архива проверены.")));
        }
        if(run.Examples.Length>0)
        {
            string hint=T("Пропуски. Показано до {0} примеров.",JobRun.SampleLimit);
            var examples=new Expander{Header=Note(hint),HorizontalAlignment=HorizontalAlignment.Stretch,
                HorizontalContentAlignment=HorizontalAlignment.Stretch};
            examples.Expanding+=(_,_)=>examples.Content??=ExclusionPaths(run.Examples,hint);
            examples.SizeChanged+=(_,args)=>
            {
                if(examples.IsExpanded && args.NewSize.Height>args.PreviousSize.Height)
                    examples.StartBringIntoView(new BringIntoViewOptions{AnimationDesired=false});
            };
            panel.Children.Add(examples);
        }
        if(current!=null)
        {
            if(Paused(current))
            {
                string text=PauseReason(current);
                if(text!=ReasonText(run.Reason)) panel.Children.Add(Note(text));
            }
            else
            {
                if(run.RetryAt is {} retry && (current.Due==null || retry<current.Due))
                    panel.Children.Add(Note(RetryLabel(retry),true));
                if(current.Due is {} next) panel.Children.Add(Note(DueText(next)));
                else if(current.Backup==null) panel.Children.Add(Note(SyncFrequency()));
            }
        }
        if(run.Retries>=3 && run.Status==JobStatus.Failed && run.RetryAt==null)
            panel.Children.Add(Note(T("Автоматические повторы закончились.")));
        if(run.Retryable && current==null) panel.Children.Add(Note(T("Исходное задание отключено или изменилось.")));
        return panel;
    }

    private async Task ShowJobHistory(HashSet<string>? filter)
    {
        var history=_history;
        if(history==null) return;
        if(!history.Ready && !_transfers.Active)
        {
            // A lock or a full disk may have cleared since the write failed.
            // Try to retain the last durable receipt before offering reset.
            try { await history.Load(); UpdateScheduleClock(); }
            catch(JobHistoryException) { }
        }
        if(!history.Ready)
        {
            var warning=new StackPanel{Spacing=10};
            warning.Children.Add(Note(T(JobHistory.Unavailable)));
            warning.Children.Add(Note(T("Сброс удалит журнал и незавершённые повторы. Расписания и файлы сохранятся.")));
            var reset=FolderDialog(JobHistoryTitle,warning,"Сбросить историю");
            reset.DefaultButton=ContentDialogButton.Close;
            reset.IsPrimaryButtonEnabled=!_transfers.Active;
            if(await reset.ShowAsync()==ContentDialogResult.Primary && !_transfers.Active)
            {
                await history.Reset();
                UpdateScheduleClock();
            }
            return;
        }
        while(true)
        {
            var panel=new StackPanel{Spacing=9,MinWidth=Math.Clamp(PageRoot.ActualWidth-140,0,460)};
            var list=new ListView{MaxHeight=152,SelectionMode=ListViewSelectionMode.Single,
                HorizontalContentAlignment=HorizontalAlignment.Stretch};
            AutomationProperties.SetName(list,T(JobHistoryTitle));
            var mode=new ComboBox{HorizontalAlignment=HorizontalAlignment.Stretch,
                HorizontalContentAlignment=HorizontalAlignment.Stretch};
            mode.Items.Add(T("Все задания"));
            mode.Items.Add(T("Требует внимания"));
            if(filter!=null) mode.Items.Add(T("Выбранная папка"));
            mode.SelectedIndex=filter==null?0:2;
            AutomationProperties.SetName(mode,T("Показать задания"));
            var clear=new Button{Content=T("Очистить"),IsEnabled=!_transfers.Active && history.Items.Count>0};
            var toolbar=new Grid{ColumnSpacing=8};
            toolbar.ColumnDefinitions.Add(new ColumnDefinition());
            toolbar.ColumnDefinitions.Add(new ColumnDefinition{Width=GridLength.Auto});
            Grid.SetColumn(clear,1);
            toolbar.Children.Add(mode);
            toolbar.Children.Add(clear);
            panel.Children.Add(toolbar);
            panel.Children.Add(list);
            var details=new StackPanel();
            panel.Children.Add(details);
            var dialog=FolderDialog(JobHistoryTitle,panel,"Повторить");
            if(dialog.Content is ScrollViewer scroll)
                scroll.MaxHeight=Math.Clamp(PageRoot.ActualHeight-234,310,520);
            dialog.CloseButtonText=T("Закрыть");
            dialog.DefaultButton=ContentDialogButton.Close;
            JobRun? selected=null;
            bool clearing=false;
            void Select()
            {
                details.Children.Clear();
                selected=(list.SelectedItem as Grid)?.Tag as JobRun;
                var current=selected==null?null:CurrentJob(selected);
                dialog.IsPrimaryButtonEnabled=selected!=null && !_transfers.Active &&
                    CanRetry(selected,current,DateTimeOffset.UtcNow);
                dialog.SecondaryButtonText=selected?.Retryable==true?T("Завершить повторы"):"";
                dialog.IsSecondaryButtonEnabled=!_transfers.Active;
                if(selected!=null) details.Children.Add(HistoryDetails(selected,current));
                else details.Children.Add(Note(T("В этой группе пока нет запусков.")));
            }
            void Fill()
            {
                list.Items.Clear();
                foreach(var run in history.Items)
                {
                    if(mode.SelectedIndex==1 && run.Status is JobStatus.Completed or JobStatus.Running ||
                        mode.SelectedIndex==2 && filter?.Contains(run.Binding.Key)!=true) continue;
                    var row=HistoryRow(run);
                    row.Tag=run;
                    list.Items.Add(row);
                }
                list.Visibility=VisibleIf(list.Items.Count>0);
                if(list.Items.Count>0) list.SelectedIndex=0;
                Select();
            }
            Fill();
            list.SelectionChanged+=(_,_)=>Select();
            mode.SelectionChanged+=(_,_)=>Fill();
            clear.Click+=(_,_)=>{clearing=true;dialog.Hide();};
            var action=await dialog.ShowAsync();
            if(_transfers.Active) return;
            if(clearing)
            {
                var confirm=new StackPanel();
                confirm.Children.Add(Note(T("Удалить завершённые записи всех заданий? Незавершённые повторы сохранятся.")));
                var ask=FolderDialog(JobHistoryTitle,confirm,"Очистить");
                ask.DefaultButton=ContentDialogButton.Close;
                if(await ask.ShowAsync()==ContentDialogResult.Primary && !_transfers.Active) await history.Clear();
                continue;
            }
            if(selected==null) return;
            if(action==ContentDialogResult.Primary)
            {
                if(!RetryJob(selected,DateTimeOffset.UtcNow)) Notify(JobChanged,InfoBarSeverity.Warning);
            }
            else if(action==ContentDialogResult.Secondary && selected.Retryable)
            {
                var confirm=new StackPanel();
                confirm.Children.Add(Note(T("Завершить повторы этого запуска? Следующее задание по расписанию сохранится.")));
                var ask=FolderDialog(JobHistoryTitle,confirm,"Завершить повторы");
                ask.DefaultButton=ContentDialogButton.Close;
                if(await ask.ShowAsync()==ContentDialogResult.Primary && !_transfers.Active)
                {
                    await EndRetries(history,selected);
                }
                continue;
            }
            return;
        }
    }

    private async Task EndRetries(JobHistory history,JobRun run)
    {
        if(history!=_history || history.Last(run.Binding.Key)!=run) throw new InvalidOperationException(JobChanged);
        var changes=CurrentJob(run) is {Backup:null} item ? _watches.GetValueOrDefault(item.Target.Id)?.Changes : null;
        await history.Retire(run.Binding.Key);
        // Retiring a run cancels only its extra scan, never later saves.
        changes?.Reconciled();
        UpdateScheduleClock();
    }
}
