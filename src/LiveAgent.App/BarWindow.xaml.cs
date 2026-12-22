using System.Windows;
using System.Windows.Interop;
using LiveAgent.Windows;

namespace LiveAgent.App;

/// <summary>The bar at the bottom of the screen: what is happening, and the question when one is open.</summary>
public partial class BarWindow : Window
{
    public BarWindow()
    {
        InitializeComponent();
        SizeChanged += (_, _) => Overlay.PlaceBottomCentre(Handle);
    }

    public nint Handle => new WindowInteropHelper(this).EnsureHandle();

    public void SetStatus(string text) => StatusText.Text = text.ReplaceLineEndings(" ");

    public void Ask(string description, string reason)
    {
        ActionText.Text = description;
        ReasonText.Text = "原因：" + reason;
        Show(asking: true);
    }

    public void Answered() => Show(asking: false);

    private void Show(bool asking)
    {
        Question.Visibility = asking ? Visibility.Visible : Visibility.Collapsed;
        StatusRow.Visibility = asking ? Visibility.Collapsed : Visibility.Visible;
        Overlay.LetClicksThrough(Handle, !asking);
    }
}
