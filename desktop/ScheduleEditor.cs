using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace TfsDesktop;

public sealed partial class MainWindow
{
    private const string ScheduleTitle="Расписание";
    private const string CalendarNote="Задания выполняются после входа в Telegram, пока открыт NoTFS. Если вы пропустили несколько запусков, NoTFS выполнит задание один раз.";
    private const string CalendarSyncNote="Папка подключится при следующем входе. Участники чата увидят файлы и пути.";
    private const string SyncResumeNote="При следующем входе NoTFS подключит эту папку автоматически.";
    private const string DayNames="Пн Вт Ср Чт Пт Сб Вс";
    private const string PlanAction="Запланировать";

    private static string CalendarLabel(WeeklySchedule calendar)
    {
        var days=T(DayNames).Split(' ');
        var label=calendar.Days==WeeklySchedule.EveryDay ? T("Ежедневно") :
            string.Join(Locale.Current==2?"، ":", ",days.Where((_,i)=>(calendar.Days & (1<<i))!=0));
        return $"{label}  {calendar.Minute/60:00}:{calendar.Minute%60:00}";
    }

    private static string NextLabel(DateTimeOffset due)
    {
        var local=due.ToLocalTime();
        return due<=DateTimeOffset.UtcNow ? T("Ожидает запуска") :
            T("Следующий запуск — {0}",$"{local:d}  {local:HH:mm}");
    }

    // Both confirmation dialogs and the schedule list use the same editor.
    // Positive choices are elapsed hours. Calendar choices are local wall time.
    private sealed class ScheduleEditor
    {
        private const int Daily=-1,SelectedDays=-2;
        internal readonly StackPanel Panel=new(){Spacing=8};
        internal readonly ComboBox Frequency=new(){Header=T(ScheduleTitle),HorizontalAlignment=HorizontalAlignment.Stretch};
        internal readonly TimePicker Clock=new(){Header=T("Местное время"),ClockIdentifier="24HourClock",
            HorizontalAlignment=HorizontalAlignment.Stretch};
        internal readonly ToggleButton[] Days=new ToggleButton[7];
        private readonly Grid _week=new(){ColumnSpacing=4};
        private readonly TextBlock _next=Note("",true);
        private readonly List<int> _values=[];
        private int Choice=>Frequency.SelectedIndex<0 ? 0 : _values[Frequency.SelectedIndex];
        internal bool Timed=>Choice is Daily or SelectedDays;
        internal int Hours=>Math.Max(0,Choice);
        internal bool Ready=>Frequency.SelectedIndex>=0 && (!Timed || Calendar is {Valid:true});
        internal event Action? Changed;

        internal WeeklySchedule? Calendar
        {
            get
            {
                if(!Timed || Clock.SelectedTime is not {} time) return null;
                int days=0;
                for(int i=0;i<Days.Length;i++)
                    if(Choice==Daily || Days[i].IsChecked==true) days|=1<<i;
                return new((int)time.TotalMinutes,days);
            }
        }

        internal ScheduleEditor(bool backup,bool editing=false,WeeklySchedule? current=null,int hours=0,
            bool startScheduled=false)
        {
            void Add(int choice,string label) { _values.Add(choice); Frequency.Items.Add(label); }
            if(!editing) Add(0,T(backup?"Однократно":"По общим настройкам"));
            Add(Daily,T("Ежедневно"));
            Add(SelectedDays,T("По дням недели"));
            if(backup)
                foreach(int h in BackupRule.Periods.Where(h=>h>0)) Add(h,T("Каждые {0} ч",h));
            int selected=current!=null ? current.Days==WeeklySchedule.EveryDay ? Daily : SelectedDays :
                hours>0 ? hours : editing || startScheduled ? Daily : 0;
            Frequency.SelectedIndex=_values.IndexOf(selected);
            Clock.Time=TimeSpan.FromMinutes(current?.Minute??(backup?21:9)*60);
            var names=T(DayNames).Split(' ');
            for(int i=0;i<7;i++)
            {
                var button=Days[i]=new ToggleButton{Content=names[i],MinWidth=0,MinHeight=36,
                    Padding=new Thickness(2,4,2,4),HorizontalAlignment=HorizontalAlignment.Stretch,
                    IsChecked=((current?.Days??31) & (1<<i))!=0};
                var name=CultureInfo.CurrentCulture.DateTimeFormat.GetDayName((DayOfWeek)((i+1)%7));
                AutomationProperties.SetName(button,name);
                ToolTipService.SetToolTip(button,name);
                _week.ColumnDefinitions.Add(new ColumnDefinition());
                Grid.SetColumn(button,i);
                _week.Children.Add(button);
                button.Checked+=(_,_)=>Refresh();
                button.Unchecked+=(_,_)=>Refresh();
            }
            Panel.Children.Add(Frequency);
            Panel.Children.Add(_week);
            Panel.Children.Add(Clock);
            Panel.Children.Add(_next);
            Frequency.SelectionChanged+=(_,_)=>Refresh();
            Clock.SelectedTimeChanged+=(_,_)=>Refresh();
            Refresh();
        }

        private void Refresh()
        {
            _week.Visibility=VisibleIf(Choice==SelectedDays);
            Clock.Visibility=_next.Visibility=VisibleIf(Timed);
            _next.Text=Calendar switch
            {
                {Days:0}=>T("Выберите хотя бы один день недели."),
                {Valid:true} calendar=>NextLabel(calendar.Next(DateTimeOffset.UtcNow)),
                _=>T("Выберите время запуска.")
            };
            Changed?.Invoke();
        }
    }
}
