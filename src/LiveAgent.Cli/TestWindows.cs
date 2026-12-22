using System.Drawing;
using System.Windows.Forms;
using LiveAgent.Windows;
using FormsApplication = System.Windows.Forms.Application;

namespace LiveAgent.Cli;

/// <summary>Runs test windows on their own UI thread, over a plain backdrop that hides everything else on the screen.</summary>
internal sealed class TestStage : IDisposable
{
    private readonly Thread _thread;
    private Form _backdrop = null!;

    public TestStage()
    {
        using var ready = new ManualResetEventSlim();
        _thread = new Thread(() =>
        {
            FormsApplication.EnableVisualStyles();
            _backdrop = new Form
            {
                Text = "LiveAgent 測試背景", FormBorderStyle = FormBorderStyle.None, StartPosition = FormStartPosition.Manual,
                Bounds = Screen.PrimaryScreen!.Bounds, BackColor = Color.FromArgb(60, 70, 80), ShowInTaskbar = false,
            };
            _backdrop.Shown += (_, _) => ready.Set();
            FormsApplication.Run(_backdrop);
        }) { IsBackground = true, Name = "TestStage" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        ready.Wait();
        Front(_backdrop);
    }

    public T Show<T>(Func<T> create) where T : Form
    {
        var form = _backdrop.Invoke(() => { var f = create(); f.Show(_backdrop); return f; });
        Front(form);
        return form;
    }

    /// <summary>Shows a form that may have been hidden, in front.</summary>
    public static void Reveal(Form form)
    {
        form.Invoke(form.Show);
        Front(form);
    }

    public static void Front(Form form)
    {
        var handle = form.Invoke(() => form.Handle);
        if (!WindowsSetup.BringToFront(handle)) throw new CommandException("無法把測試視窗切到前景，請先不要操作電腦再重試。");
        Thread.Sleep(400);
    }

    public void Dispose()
    {
        _backdrop.Invoke(_backdrop.Close);
        _thread.Join(2000);
    }
}

/// <summary>An ordinary-looking app window with controls of many kinds and sizes.</summary>
internal sealed class SceneForm : Form
{
    public List<(string Description, Control Control)> Targets { get; } = [];
    public TextBox NameBox { get; }
    public TextBox PasswordBox { get; }
    public Button LoneButton { get; }
    public int SaveClicks { get; private set; }

    public SceneForm()
    {
        Text = "訂單管理";
        AutoScaleMode = AutoScaleMode.None;
        var k = DeviceDpi / 96f;
        int S(int v) => (int)(v * k);
        Font = new Font("Microsoft JhengHei UI", 9f);
        StartPosition = FormStartPosition.Manual;
        var screen = Screen.PrimaryScreen!.Bounds;
        ClientSize = new Size(S(900), S(560));
        Location = new Point(screen.X + (screen.Width - Width) / 3, screen.Y + (screen.Height - Height) / 3);

        T Add<T>(T c, int x, int y, int w, int h, string? description = null) where T : Control
        {
            c.Bounds = new Rectangle(S(x), S(y), S(w), S(h));
            Controls.Add(c);
            if (description is not null) Targets.Add((description, c));
            return c;
        }
        var toolbar = new[] { "新增", "開啟", "儲存", "列印", "復原", "重做" };
        for (var i = 0; i < toolbar.Length; i++)
        {
            var b = Add(new Button { Text = toolbar[i] }, 12 + i * 66, 10, 60, 26, $"工具列的「{toolbar[i]}」按鈕");
            if (toolbar[i] == "儲存") b.Click += (_, _) => SaveClicks++;
        }
        var icons = new[] { ("✕", "右上角的 ✕ 小按鈕"), ("?", "右上角的 ? 小按鈕"), ("⚙", "右上角的齒輪小按鈕") };
        for (var i = 0; i < icons.Length; i++) Add(new Button { Text = icons[i].Item1, AccessibleName = icons[i].Item2 }, 860 - i * 30, 10, 24, 24, icons[i].Item2);

        Add(new Label { Text = "姓名" }, 20, 62, 60, 20);
        NameBox = Add(new TextBox { AccessibleName = "姓名" }, 90, 58, 200, 24, "「姓名」輸入欄位");
        Add(new Label { Text = "電話" }, 20, 96, 60, 20);
        Add(new TextBox { AccessibleName = "電話" }, 90, 92, 200, 24, "「電話」輸入欄位");
        Add(new Label { Text = "密碼" }, 20, 130, 60, 20);
        PasswordBox = Add(new TextBox { AccessibleName = "密碼", UseSystemPasswordChar = true }, 90, 126, 200, 24);
        var options = new[] { "寄送通知", "急件", "需要發票" };
        for (var i = 0; i < options.Length; i++) Add(new CheckBox { Text = options[i] }, 340, 58 + i * 30, 110, 22, $"「{options[i]}」核取方塊");
        var pay = new[] { "現金", "轉帳", "信用卡" };
        for (var i = 0; i < pay.Length; i++) Add(new RadioButton { Text = pay[i] }, 500, 58 + i * 30, 90, 22, $"「{pay[i]}」選項");
        for (var i = 0; i < 12; i++) Add(new Button { Text = $"{i + 1}" }, 640 + i % 4 * 42, 60 + i / 4 * 34, 36, 28, i == 6 ? $"數字「{i + 1}」按鈕" : null);
        Add(new LinkLabel { Text = "查看歷史訂單" }, 20, 520, 100, 20, "「查看歷史訂單」連結");
        LoneButton = Add(new Button { Text = "計算" }, 420, 300, 70, 28, "「計算」按鈕");
        Add(new Button { Text = "確定" }, 700, 516, 80, 30, "右下角「確定」按鈕");
        Add(new Button { Text = "取消" }, 800, 516, 80, 30);
        Targets.RemoveAll(t => t.Control == LoneButton);
        if (Targets.Count != 20) throw new InvalidOperationException($"Scene has {Targets.Count} targets.");
    }

