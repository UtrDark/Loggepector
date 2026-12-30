using System;
using System.Threading.Tasks;
using Loggepector.Services;
using Autofac;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Data.Core;
using Avalonia.Data.Core.Plugins;
using System.Linq;
using Avalonia.Markup.Xaml;
using Loggepector.ViewModels;
using Loggepector.Views;

namespace Loggepector;

public partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // Avoid duplicate validations from both Avalonia and the CommunityToolkit. 
            // More info: https://docs.avaloniaui.net/docs/guides/development-guides/data-validation#manage-validationplugins
            DisableAvaloniaDataAnnotationValidation();
            var scope = ProjectScope.Build();
            var webSocket = scope.Resolve<IWebSocketCaptureService>();
            var mcp = scope.Resolve<IMcpService>();
            desktop.Exit += (_, _) =>
            {
                webSocket.Stop();
                try
                {
                    Task.Run(mcp.StopAsync).GetAwaiter().GetResult();
                }
                finally
                {
                    scope.Dispose();
                }
            };
            webSocket.Start();
            string? themeError = null;
            try
            {
                scope.Resolve<IThemeService>().Load();
            }
            catch (Exception exception)
            {
                themeError = $"Не удалось загрузить тему: {exception.Message}";
            }
            var viewModel = scope.Resolve<MainWindowViewModel>();
            if (themeError is not null)
                viewModel.ErrorMessage = themeError;
            desktop.MainWindow = new MainWindow
            {
                DataContext = viewModel,
            };
        }

        base.OnFrameworkInitializationCompleted();
    }

    private void DisableAvaloniaDataAnnotationValidation()
    {
        // Get an array of plugins to remove
        var dataValidationPluginsToRemove =
            BindingPlugins.DataValidators.OfType<DataAnnotationsValidationPlugin>().ToArray();

        // remove each entry found
        foreach (var plugin in dataValidationPluginsToRemove)
        {
            BindingPlugins.DataValidators.Remove(plugin);
        }
    }
}