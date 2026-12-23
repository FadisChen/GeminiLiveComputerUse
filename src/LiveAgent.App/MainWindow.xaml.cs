using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using LiveAgent.Core.Agent;
using LiveAgent.Windows;

namespace LiveAgent.App;

public partial class MainWindow : Window
{
    private readonly KeyStore _keys = new(Path.Combine(Settings.Folder, "key.bin"));
    private readonly ObservableCollection<StepRecord> _steps = [];
    private CancellationTokenSource? _running;
    private bool _closing;

    public MainWindow()
    {
        InitializeComponent();
        Steps.ItemsSource = _steps;
        ShowKeyStatus();
        try
        {
            var saved = Settings.Load();
            Voice.SelectedIndex = (int)saved.Voice;
            ImportantOnly.IsChecked = saved.Confirm == ConfirmMode.Important;
        }
        catch (CommandException) { Voice.SelectedIndex = (int)VoiceMode.Result; } // starting a task says what is wrong with the file
        Goal.Focus();
    }

    /// <summary>The choice in the window; remembered when it is not the saved one.</summary>
    private Settings LoadSettings()
    {
        var settings = Settings.Load();
        var voice = (VoiceMode)Voice.SelectedIndex;
        var confirm = ImportantOnly.IsChecked == true ? ConfirmMode.Important : ConfirmMode.All;
        if (settings.Voice == voice && settings.Confirm == confirm) return settings;
        settings = settings with { Voice = voice, Confirm = confirm };
        settings.Save();
        return settings;
    }

    private void ShowResult(TaskOutcome outcome, bool dryRun)
    {
        ResultTitle.Text = (dryRun ? "試行" : "") + outcome.Title;
        ResultText.Text = outcome.Result.Summary;
        ResultNumbers.Text = outcome.Numbers;
        ResultPanel.Visibility = Visibility.Visible;
        if (!_closing) { WindowState = WindowState.Normal; Activate(); }
    }

    private void ShowKeyStatus()
    {
        var fromVariable = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(KeyStore.Variable));
        KeyStatus.Text = fromVariable ? $"使用環境變數 {KeyStore.Variable}" : _keys.Load() is null ? "尚未設定 API Key" : "API Key 已加密儲存";
        KeyButton.IsEnabled = !fromVariable;
    }

    private void OnKey(object sender, RoutedEventArgs e) => AskForKey();

    private void AskForKey()
    {
        new KeyWindow(_keys) { Owner = this }.ShowDialog();
        ShowKeyStatus();
    }

    private async void OnStart(object sender, RoutedEventArgs e)
    {
        try { await RunAsync(); }
        catch (CommandException x) { Tell(x.Message); }
        // Whatever went wrong must end up in front of the user, not take the window down with it.
        catch (Exception x) { Tell("發生未預期的錯誤，任務已停止：" + x.Message); }
        if (_closing) Close();
    }

    private void Tell(string text)
    {
        if (!_closing) MessageBox.Show(this, text, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private async Task RunAsync()
    {
        var goal = Goal.Text.Trim();
        if (goal.Length == 0) { Goal.Focus(); throw new CommandException("請輸入要完成的事。"); }
        if (!int.TryParse(MaxSteps.Text, out var maxSteps) || maxSteps < 1) { MaxSteps.Focus(); throw new CommandException("詢問的步數必須是大於 0 的整數。"); }
        if (WindowsSetup.Locked()) throw new CommandException("電腦目前已鎖定，請解鎖後再執行。");
        if (_keys.Load() is null) AskForKey();
        if (_keys.Load() is not { } key) return;
        var settings = LoadSettings();
        if (!Consent.Given)
        {
            if (MessageBox.Show(this, Consent.Notice + "\n\n是否同意？", "資料告知", MessageBoxButton.YesNo, MessageBoxImage.Information, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            Consent.Give();
        }

        using var stop = _running = new CancellationTokenSource();
        try
        {
            using var escape = new EscapeWatch(stop.Cancel);
            if (!escape.Active) throw new CommandException("無法啟用 Esc 停止功能，沒有開始。");
            _steps.Clear();
            ResultPanel.Visibility = Visibility.Collapsed;
            Inputs.IsEnabled = KeyButton.IsEnabled = false;
            using var overlay = new TaskOverlay();
            // Out of the picture, and the window the user had in front gets the focus back.
            WindowState = WindowState.Minimized;
            await Task.Delay(500);
            overlay.Show();
            var request = new TaskRequest(goal, Execute.IsChecked == true, maxSteps);
            // Off this thread: looking at the screen and at accessibility blocks.
            var final = await Task.Run(() => TaskRunner.RunAsync(request, key, settings, overlay, overlay.Status,
                s => Dispatcher.BeginInvoke(() => _steps.Add(s)),
                // Shown before it is spoken; the bar and the frame are for the work, which is over.
                o => Dispatcher.BeginInvoke(() => { overlay.Dispose(); ShowResult(o, !request.Execute); }), stop.Token));
            ResultNumbers.Text = final.Numbers;
        }
        finally
        {
            _running = null;
            Inputs.IsEnabled = true;
            ShowKeyStatus();
            if (!_closing && WindowState == WindowState.Minimized) { WindowState = WindowState.Normal; Activate(); }
        }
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
