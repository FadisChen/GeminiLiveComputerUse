using System.Diagnostics;
using System.Text;
using FlaUI.Core;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;
using FlaUI.UIA3;
using LiveAgent.Core.Agent;
using DrawingPoint = System.Drawing.Point;

namespace LiveAgent.Windows;

/// <summary>
/// Looks points up through UI Automation and acts with real mouse and keyboard input, so what the model saw is what gets clicked.
/// <paramref name="allowOwnWindows"/> is for the probes and the self test, which drive a window of this process.
/// </summary>
public sealed class DesktopExecutor(bool allowOwnWindows = false) : IExecutor, IDisposable
{
    private const int SnapRadius = 12;
    private const int MaxParents = 6;
    /// <summary>A hung app must not hang the task.</summary>
    private static readonly TimeSpan LookupTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan PasteSettle = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan OpenSettle = TimeSpan.FromSeconds(2);

    private static readonly Dictionary<ControlType, string> InteractiveRoles = new()
    {
        [ControlType.Button] = "按鈕", [ControlType.CheckBox] = "核取方塊", [ControlType.ComboBox] = "下拉選單", [ControlType.Edit] = "編輯",
        [ControlType.Hyperlink] = "連結", [ControlType.ListItem] = "清單項目", [ControlType.MenuItem] = "選單項目", [ControlType.RadioButton] = "選項按鈕",
        [ControlType.Slider] = "滑桿", [ControlType.Spinner] = "微調", [ControlType.SplitButton] = "分割按鈕", [ControlType.TabItem] = "索引標籤",
        [ControlType.TreeItem] = "樹狀項目", [ControlType.DataItem] = "資料項目", [ControlType.Document] = "文件",
    };

    private readonly UIA3Automation _automation = new();
    private IReadOnlyList<StartApp>? _startApps;

    // ---- looking -------------------------------------------------------------------------------

    public Target Resolve(int x, int y)
    {
        if (Refusal(x, y) is { } refusal) return new Target(x, y, null, Refusal: refusal);
        // One timeout for the entire search, including all 16 neighbours.
        var started = Stopwatch.GetTimestamp();
        return Lookup(() => FindTarget(x, y, started))
            ?? new Target(x, y, null, Refusal: "無法完成位置核對，請重新確認畫面或改用快捷鍵");
    }

    private Target? FindTarget(int x, int y, long started)
    {
        var hit = At(x, y);
        if (hit is { Interactive: true }) return new Target(x, y, hit);

        // Near miss: move only when there is exactly one thing it can have meant.
        var near = new HashSet<ElementInfo>();
        foreach (var radius in new[] { SnapRadius / 2, SnapRadius })
            foreach (var (dx, dy) in new[] { (0, -1), (1, -1), (1, 0), (1, 1), (0, 1), (-1, 1), (-1, 0), (-1, -1) })
            {
                if (Stopwatch.GetElapsedTime(started) >= LookupTimeout) return null;
                int px = x + dx * radius, py = y + dy * radius;
                if (Refusal(px, py) is null && At(px, py) is { Interactive: true } e && e.Role != "文件")
                {
                    near.Add(e);
                    if (near.Count > 1) return new Target(x, y, hit);
                }
            }
        if (near.Count != 1) return new Target(x, y, hit);
        var only = near.First();
        return new Target(Math.Clamp(x, only.Left + 2, Math.Max(only.Left + 2, only.Left + only.Width - 3)),
            Math.Clamp(y, only.Top + 2, Math.Max(only.Top + 2, only.Top + only.Height - 3)), only, Snapped: true);
    }

    private string? Refusal(int x, int y)
    {
        var window = Native.GetAncestor(Native.WindowFromPoint(new DrawingPoint(x, y)), Native.GA_ROOT);
        return window == 0 ? "這個位置沒有視窗" : Refusal(window);
    }