    public Rectangle Bounds_(Control c) => Invoke(() => c.Parent!.RectangleToScreen(c.Bounds));
}

/// <summary>A big number that changes on request.</summary>
internal sealed class NumberForm : Form
{
    private readonly Label _label = new() { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter };

    public NumberForm()
    {
        Text = "數字";
        var screen = Screen.PrimaryScreen!.Bounds;
        StartPosition = FormStartPosition.Manual;
        Bounds = new Rectangle(screen.X + screen.Width / 4, screen.Y + screen.Height / 4, screen.Width / 2, screen.Height / 2);
        _label.Font = new Font("Segoe UI", 60f);
        Controls.Add(_label);
    }

    public int Value { get; private set; }

    public void Next() => Invoke(() =>
    {
        int next;
        do next = Random.Shared.Next(1000, 10000); while (next == Value);
        Value = next;
        _label.Text = next.ToString();
        Refresh();
    });
}

/// <summary>"目標 N" jumps somewhere else each time it is clicked, among buttons that must be left alone, until the time is up.</summary>
internal sealed class ChaseForm : Form
{
    private readonly Button _target = new() { FlatStyle = FlatStyle.System };
    private readonly Label _message = new() { AutoSize = true };
    private readonly DateTime _until;
    private Rectangle _previous;

    public ChaseForm(TimeSpan duration)
    {
        Text = "追目標";
        _until = DateTime.Now + duration;
        AutoScaleMode = AutoScaleMode.None;
        var k = DeviceDpi / 96f;
        var screen = Screen.PrimaryScreen!.Bounds;
        StartPosition = FormStartPosition.Manual;
        Bounds = new Rectangle(screen.X + screen.Width / 8, screen.Y + screen.Height / 8, screen.Width * 3 / 4, screen.Height * 3 / 4);
        Font = new Font("Microsoft JhengHei UI", 11f);
        _message.Location = new Point((int)(12 * k), (int)(12 * k));
        _message.Text = "請依序點擊「目標」按鈕";
        _target.Size = new Size((int)(110 * k), (int)(36 * k));
        _target.Click += (_, _) => { Hits++; Advance(); };
        MouseDown += (_, e) =>
        {
            Misses++;
            if (_previous.Contains(e.Location)) Repeats++;
        };
        Controls.Add(_message);
        Controls.Add(_target);
        for (var i = 0; i < 4; i++)
        {
            var other = new Button { Text = $"略過 {i + 1}", Size = _target.Size, Location = new Point((int)((20 + i * 150) * k), ClientSize.Height - (int)(60 * k)) };
            other.Click += (_, _) => Misses++;
            Controls.Add(other);
        }
        Advance();
    }

    public int Hits { get; private set; }
    public int Misses { get; private set; }
    /// <summary>Clicks on the place the target was at just before: an action done twice.</summary>
    public int Repeats { get; private set; }

    private void Advance()
    {
        if (DateTime.Now >= _until)
        {
            _target.Visible = false;
            _message.Text = "全部完成";
            return;
        }
        _previous = _target.Bounds;
        do _target.Location = new Point(Random.Shared.Next(10, ClientSize.Width - _target.Width - 10),
            Random.Shared.Next(_message.Bottom + 10, ClientSize.Height - _target.Height * 4));
        while (_target.Bounds.IntersectsWith(_previous));
        _target.Text = $"目標 {Hits + 1}";
    }
}
