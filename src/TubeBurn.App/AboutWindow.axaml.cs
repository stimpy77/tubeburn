using Avalonia.Controls;
using Avalonia.Interactivity;

namespace TubeBurn.App;

public partial class AboutWindow : Window
{
    public AboutWindow()
    {
        InitializeComponent();
        VersionText.Text = $"Version {typeof(AboutWindow).Assembly.GetName().Version?.ToString(3)}";
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();
}