    private string? Refusal(nint window)
    {
        var pid = Native.ProcessId(window);
        if (!allowOwnWindows && pid == Environment.ProcessId) return "不能操作 LiveAgent 自己的視窗";
        return Native.OutOfReach(pid) ? "目標視窗以系統管理員權限執行或無法確認其權限，請使用者自行處理" : null;
    }

    /// <summary>The interactive element around the point, else whatever is there.</summary>
    private ElementInfo? At(int x, int y)
    {
        var element = _automation.FromPoint(new DrawingPoint(x, y));
        var first = Info(element);
        var walker = _automation.TreeWalkerFactory.GetControlViewWalker();
        for (var i = 0; element is not null && i < MaxParents; i++)
        {
            if ((i == 0 ? first : Info(element)) is { Interactive: true } info && info.Contains(x, y)) return info;
            element = walker.GetParent(element);
        }
        return first;
    }

    public ElementInfo? Focused() => Lookup(() => Info(_automation.FocusedElement()));

    private static ElementInfo? Info(AutomationElement? el)
    {
        if (el is null) return null;
        var p = el.Properties;
        var type = p.ControlType.ValueOrDefault;
        var r = p.BoundingRectangle.ValueOrDefault;
        var interactive = InteractiveRoles.TryGetValue(type, out var role);
        var name = (p.Name.ValueOrDefault ?? "").ReplaceLineEndings(" ").Trim();
        return new ElementInfo(role ?? type.ToString(), name.Length > 80 ? name[..80] : name, interactive, IsEditable(el, type),
            p.IsPassword.ValueOrDefault, r.X, r.Y, r.Width, r.Height);
    }

    // A read-only web page is also a "document"; only one that can be written to counts as a field.
    private static bool IsEditable(AutomationElement el, ControlType type)
    {
        if (type != ControlType.Edit && type != ControlType.ComboBox && type != ControlType.Document) return false;
        if (el.Patterns.Value.IsSupported) return !el.Patterns.Value.Pattern.IsReadOnly.ValueOrDefault;
        return type == ControlType.Edit;
    }

    private static T? Lookup<T>(Func<T?> look) where T : class
    {
        var task = Task.Run(() =>
        {
            try { return look(); }
            catch (Exception e) when (IsUiaFailure(e)) { return null; }
        });
        return task.Wait(LookupTimeout) ? task.Result : null;
    }

    private sealed record ListedElement(AutomationElement Control, ElementInfo Info, string Container);
    private sealed record Listing(Frame Frame, Dictionary<int, ListedElement> Items, string Text);
    private Listing? _listing;
    private int _nextId;

    public string ListElements(Frame frame, int maxChars, string? query = null)
    {
        _listing = null;
        _listing = Lookup(() => ReadListing(frame, maxChars, query));
        return _listing?.Text ?? "無法讀取前景視窗的元素，請依影像判斷。";
    }

    private Listing? ReadListing(Frame frame, int maxChars, string? query)
    {
        var window = Native.GetForegroundWindow();
        if (window == 0 || window != frame.Foreground || Refusal(window) is not null) return null;
        var items = new Dictionary<int, ListedElement>();
        var started = Stopwatch.GetTimestamp();
        var text = new StringBuilder($"前景視窗：{Native.Title(window)}\n");
        var omitted = 0;
        var cache = new CacheRequest { TreeScope = TreeScope.Element, AutomationElementMode = AutomationElementMode.Full };
        var p = _automation.PropertyLibrary.Element;
        foreach (var property in new[] { p.Name, p.ControlType, p.IsOffscreen, p.IsPassword, p.BoundingRectangle }) cache.Add(property);
        cache.Add(_automation.PatternLibrary.ValuePattern);
        cache.Add(_automation.PropertyLibrary.Value.IsReadOnly);
        AutomationElement[] all;
        using (cache.Activate()) all = _automation.FromHandle(window).FindAllDescendants();
        foreach (var el in all)
        {
            if (Stopwatch.GetElapsedTime(started) >= LookupTimeout) return null;
            if (el.Properties.IsOffscreen.ValueOrDefault || Info(el) is not { Interactive: true, Width: > 1, Height: > 1 } e) continue;
            int cx = e.Left + e.Width / 2, cy = e.Top + e.Height / 2;
            if (cx < frame.Left || cy < frame.Top || cx >= frame.Left + frame.Width || cy >= frame.Top + frame.Height) continue;
            var (x, y) = frame.ToNormalized(cx, cy);
            var id = Interlocked.Increment(ref _nextId);
            var container = Container(el);
            var prefix = e.Name.Length == 0 ? "" : $"#{id} ";
            var line = $"{prefix}target=「{e.Name}」 {e.Role} ({x},{y}) {container}\n";
            if (text.Length + line.Length > maxChars - 20) omitted++;
            else
            {
                text.Append(line);
                if (prefix.Length > 0) items.Add(id, new ListedElement(el, e, container));
            }
        }
        if (omitted > 0) text.Append($"（省略 {omitted} 個）");
        return new Listing(frame, items, text.ToString());
    }

