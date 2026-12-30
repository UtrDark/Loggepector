using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Loggepector.Views;

public partial class UpdateConsentWindow : Window
{
    public UpdateConsentWindow() => InitializeComponent();
    public UpdateConsentWindow(string description) : this()
    {
        Title = "Обновление Loggepector";
        Question.Text = "Установить обновление?";
        Details.Text = description + "\nПосле скачивания приложение закроется и запустится снова.";
        DeclineButton.Content = "Позже";
        ApproveButton.Content = "Установить";
    }

    private void Approve(object? sender, RoutedEventArgs e) => Close(true);
    private void Decline(object? sender, RoutedEventArgs e) => Close(false);
}
