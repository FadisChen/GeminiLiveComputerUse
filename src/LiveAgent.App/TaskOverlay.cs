using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using LiveAgent.Core.Agent;
using LiveAgent.Windows;

namespace LiveAgent.App;

/// <summary>
/// What the user sees while a task runs: a frame around the primary screen and the HUD as one line, which also asks for
/// confirmation without taking the focus. Created, shown and disposed (more than once is fine) on the HUD's thread; the
/// rest can be called from anywhere.
/// </summary>
public sealed class TaskOverlay : IApprovalGate, IDisposable
{
    private const int Thickness = 4;
    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(5);

    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly ApprovalKeys _keys = new();
    private readonly ApprovalKeyWatch _watch;
    private readonly HudWindow _hud;
    private readonly List<Window> _edges = [];
    private volatile TaskCompletionSource<bool>? _question;
    private bool _disposed;

    public TaskOverlay(HudWindow hud)
    {
        _hud = hud;
        _watch = new ApprovalKeyWatch(_keys, Answer);
        _hud.YesButton.Click += OnYes;
        _hud.NoButton.Click += OnNo;
    }

    /// <summary>False when Windows would put the HUD into the pictures; questions then use an ordinary dialog.</summary>
    public bool Visible { get; private set; }

    public void Show()
    {
        if (!_hud.EnterTaskMode()) return;
        Visible = true;
        foreach (var edge in Overlay.Edges(Thickness))
        {
            var w = new Window
            {
                Title = "LiveAgent 光框", WindowStyle = WindowStyle.None, AllowsTransparency = true, ResizeMode = ResizeMode.NoResize,
                Background = new SolidColorBrush(Color.FromArgb(170, 0x4D, 0xFF, 0x88)),
                ShowInTaskbar = false, ShowActivated = false, Topmost = true, Width = 1, Height = 1, Left = 0, Top = 0,
            };
            var handle = new WindowInteropHelper(w).EnsureHandle();
            _edges.Add(w);
            if (!Overlay.Prepare(handle)) continue;
            w.Show();
            Overlay.Place(handle, edge);
        }
    }

    public void Status(string text) => _dispatcher.BeginInvoke(() => _hud.SetStatus(text));

    public Task<bool> ApproveAsync(string description, string reason, CancellationToken ct) => Visible
        ? AskAsync("要執行這個動作嗎？", description, "原因：" + reason, ct) : new DialogApproval().ApproveAsync(description, reason, ct);

    public Task<bool> ContinueAsync(int steps, int more, CancellationToken ct) => Visible
        ? AskAsync("要繼續執行嗎？", $"任務已執行 {steps} 步，尚未完成。", $"同意後再執行最多 {more} 步。", ct) : new DialogApproval().ContinueAsync(steps, more, ct);

    private async Task<bool> AskAsync(string title, string text, string detail, CancellationToken ct)
    {
        var question = _question = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await _dispatcher.InvokeAsync(() => _hud.Ask(title, text, detail));
        _keys.Open();
        try { return await question.Task.WaitAsync(Limit, ct).ConfigureAwait(false); }
        catch (TimeoutException) { return false; }
        finally
        {
            _keys.Close();
            _question = null;
            // Clicks must go through again before the action is carried out.
            await _dispatcher.InvokeAsync(_hud.Answered);
        }
    }

    private void OnYes(object sender, RoutedEventArgs e) { if (_keys.Ready) Answer(true); }
    private void OnNo(object sender, RoutedEventArgs e) => Answer(false);
    private void Answer(bool yes) => _question?.TrySetResult(yes);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _watch.Dispose();
        _hud.YesButton.Click -= OnYes;
        _hud.NoButton.Click -= OnNo;
        _hud.LeaveTaskMode();
        foreach (var w in _edges) w.Close();
        _edges.Clear();
    }
}
