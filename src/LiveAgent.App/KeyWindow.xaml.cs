using System.Windows;
using LiveAgent.Windows;

namespace LiveAgent.App;

public partial class KeyWindow : Window
{
    private readonly KeyStore _keys;
    private bool _confirmDelete;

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
        // Asked on the button itself: the first press only says what the second one will do.
        if (!_confirmDelete)
        {
            _confirmDelete = true;
            DeleteButton.Content = "再按一次確認刪除";
            return;
        }
        _keys.Delete();
        DialogResult = true;
    }
}
