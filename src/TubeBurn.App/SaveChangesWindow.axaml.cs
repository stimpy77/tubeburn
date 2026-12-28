using Avalonia.Controls;
using Avalonia.Interactivity;

namespace TubeBurn.App;

public enum SaveChangesAnswer
{
    Cancel, // also when the window is closed
    Discard,
    Save,
}

/// <summary>Asks what to do with unsaved changes. The result is a <see cref="SaveChangesAnswer"/>.</summary>
public partial class SaveChangesWindow : Window
{
    public SaveChangesWindow() : this("this disc")
    {
    }

    public SaveChangesWindow(string projectName)
    {
        InitializeComponent();
        QuestionText.Text = $"Save changes to \"{projectName}\"?";
    }

    private void OnSaveClick(object? sender, RoutedEventArgs e) => Close(SaveChangesAnswer.Save);

    private void OnDiscardClick(object? sender, RoutedEventArgs e) => Close(SaveChangesAnswer.Discard);

    private void OnCancelClick(object? sender, RoutedEventArgs e) => Close(SaveChangesAnswer.Cancel);
}