    private string Container(AutomationElement element)
    {
        var walker = _automation.TreeWalkerFactory.GetControlViewWalker();
        var parent = walker.GetParent(element);
        for (int i = 0; parent is not null && i < MaxParents; i++, parent = walker.GetParent(parent))
        {
            if (parent.ControlType == ControlType.Window) break;
            if (parent.ControlType is ControlType.Group or ControlType.Pane or ControlType.ToolBar or ControlType.TabItem or ControlType.Menu
                && parent.Name is { Length: > 0 } name) return name.ReplaceLineEndings(" ");
        }
        return "";
    }

    public Target ResolveElement(ClickElementAction click, Frame frame) =>
        ReferenceEquals(_listing?.Frame, frame) && Lookup(() => CurrentTarget(click)) is { } target
            ? target : new(0, 0, null, Refusal: "元素清單已過期或名稱不符，請重新 list_elements");

    private Target? CurrentTarget(ClickElementAction click)
    {
        if (_listing is not { } list || !list.Items.TryGetValue(click.Id, out var item) ||
            Native.GetForegroundWindow() != list.Frame.Foreground || Refusal(list.Frame.Foreground) is not null) return null;
        var el = item.Control;
        if (!el.IsEnabled || el.IsOffscreen || Info(el) is not { } info || info != item.Info ||
            (info.Name != click.Label && $"{info.Role}「{info.Name}」" != click.Label) ||
            Container(el) != item.Container) return null;
        var x = info.Left + info.Width / 2;
        var y = info.Top + info.Height / 2;
        if (Native.GetAncestor(Native.WindowFromPoint(new DrawingPoint(x, y)), Native.GA_ROOT) != list.Frame.Foreground) return null;
        var hit = _automation.FromPoint(new DrawingPoint(x, y));
        var walker = _automation.TreeWalkerFactory.GetControlViewWalker();
        for (int i = 0; hit is not null && i < MaxParents; i++, hit = walker.GetParent(hit))
            if (_automation.Compare(el, hit)) return new Target(x, y, info);
        return null;
    }

    // ---- acting --------------------------------------------------------------------------------

    public async Task<ActionResult> ExecuteAsync(AgentAction action, Target? target, CancellationToken ct)
    {
        try
        {
            if (action is ClickElementAction click)
                return await ClickElementAsync(click, target, ct).ConfigureAwait(false);
            if (action is WaitAction w)
            {
                await Task.Delay(TimeSpan.FromSeconds(w.Seconds), ct).ConfigureAwait(false);
                return ActionResult.Done($"已等待 {w.Seconds} 秒");
            }
            return await Task.Run(() => Act(action, target, ct), ct).ConfigureAwait(false);
        }
        catch (Exception e) when (IsUiaFailure(e) || e is System.ComponentModel.Win32Exception) { return ActionResult.Failed("操作失敗：" + e.Message); }
    }

