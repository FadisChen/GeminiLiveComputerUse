using System.Windows;
using System.Windows.Interop;
using LiveAgent.Windows;

namespace LiveAgent.App;

/// <summary>The bar at the bottom of the screen: what is happening, and the question when one is open.</summary>
public partial class BarWindow : Window
{
    public BarWindow() => InitializeComponent();

    public nint Handle => new WindowInteropHelper(this).EnsureHandle();

    public void SetStatus(string text) => StatusText.Text = text.ReplaceLineEndings(" ");

    public void Ask(string title, string text, string detail)
    {
        QuestionTitle.Text = title;
        ActionText.Text = text;
        ReasonText.Text = detail;
        Show(asking: true);
    }

    public void Answered() => Show(asking: false);

    private void Show(bool asking)
    {
        Question.Visibility = asking ? Visibility.Visible : Visibility.Collapsed;
        StatusRow.Visibility = asking ? Visibility.Collapsed : Visibility.Visible;
        // The window itself gets its new height only at the end of the layout, after SizeChanged.
        UpdateLayout();
        Overlay.PlaceBottomCentre(Handle);
        Overlay.LetClicksThrough(Handle, !asking);
    }
}
