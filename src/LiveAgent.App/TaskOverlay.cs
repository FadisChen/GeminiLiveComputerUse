using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using LiveAgent.Core.Agent;
using LiveAgent.Windows;

namespace LiveAgent.App;

/// <summary>
/// What the user sees while a task runs: a frame around the primary screen and the bar, which also asks for confirmation
/// without taking the focus. Created, shown and disposed (more than once is fine) on a UI thread; the rest can be called from anywhere.
/// </summary>
public sealed class TaskOverlay : IApprovalGate, IDisposable
{
    private const int Thickness = 6;
    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(5);

    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly ApprovalKeys _keys = new();
    private readonly ApprovalKeyWatch _watch;
    private readonly BarWindow _bar = new();
    private readonly List<Window> _edges = [];
    private volatile TaskCompletionSource<bool>? _question;

    public TaskOverlay()
    {
        _watch = new ApprovalKeyWatch(_keys, Answer);
        _bar.YesButton.Click += (_, _) => { if (_keys.Ready) Answer(true); };
        _bar.NoButton.Click += (_, _) => Answer(false);
    }

    /// <summary>False when Windows would put the bar into the pictures; questions then use an ordinary dialog.</summary>
    public bool Visible { get; private set; }

    internal BarWindow Bar => _bar;

    public void Show()
    {
        if (!Overlay.Prepare(_bar.Handle)) return;
        Visible = true;
        _bar.Show();
        Overlay.PlaceBottomCentre(_bar.Handle);
        foreach (var edge in Overlay.Edges(Thickness))
        {
            var w = new Window
            {
                Title = "LiveAgent 光框", WindowStyle = WindowStyle.None, AllowsTransparency = true, ResizeMode = ResizeMode.NoResize,
                Background = new SolidColorBrush(Color.FromArgb(150, 0xFF, 0xB3, 0x00)),
                ShowInTaskbar = false, ShowActivated = false, Topmost = true, Width = 1, Height = 1, Left = 0, Top = 0,
            };
            var handle = new WindowInteropHelper(w).EnsureHandle();
            _edges.Add(w);
            if (!Overlay.Prepare(handle)) continue;
            w.Show();
            Overlay.Place(handle, edge);
        }
    }

    public void Status(string text) => _dispatcher.BeginInvoke(() => _bar.SetStatus(text));

    public Task<bool> ApproveAsync(string description, string reason, CancellationToken ct) => Visible
        ? AskAsync("要執行這個動作嗎？", description, "原因：" + reason, ct) : new DialogApproval().ApproveAsync(description, reason, ct);

    public Task<bool> ContinueAsync(int steps, int more, CancellationToken ct) => Visible
        ? AskAsync("要繼續執行嗎？", $"任務已執行 {steps} 步，尚未完成。", $"同意後再執行最多 {more} 步。", ct) : new DialogApproval().ContinueAsync(steps, more, ct);

    private async Task<bool> AskAsync(string title, string text, string detail, CancellationToken ct)
    {
        var question = _question = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await _dispatcher.InvokeAsync(() => _bar.Ask(title, text, detail));
        _keys.Open();
        try { return await question.Task.WaitAsync(Limit, ct).ConfigureAwait(false); }
        catch (TimeoutException) { return false; }
        finally
        {
            _keys.Close();
            _question = null;
            // Clicks must go through again before the action is carried out.
            await _dispatcher.InvokeAsync(_bar.Answered);
        }
    }

    private void Answer(bool yes) => _question?.TrySetResult(yes);

    public void Dispose()
    {
        _watch.Dispose();
        _bar.Close();
        foreach (var w in _edges) w.Close();
        _edges.Clear();
    }
}