    private async Task<ActionResult> ClickElementAsync(ClickElementAction click, Target? approved, CancellationToken ct)
    {
        if (approved?.Element is null || _listing is not { } list || !list.Items.TryGetValue(click.Id, out var item))
            return ActionResult.Failed("請重新 list_elements");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(LookupTimeout);
        var token = deadline.Token;
        var dispatch = Task.Run(() =>
        {
            var patterns = item.Control.Patterns;
            Action perform;
            if (patterns.Invoke.IsSupported) perform = () => patterns.Invoke.Pattern.Invoke();
            else if (patterns.Toggle.IsSupported) perform = () => patterns.Toggle.Pattern.Toggle();
            else if (patterns.SelectionItem.IsSupported) perform = () => patterns.SelectionItem.Pattern.Select();
            else perform = () => Mouse.Click(new DrawingPoint(approved.X, approved.Y));
            if (CurrentTarget(click) != approved) return ActionResult.Failed("元素已改變，請重新 list_elements");
            token.ThrowIfCancellationRequested();
            perform();
            return ActionResult.Done($"已點擊「{item.Info.Name}」");
        }, token);
        try { return await dispatch.WaitAsync(token).ConfigureAwait(false); }
        catch (Exception e) when (!ct.IsCancellationRequested && (e is OperationCanceledException || IsUiaFailure(e)))
        {
            return new(false, "元素操作結果待確認，請核對畫面；任務已停止以避免重複操作。") { Uncertain = true };
        }
        finally { _listing = null; }
    }

    private ActionResult Act(AgentAction action, Target? target, CancellationToken ct) => action switch
    {
        ClickAction c => Click(c, target!),
        TypeTextAction t => Type(t, target),
        PressKeysAction k => Keys(k),
        ScrollAction s => Scroll(s, target),
        OpenAppAction a => OpenApp(a, ct),
        OpenUrlAction u => OpenUrl(u),
        _ => ActionResult.Failed("不支援的動作"),
    };

    private ActionResult Click(ClickAction c, Target at)
    {
        // Another window may have come up since the lookup.
        if (Refusal(at.X, at.Y) is { } refusal) return ActionResult.Failed(refusal);
        var point = new DrawingPoint(at.X, at.Y);
        if (c.Double) Mouse.DoubleClick(point);
        else Mouse.Click(point, c.Right ? MouseButton.Right : MouseButton.Left);
        var on = at.Element is { Name.Length: > 0 } e ? $"（{e.Role}「{e.Name}」）" : "";
        return ActionResult.Done((c.Double ? "已連按兩下" : c.Right ? "已按右鍵" : "已點擊") + on);
    }

