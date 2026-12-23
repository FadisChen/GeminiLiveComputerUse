using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using LiveAgent.Core.Agent;
using LiveAgent.Windows;

namespace LiveAgent.App;

/// <summary>
/// The one window of LiveAgent, at the bottom of the screen. Idle it is an ordinary window with the command line and the
/// last result; during a task <see cref="TaskOverlay"/> turns it into a line that lets clicks through and stays out of the pictures.
/// </summary>
public partial class HudWindow : Window
{
    private readonly KeyStore _keys = new(Path.Combine(Settings.Folder, "key.bin"));
    private readonly ObservableCollection<StepRecord> _steps = [];
    private CancellationTokenSource? _running;
    private TaskCompletionSource<bool>? _notice;
    private double _bottom = double.NaN;
    private bool _closing;
    private TalkKey? _talk;
    private TalkKeyWatch? _talkWatch;
    private Microphone? _microphone;
    private readonly System.Windows.Threading.DispatcherTimer _listening = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private long _heardSince;
    /// <summary>Set while a task can be added to: the frame and the line are on the screen.</summary>
    private Interjection? _interjection;
    private nint _typingFrom;

    public HudWindow()
    {
        InitializeComponent();
        Steps.ItemsSource = _steps;
        Execute.Checked += (_, _) => ShowMode();
        Execute.Unchecked += (_, _) => ShowMode();
        ShowMode();
        ShowKeyStatus();
        var saved = new Settings(); // starting a task says what is wrong with a broken file
        try { saved = Settings.Load(); }
        catch (CommandException) { }
        (saved.Voice switch { VoiceMode.Off => VoiceOff, VoiceMode.All => VoiceAll, _ => VoiceResult }).IsChecked = true;
        ImportantOnly.IsChecked = saved.Confirm == ConfirmMode.Important;
        Loaded += (_, _) =>
        {
            var area = SystemParameters.WorkArea;
            Left = area.Left + (area.Width - ActualWidth) / 2;
            _bottom = area.Bottom - 12;
            Top = _bottom - ActualHeight;
            Goal.Focus();
            ListenForTalkKey(saved);
        };
        _listening.Tick += (_, _) => ShowListening();
    }

    protected override void OnClosed(EventArgs e)
    {
        _talkWatch?.Dispose();
        StopListening(send: false);
        base.OnClosed(e);
    }

    // ---- speaking ---------------------------------------------------------------------------

    private void ListenForTalkKey(Settings settings)
    {
        try
        {
            _talk = new TalkKey(settings.TalkKeyCode());
            _talkWatch = new TalkKeyWatch(_talk, e => Dispatcher.BeginInvoke(() => OnTalk(e)));
            MicButton.ToolTip = $"按住說話（或按住 {settings.TalkKey}）";
        }
        catch (CommandException x) { _ = NoticeAsync("說話按鍵無法使用", x.Message); }
    }

    private void OnTalk(TalkEvent happened)
    {
        if (_running is not null) { OnTalkDuringTask(happened); return; }
        switch (happened)
        {
            case TalkEvent.Start: StartListening(); break;
            case TalkEvent.Tap:
                StopListening(send: false);
                TypeInstead();
                break;
            case TalkEvent.Send: StopListening(send: true); break;
        }
    }

    private bool Typing => SteerPanel.Visibility == Visibility.Visible;

    /// <summary>Speaking up during a task. The task holds still from the moment the key goes down.</summary>
    private void OnTalkDuringTask(TalkEvent happened)
    {
        if (_interjection is not { } interjection) return;
        switch (happened)
        {
            case TalkEvent.Start when !Typing:
                interjection.Begin();
                if (!Consent.MicrophoneGiven) { SetStatus("還沒同意麥克風告知：任務中請短按改用打字"); break; }
                Listen();
                break;
            case TalkEvent.Tap when Typing:
                CloseTyping(cancel: true);
                break;
            case TalkEvent.Tap:
                StopListening(send: false);
                OpenTyping();
                break;
            case TalkEvent.Send when !Typing:
                if (_microphone is null) interjection.Cancel();
                else StopListening(send: true);
                break;
        }
    }

    internal void OpenTyping()
    {
        _typingFrom = WindowsSetup.Foreground();
        Show(SteerPanel, true);
        SteerBox.Clear();
        UpdateLayout();
        Overlay.AllowFocus(Handle, true);
        WindowsSetup.BringToFront(Handle);
        Activate();
        SteerBox.Focus();
    }

    /// <summary>The window the user was in gets the focus back before the task goes on.</summary>
    internal void CloseTyping(bool cancel)
    {
        if (!Typing) return;
        Show(SteerPanel, false);
        Overlay.AllowFocus(Handle, false);
        if (_typingFrom != 0) WindowsSetup.BringToFront(_typingFrom);
        if (cancel) _interjection?.Cancel();
    }

