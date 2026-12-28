using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace TfsDesktop;

public sealed partial class MainWindow
{
    private static string JobTime(DateTimeOffset time)=>DisplayTime.Full(time);
    private static string RetryLabel(DateTimeOffset time)=>T("Повтор запланирован на {0}",JobTime(time));
    private string DueText(DateTimeOffset due)=>due<=DateTimeOffset.UtcNow && _transfers.Active ?
        T("Ожидает завершения другой передачи."):NextLabel(due);

    private static string JobStatusText(JobStatus status)=>T(status switch
    {
        JobStatus.Completed=>"Готово", JobStatus.Interrupted=>"Прервано",
        JobStatus.Warning=>"Требует внимания",JobStatus.Cancelled=>"Отменено",
        JobStatus.Running=>"Выполняется",_=>"Ошибка"
    });

    private static string LastResult(JobRun run)=>T("Последний запуск в {0}. {1}",JobTime(run.Started),JobStatusText(run.Status));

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

    private static Grid HistoryRow(JobRun run,string? path=null)
    {
        var grid=new Grid{ColumnSpacing=11,Padding=new Thickness(0,10,0,10),
            HorizontalAlignment=HorizontalAlignment.Stretch,RowSpacing=4};
        grid.ColumnDefinitions.Add(new ColumnDefinition{Width=GridLength.Auto});
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition{Width=GridLength.Auto,MaxWidth=156});
        grid.ColumnDefinitions.Add(new ColumnDefinition{Width=GridLength.Auto});
        grid.RowDefinitions.Add(new RowDefinition{Height=GridLength.Auto});
        grid.RowDefinitions.Add(new RowDefinition{Height=GridLength.Auto});
        void Add(FrameworkElement element,int col,int row,int span=1)
        {
            Grid.SetColumn(element,col);
            Grid.SetRow(element,row);
            Grid.SetRowSpan(element,span);
            grid.Children.Add(element);
        }
        var icon=new FontIcon{FontSize=17,Glyph=run.Status switch
        {
            JobStatus.Completed=>"\uE73E",JobStatus.Running=>"\uE895",JobStatus.Failed=>"\uE783",
            JobStatus.Warning=>"\uE7BA",_=>"\uE769"
        }};
        string kind=JobKindText(run);
        string source=path??run.Binding.Folder;
        string state=run is {Reason:JobReason.Busy,Status:JobStatus.Warning} ? T("Файл занят") : JobStatusText(run.Status);
        var folder=SecondaryText(source);
        folder.MaxLines=1;
        folder.TextTrimming=TextTrimming.CharacterEllipsis;
        folder.FlowDirection=FlowDirection.LeftToRight;
        folder.TextReadingOrder=TextReadingOrder.UseFlowDirection;
        ToolTipService.SetToolTip(folder,source);
        var stamp=SecondaryText(DisplayTime.Short(run.Started));
        stamp.HorizontalAlignment=HorizontalAlignment.Right;
        ToolTipService.SetToolTip(stamp,JobTime(run.Started));
        var status=SecondaryText(state);
        status.HorizontalAlignment=HorizontalAlignment.Right;
        Add(icon,0,0,2);
        Add(Note(kind,true),1,0);
        Add(folder,1,1);
        Add(stamp,2,0);
        Add(status,2,1);
        Add(new FontIcon{Glyph=Locale.Current==2?"\uE76B":"\uE76C",FontSize=11},3,0,2);
        AutomationProperties.SetName(grid,string.Join(", ",kind,source,JobTime(run.Started),state));
        return grid;
    }

    private StackPanel HistoryDetails(JobRun run,ScheduleItem? current)
    {
        var panel=new StackPanel{Spacing=5};
        var totals=run.Totals;
        var name=run.Binding.Saved?T("Избранное"):run.Binding.Destination;
        panel.Children.Add(DialogRow("\uE8B7",run.Binding.Kind==JobKind.Export?run.Binding.Folder:current?.Source??run.Binding.Folder,path:true));
        panel.Children.Add(DialogRow("\uE716",name));
        panel.Children.Add(Note(T("Начало в {0}",JobTime(run.Started))));
        string trigger=T(run.Start switch
        {
            JobStart.Manual=>"Вручную",JobStart.BusyFiles=>"Повтор для занятых файлов",
            JobStart.Interval when run.Binding.Kind==JobKind.Sync=>"Автоматически",
            JobStart.Interval=>"По интервалу",_=>"По расписанию"
        });
        panel.Children.Add(Note(trigger));
        if(run.Retries>0) panel.Children.Add(Note(T("Повторных попыток {0}",run.Retries)));
        if(run.Previous!=JobReason.None && run.Previous!=run.Reason)
            panel.Children.Add(Note(T(run.Previous switch
            {
                JobReason.Offline or JobReason.Connection=>"При прошлой попытке не было связи с Telegram.",
                JobReason.Unconfirmed=>"При прошлой попытке Telegram не подтвердил отправку.",
                _=>"Прошлая попытка не завершилась."
            })));
        if(run.Due is {} due && run.Started-due>=TimeSpan.FromMinutes(1))
            panel.Children.Add(Note(T("Запланировано на {0}",JobTime(due))));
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
            var panel=new StackPanel{Spacing=8};
            var dialog=QuestionDialog(JobHistoryTitle,panel,"",378);
            dialog.CloseButtonText=T("Закрыть");
            var list=new ListView{MaxHeight=324,SelectionMode=ListViewSelectionMode.None,IsItemClickEnabled=true};
            AutomationProperties.SetAutomationId(list,"JobHistoryList");
            AutomationProperties.SetName(list,T(JobHistoryTitle));
            var empty=Note(T("В этой группе пока нет запусков."));
            var details=new StackPanel{Visibility=Visibility.Collapsed};
            panel.Children.Add(list);
            panel.Children.Add(empty);
            panel.Children.Add(details);
            var menu=new MenuFlyout();
            var options=new Button{Content=new FontIcon{Glyph="\uE712",FontSize=16},Flyout=menu,
                Style=(Style)Application.Current.Resources["SubtleButtonStyle"]};
            AutomationProperties.SetName(options,T("Показать задания"));
            var heading=new Grid{Width=((ScrollViewer)dialog.Content).Width,ColumnSpacing=8};
            heading.ColumnDefinitions.Add(new ColumnDefinition());
            heading.ColumnDefinitions.Add(new ColumnDefinition{Width=GridLength.Auto});
            var title=Note(T(JobHistoryTitle),true);
            title.FontSize=20;
            title.VerticalAlignment=VerticalAlignment.Center;
            heading.Children.Add(title);
            Grid.SetColumn(options,1);
            heading.Children.Add(options);
            dialog.Title=heading;
            JobRun? selected=null;
            bool clearing=false;
            int mode=filter==null?0:2;

            void Fill()
            {
                list.Items.Clear();
                var sources=new Dictionary<string,string>();
                foreach(var item in Schedules())
                    if(Binding(item) is {Kind:not JobKind.Export} binding) sources.TryAdd(binding.Key,item.Source);
                foreach(var run in history.Items)
                {
                    if(mode==1 && run.Status is JobStatus.Completed or JobStatus.Running ||
                        mode==2 && filter?.Contains(run.Binding.Key)!=true) continue;
                    var row=HistoryRow(run,sources.GetValueOrDefault(run.Binding.Key));
                    row.Tag=run;
                    var entry=new ListViewItem{Content=row,Tag=run,Padding=new Thickness(4,0,4,0),
                        HorizontalContentAlignment=HorizontalAlignment.Stretch};
                    AutomationProperties.SetName(entry,AutomationProperties.GetName(row));
                    list.Items.Add(entry);
                }
                empty.Visibility=VisibleIf(list.Items.Count==0);
                list.Visibility=VisibleIf(list.Items.Count!=0);
            }
            void FilterOption(string label,int index)
            {
                var choice=new RadioMenuFlyoutItem{Text=T(label),IsChecked=mode==index};
                choice.Click+=(_,_)=>{mode=index; Fill();};
                menu.Items.Add(choice);
            }
            FilterOption("Все задания",0);
            FilterOption("Требует внимания",1);
            if(filter!=null) FilterOption("Выбранная папка",2);
            menu.Items.Add(new MenuFlyoutSeparator());
            var clear=new MenuFlyoutItem{Text=T("Очистить"),IsEnabled=!_transfers.Active && history.Items.Count>0};
            clear.Click+=(_,_)=>{clearing=true;dialog.Hide();};
            menu.Items.Add(clear);
            Fill();
            list.ItemClick+=(_,args)=>
            {
                if(args.ClickedItem is not FrameworkElement {Tag:JobRun run}) return;
                selected=run;
                var current=CurrentJob(run);
                list.Visibility=options.Visibility=Visibility.Collapsed;
                title.Text=JobKindText(run);
                details.Children.Clear();
                details.Children.Add(HistoryDetails(run,current));
                details.Visibility=Visibility.Visible;
                dialog.PrimaryButtonText=CanRetry(run,current,DateTimeOffset.UtcNow)?T("Повторить"):"";
                dialog.IsPrimaryButtonEnabled=!_transfers.Active;
                dialog.SecondaryButtonText=run.Retryable?T("Завершить повторы"):"";
                dialog.IsSecondaryButtonEnabled=!_transfers.Active;
                dialog.CloseButtonText=T("Назад");
                ((ScrollViewer)dialog.Content).ChangeView(null,0,null,true);
            };
            dialog.CloseButtonClick+=(_,args)=>
            {
                if(selected==null) return;
                args.Cancel=true;
                var previous=selected;
                selected=null;
                details.Visibility=Visibility.Collapsed;
                title.Text=T(JobHistoryTitle);
                list.Visibility=options.Visibility=Visibility.Visible;
                dialog.PrimaryButtonText=dialog.SecondaryButtonText="";
                dialog.CloseButtonText=T("Закрыть");
                var item=list.Items.OfType<ListViewItem>().First(i=>ReferenceEquals(i.Tag,previous));
                list.ScrollIntoView(item);
                item.Focus(FocusState.Programmatic);
            };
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
