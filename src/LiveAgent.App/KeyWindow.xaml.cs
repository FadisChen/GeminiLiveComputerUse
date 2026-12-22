using System.Windows;
using LiveAgent.Windows;

namespace LiveAgent.App;

public partial class KeyWindow : Window
{
    private readonly KeyStore _keys;

    public KeyWindow(KeyStore keys)
    {
        InitializeComponent();
        _keys = keys;
        DeleteButton.IsEnabled = keys.Load() is not null;
        Key.Focus();
    }

    private void OnChanged(object sender, RoutedEventArgs e) => SaveButton.IsEnabled = !string.IsNullOrWhiteSpace(Key.Password);

    private void OnSave(object sender, RoutedEventArgs e)
    {
        _keys.Save(Key.Password);
        DialogResult = true;
    }

    private void OnDelete(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, "刪除已儲存的 API Key？", Title, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        _keys.Delete();
        DialogResult = true;
    }
}