    private void OnSteerKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        var text = SteerBox.Text.Trim();
        CloseTyping(cancel: text.Length == 0);
        if (text.Length > 0) _interjection?.Send(new Said(text, null));
    }

    private void StopSteering()
    {
        StopListening(send: false);
        CloseTyping(cancel: true);
        _interjection?.Cancel();
        _interjection = null;
        if (_talk is not null) _talk.Enabled = false;
    }

    private void TypeInstead()
    {
        WindowState = WindowState.Normal;
        WindowsSetup.BringToFront(Handle);
        Activate();
        Goal.Focus();
    }

    private void OnMicDown(object sender, MouseButtonEventArgs e) => StartListening();

    private void OnMicUp(object sender, MouseButtonEventArgs e)
    {
        if (_microphone is null) return;
        // A click is not an instruction.
        var held = Environment.TickCount64 - _heardSince >= 300;
        StopListening(send: held);
        if (!held) _ = NoticeAsync("按住才能說話", "按住麥克風鈕說出要做的事，說完放開。");
    }

    private async void StartListening()
    {
        if (_running is not null || _starting || _microphone is not null) return;
        try
        {
            CloseNotice(false);
            if (!Consent.MicrophoneGiven)
            {
                WindowState = WindowState.Normal;
                if (await NoticeAsync("麥克風告知", Consent.MicrophoneNotice + "\n\n是否同意？同意後請再按住一次。", question: true)) Consent.GiveMicrophone();
                return;
            }
            WindowState = WindowState.Normal;
            Listen();
        }
        catch (CommandException x) { _ = NoticeAsync("無法收音", x.Message); }
    }

    private void Listen()
    {
        try
        {
            _heardSince = Environment.TickCount64;
            // The level arrives on the recording thread.
            _microphone = new Microphone(level => Dispatcher.BeginInvoke(() => Level.Width = Math.Min(1, level * 2) * Math.Max(0, ((FrameworkElement)Level.Parent).ActualWidth - 2)));
        }
        catch (CommandException x) when (_interjection is not null)
        {
            SetStatus(x.Message);
            _interjection.Cancel();
            return;
        }
        if (_interjection is null) Show(ListenPanel, true);
        ShowListening();
        _listening.Start();
    }

    private void ShowListening()
    {
        var length = TimeSpan.FromMilliseconds(Environment.TickCount64 - _heardSince);
        ListenText.Text = $"● 收音中 {length.TotalSeconds:0.0} 秒，放開送出";
        if (_interjection is not null) SetStatus(ListenText.Text);
        if (length >= Microphone.Longest) StopListening(send: true);
    }

    private void StopListening(bool send)
    {
        if (_microphone is not { } microphone) return;
        _microphone = null;
        _listening.Stop();
        Show(ListenPanel, false);
        byte[] heard;
        try
        {
            using (microphone) heard = microphone.Stop();
        }
        catch (CommandException x)
        {
            if (_interjection is null) _ = NoticeAsync("無法收音", x.Message);
            else { SetStatus(x.Message); _interjection.Cancel(); }
            return;
        }
        if (!send) return;
        if (_interjection is { } interjection)
        {
            if (SpokenInput.Audible(heard)) interjection.Send(new Said(null, heard));
            else { interjection.Cancel(); SetStatus("沒有聽到聲音"); }
        }
        else if (!SpokenInput.Audible(heard)) _ = NoticeAsync("沒有聽到聲音", "請靠近麥克風，按住後再說一次。");
        else Start(heard);
    }

    public nint Handle => new WindowInteropHelper(this).EnsureHandle();

    // ---- what TaskOverlay drives ------------------------------------------------------------

    /// <summary>
    /// Out of the way of the model: the window the user had in front gets the focus back, and what is shown neither takes
    /// it again nor appears in the pictures. False when that cannot be had; the window stays minimized then.
    /// </summary>
    internal bool EnterTaskMode()
    {
        Show(Idle, false);
        Show(StatusRow, true);
        UpdateLayout();
        if (!Overlay.EnterTaskMode(Handle)) return false;
        Overlay.ShowWithoutFocus(Handle);
        return true;
    }

    internal void LeaveTaskMode()
    {
        StopSteering();
        Overlay.LeaveTaskMode(Handle);
        Show(Question, false);
        Show(StatusRow, false);
        Show(Idle, true);
    }

    internal void SetStatus(string text) => StatusText.Text = text.ReplaceLineEndings(" ");

    internal void Ask(string title, string text, string detail)
    {
        // One question at a time: while it is open the talk key does nothing.
        CloseTyping(cancel: true);
        if (_talk is not null) _talk.Enabled = false;
        QuestionTitle.Text = title;
        ActionText.Text = text;
        ReasonText.Text = detail;
        Asking(true);
    }

    internal void Answered()
    {
        Asking(false);
        if (_talk is not null) _talk.Enabled = _interjection is not null;
    }

    private void Asking(bool asking)
    {
        Show(Question, asking);
        Show(StatusRow, !asking);
        UpdateLayout();
        Overlay.LetClicksThrough(Handle, !asking);
    }

    // ---- the window -------------------------------------------------------------------------

    private static void Show(UIElement element, bool visible) => element.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>The bottom edge stays where it is, whatever appears above the command line.</summary>
    protected override void OnRenderSizeChanged(SizeChangedInfo info)
    {
        base.OnRenderSizeChanged(info);
        if (double.IsNaN(_bottom) || !info.HeightChanged || WindowState != WindowState.Normal) return;
        var area = SystemParameters.WorkArea;
        Top = Math.Max(area.Top, Math.Min(_bottom, area.Bottom) - info.NewSize.Height);
    }

    private void OnDrag(object sender, MouseButtonEventArgs e)
    {
        DragMove();
        _bottom = Top + ActualHeight;
    }

    private void OnMinimize(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void OnClose(object sender, RoutedEventArgs e) => Close();
    private void OnSettings(object sender, RoutedEventArgs e) => Show(SettingsPanel, SettingsPanel.Visibility != Visibility.Visible);
    private void OnShowSteps(object sender, RoutedEventArgs e) => Show(StepsScroll, ShowSteps.IsChecked == true);
    private void OnGoalChanged(object sender, TextChangedEventArgs e) => Show(Hint, Goal.Text.Length == 0);

    private void OnGoalKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        OnStart(sender, e);
    }

    private void ShowMode()
    {
        var execute = Execute.IsChecked == true;
        ModeText.Text = execute ? "● 會操作電腦" : "○ 試行";
        ModeText.Foreground = (System.Windows.Media.Brush)FindResource(execute ? "Amber" : "Dim");
    }

    private void ShowKeyStatus()
    {
        var fromVariable = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(KeyStore.Variable));
        KeyStatus.Text = fromVariable ? $"使用環境變數 {KeyStore.Variable}" : _keys.Load() is null ? "尚未設定" : "已加密儲存";
        KeyButton.IsEnabled = !fromVariable;
    }

    private void OnKey(object sender, RoutedEventArgs e) => AskForKey();

    private void AskForKey()
    {
        new KeyWindow(_keys) { Owner = this }.ShowDialog();
        ShowKeyStatus();
    }

    /// <summary>A message inside the HUD. With <paramref name="question"/> the user chooses; without it there is only "ok".</summary>
    private Task<bool> NoticeAsync(string title, string text, bool question = false)
    {
        _notice?.TrySetResult(false);
        _notice = new TaskCompletionSource<bool>();
        NoticeTitle.Text = title;
        NoticeText.Text = text;
        NoticeYes.Content = question ? "同意" : "知道了";
        Show(NoticeNo, question);
        Show(NoticePanel, true);
        return _notice.Task;
    }

    private void OnNoticeYes(object sender, RoutedEventArgs e) => CloseNotice(true);
    private void OnNoticeNo(object sender, RoutedEventArgs e) => CloseNotice(false);

    private void CloseNotice(bool yes)
    {
        Show(NoticePanel, false);
        _notice?.TrySetResult(yes);
        _notice = null;
    }

    // ---- a task -----------------------------------------------------------------------------

    /// <summary>The choice in the panel; remembered when it is not the saved one.</summary>
    private Settings LoadSettings()
    {
        var settings = Settings.Load();
        var voice = VoiceOff.IsChecked == true ? VoiceMode.Off : VoiceAll.IsChecked == true ? VoiceMode.All : VoiceMode.Result;
        var confirm = ImportantOnly.IsChecked == true ? ConfirmMode.Important : ConfirmMode.All;
        if (settings.Voice == voice && settings.Confirm == confirm) return settings;
        settings = settings with { Voice = voice, Confirm = confirm };
        settings.Save();
        return settings;
    }

    private void OnStart(object sender, RoutedEventArgs e) => Start(null);

    /// <summary>With <paramref name="speech"/> the goal is what was said; otherwise it is what is typed.</summary>
    private async void Start(byte[]? speech)
    {
        if (_running is not null || _starting) return;
        _starting = true;
        try { await RunAsync(speech); }
        catch (CommandException x) { _ = NoticeAsync("無法執行", x.Message); }
        // Whatever went wrong must end up in front of the user, not take the window down with it.
        catch (Exception x) { _ = NoticeAsync("任務已停止", "發生未預期的錯誤：" + x.Message); }
        finally { _starting = false; }
        if (_closing) Close();
    }

    private bool _starting;

    private async Task RunAsync(byte[]? speech)
    {
        CloseNotice(false);
        var goal = speech is null ? Goal.Text.Trim() : "";
        if (speech is null && goal.Length == 0) { Goal.Focus(); throw new CommandException("請輸入要完成的事。"); }
        if (!int.TryParse(MaxSteps.Text, out var maxSteps) || maxSteps < 1) { Show(SettingsPanel, true); MaxSteps.Focus(); throw new CommandException("詢問的步數必須是大於 0 的整數。"); }
        if (WindowsSetup.Locked()) throw new CommandException("電腦目前已鎖定，請解鎖後再執行。");
        if (_keys.Load() is null) AskForKey();
        if (_keys.Load() is not { } key) return;
        var settings = LoadSettings();
        if (!Consent.Given)
        {
            if (!await NoticeAsync("資料告知", Consent.Notice + "\n\n是否同意？", question: true)) return;
            Consent.Give();
        }

        using var stop = _running = new CancellationTokenSource();
        if (_talk is not null) _talk.Enabled = false;
        try
        {
            using var escape = new EscapeWatch(stop.Cancel);
            if (!escape.Active) throw new CommandException("無法啟用 Esc 停止功能，沒有開始。");
            _steps.Clear();
            Show(ResultPanel, false);
            Show(ShowSteps, false);
            Show(StepsScroll, false);
            Show(SettingsPanel, false);
            StepText.Text = "";
            ShowGoal(goal.Length > 0 ? goal : "（語音指令，辨識中）");
            SetStatus("準備中");
            using var overlay = new TaskOverlay(this);
            // Minimizing hands the focus back to the window the user had in front.
            WindowState = WindowState.Minimized;
            await Task.Delay(500);
            overlay.Show();
            var interjection = overlay.Visible ? new Interjection() : null;
            _interjection = interjection;
            if (_talk is not null) _talk.Enabled = interjection is not null;
            var request = new TaskRequest(goal, Execute.IsChecked == true, maxSteps, speech);
            // Off this thread: looking at the screen and at accessibility blocks.
            var final = await Task.Run(() => TaskRunner.RunAsync(request, key, settings, overlay, overlay.Status,
                s => Dispatcher.BeginInvoke(() => AddStep(s)),
                // Shown before it is spoken; the frame is for the work, which is over.
                o => Dispatcher.BeginInvoke(() => { overlay.Dispose(); ShowResult(o, !request.Execute); }), stop.Token,
                g => Dispatcher.BeginInvoke(() => { Goal.Text = g; ShowGoal(g); }),
                why => Dispatcher.BeginInvoke(() => ResultText.Text += "\n\n原因分析：" + why), interjection));
            ResultNumbers.Text = final.Numbers;
        }
        finally
        {
            _running = null;
            if (_talk is not null) _talk.Enabled = true;
            ShowKeyStatus();
            if (!_closing && WindowState == WindowState.Minimized) { WindowState = WindowState.Normal; Activate(); }
        }
    }

    private void ShowGoal(string goal) => GoalLine.Text = "目標：" + goal.ReplaceLineEndings(" ");

    private void AddStep(StepRecord step)
    {
        _steps.Add(step);
        StepText.Text = $"{step.Step:00}";
        ShowSteps.Content = $"步驟紀錄（{_steps.Count}）";
    }

    private void ShowResult(TaskOutcome outcome, bool dryRun)
    {
        ResultTitle.Text = (outcome.Result.Status == RunStatus.Done ? "✓ " : "✕ ") + (dryRun ? "試行" : "") + outcome.Title;
        ResultTitle.Foreground = (System.Windows.Media.Brush)FindResource(outcome.Result.Status == RunStatus.Done ? "Green" : "Red");
        ResultText.Text = outcome.Result.Summary;
        ResultNumbers.Text = outcome.Numbers;
        Show(ResultPanel, true);
        Show(ShowSteps, _steps.Count > 0);
        Show(StepsScroll, _steps.Count > 0 && ShowSteps.IsChecked == true);
        Goal.SelectAll();
        if (_closing) return;
        WindowState = WindowState.Normal;
        Activate();
        Goal.Focus();
    }

    /// <summary>A running task is stopped first; the window closes when it has ended.</summary>
    protected override void OnClosing(CancelEventArgs e)
    {
        if (_running is { } running)
        {
            e.Cancel = true;
            _closing = true;
            running.Cancel();
        }
        base.OnClosing(e);
    }
}