    private ActionResult Type(TypeTextAction t, Target? at)
    {
        if (at is not null)
        {
            if (Refusal(at.X, at.Y) is { } refusal) return ActionResult.Failed(refusal);
            Mouse.Click(new DrawingPoint(at.X, at.Y));
            Thread.Sleep(200); // the click moves the focus
        }
        var window = Native.GetForegroundWindow();
        if (window == 0) return ActionResult.Failed("沒有前景視窗可以輸入。");
        if (Refusal(window) is { } blocked) return ActionResult.Failed(blocked);
        var focused = Focused();
        if (focused?.IsPassword == true) return ActionResult.Failed("不會在密碼欄位輸入。");

        // An East Asian input method composes simulated keys (Bopomofo turns "Luna" into Zhuyin), so paste instead.
        // The clipboard is taken before the field is touched: without it nothing is cleared or typed.
        IDisposable? paste = null;
        if ((Native.InputLanguage(window) & 0x3FF) is 0x04 or 0x11 or 0x12)
        {
            paste = ClipboardText.Borrow(t.Text.ReplaceLineEndings("\r\n"));
            if (paste is null) return ActionResult.Failed("無法使用剪貼簿，沒有輸入任何文字。");
        }
        using var restore = paste;

        // Only a single-line field is replaced: select-all in a document could wipe a whole file.
        if (at is not null && !t.Append && focused is { Editable: true, Role: "編輯" or "下拉選單" } && !IsMultiline(focused))
        {
            Keyboard.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_A);
            Keyboard.Type(VirtualKeyShort.DELETE);
            Thread.Sleep(250); // editors re-render after the content changes; keys sent meanwhile can be lost
        }
        if (paste is null) Keyboard.Type(t.Text);
        else
        {
            Keyboard.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_V);
            Thread.Sleep(PasteSettle); // the app reads the clipboard when it handles the key, not when it is sent
        }
        if (t.PressEnter) Keyboard.Type(VirtualKeyShort.RETURN);
        return ActionResult.Done($"已輸入 {t.Text.Length} 字{(t.PressEnter ? "並按 Enter" : "")}");
    }

    // Accessibility does not say it reliably; a field taller than three lines of text is not a single-line one.
    private static bool IsMultiline(ElementInfo e) => e.Height > 60 * System.Windows.Forms.SystemInformation.IconSize.Height / 32;

    private ActionResult Keys(PressKeysAction k)
    {
        if (ToVirtualKeys(k.Keys) is not { } keys) return ActionResult.Failed($"無法辨識按鍵 {k.Keys}。");
        var window = Native.GetForegroundWindow();
        if (window != 0 && Refusal(window) is { } refusal) return ActionResult.Failed(refusal);
        if (SafetyPolicy.TypesText(k.Keys) && Focused()?.IsPassword == true) return ActionResult.Failed("不會在密碼欄位輸入。");
        if (keys.Length == 1) Keyboard.Type(keys[0]);
        else Keyboard.TypeSimultaneously(keys);
        return ActionResult.Done("已按下 " + k.Keys);
    }

    private static VirtualKeyShort[]? ToVirtualKeys(string combo)
    {
        var result = new List<VirtualKeyShort>();
        foreach (var part in combo.Split('+'))
        {
            VirtualKeyShort? vk = part switch
            {
                "ctrl" => VirtualKeyShort.CONTROL, "alt" => VirtualKeyShort.ALT, "shift" => VirtualKeyShort.SHIFT, "win" => VirtualKeyShort.LWIN,
                "enter" => VirtualKeyShort.RETURN, "tab" => VirtualKeyShort.TAB, "esc" => VirtualKeyShort.ESCAPE, "space" => VirtualKeyShort.SPACE,
                "backspace" => VirtualKeyShort.BACK, "delete" => VirtualKeyShort.DELETE, "insert" => VirtualKeyShort.INSERT,
                "home" => VirtualKeyShort.HOME, "end" => VirtualKeyShort.END, "pageup" => VirtualKeyShort.PRIOR, "pagedown" => VirtualKeyShort.NEXT,
                "up" => VirtualKeyShort.UP, "down" => VirtualKeyShort.DOWN, "left" => VirtualKeyShort.LEFT, "right" => VirtualKeyShort.RIGHT,
                "printscreen" => VirtualKeyShort.SNAPSHOT, "apps" => VirtualKeyShort.APPS,
                "," => VirtualKeyShort.OEM_COMMA, "." => VirtualKeyShort.OEM_PERIOD, "/" => VirtualKeyShort.OEM_2, ";" => VirtualKeyShort.OEM_1,
                "'" => VirtualKeyShort.OEM_7, "[" => VirtualKeyShort.OEM_4, "]" => VirtualKeyShort.OEM_6, "-" => VirtualKeyShort.OEM_MINUS,
                "=" => VirtualKeyShort.OEM_PLUS, "`" => VirtualKeyShort.OEM_3, "\\" => VirtualKeyShort.OEM_5,
                _ when part.Length == 1 && char.IsAsciiLetter(part[0]) => Offset(VirtualKeyShort.KEY_A, part[0] - 'a'),
                _ when part.Length == 1 && char.IsAsciiDigit(part[0]) => Offset(VirtualKeyShort.KEY_0, part[0] - '0'),
                _ when part.Length is 2 or 3 && part[0] == 'f' && int.TryParse(part[1..], out var n) && n is >= 1 and <= 12 => Offset(VirtualKeyShort.F1, n - 1),
                _ => null,
            };
            if (vk is null) return null;
            result.Add(vk.Value);
        }
        return [.. result];
    }

    private static VirtualKeyShort Offset(VirtualKeyShort start, int by) => (VirtualKeyShort)(ushort)((ushort)start + by);

    private ActionResult Scroll(ScrollAction s, Target? at)
    {
        DrawingPoint point;
        if (at is not null) point = new DrawingPoint(at.X, at.Y);
        else if (Native.GetForegroundWindow() is var window && window != 0 &&
                 Native.DwmGetWindowAttribute(window, Native.DWMWA_EXTENDED_FRAME_BOUNDS, out Native.RECT r, 16) == 0)
            point = new DrawingPoint((r.Left + r.Right) / 2, (r.Top + r.Bottom) / 2);
        else return ActionResult.Failed("無法決定捲動位置，請指定 x 與 y。");
        if (Refusal(point.X, point.Y) is { } refusal) return ActionResult.Failed(refusal);
        Mouse.Position = point;
        if (s.Direction is "up" or "down") Mouse.Scroll(s.Direction == "up" ? s.Amount : -s.Amount);
        else Mouse.HorizontalScroll(s.Direction == "left" ? -s.Amount : s.Amount);
        return ActionResult.Done("已捲動");
    }

    private ActionResult OpenApp(OpenAppAction a, CancellationToken ct)
    {
        // Already open? Switch to it instead of starting another copy.
        foreach (var h in Native.AppWindows())
        {
            if (Refusal(h) is not null) continue;
            var title = Native.Title(h);
            if (title.Contains(a.AppName, StringComparison.OrdinalIgnoreCase) || ProcessName(h).Equals(a.AppName, StringComparison.OrdinalIgnoreCase))
                return Native.BringToFront(h) ? ActionResult.Done($"已切換到「{title}」") : ActionResult.Failed($"找到「{title}」但無法切到前景。");
        }

        var apps = _startApps ??= StartApps.List();
        if (StartApps.Find(apps, a.AppName) is not { } app)
        {
            _startApps = null; // maybe newly installed: read the list again next time
            var hints = StartApps.Suggest(apps, a.AppName);
            return ActionResult.Failed($"開始功能表中找不到「{a.AppName}」。" + (hints.Count > 0 ? "相近的名稱：" + string.Join("、", hints) : ""));
        }
        var before = Native.GetForegroundWindow();
        Process.Start(new ProcessStartInfo("explorer.exe", "shell:AppsFolder\\" + app.ParsingName) { UseShellExecute = false })?.Dispose();
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < TimeSpan.FromSeconds(8))
        {
            ct.ThrowIfCancellationRequested();
            var now = Native.GetForegroundWindow();
            if (now != 0 && now != before && Native.IsAppWindow(now))
            {
                Thread.Sleep(OpenSettle); // the window shows before the app is ready (Notepad restores its last tabs)
                return ActionResult.Done($"已開啟「{app.Name}」");
            }
            Thread.Sleep(200);
        }
        return ActionResult.Done($"已送出開啟「{app.Name}」的要求，視窗可能還在載入");
    }

    private static ActionResult OpenUrl(OpenUrlAction u)
    {
        Process.Start(new ProcessStartInfo(u.Url.AbsoluteUri) { UseShellExecute = true })?.Dispose();
        return ActionResult.Done("已在預設瀏覽器開啟");
    }

    private static string ProcessName(nint window)
    {
        try
        {
            using var p = Process.GetProcessById((int)Native.ProcessId(window));
            return p.ProcessName;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException) { return ""; }
    }

    private static bool IsUiaFailure(Exception e) =>
        e is System.Runtime.InteropServices.COMException or TimeoutException or InvalidOperationException or ArgumentException or UnauthorizedAccessException
            or FlaUI.Core.Exceptions.PropertyNotSupportedException or FlaUI.Core.Exceptions.PatternNotSupportedException or FlaUI.Core.Exceptions.NotSupportedException;

    public void Dispose() => _automation.Dispose();
}
