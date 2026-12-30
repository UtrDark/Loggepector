using Autofac;
using Loggepector.ViewModels;
using Loggepector.Services;

namespace Loggepector;

public static class ProjectScope
{
    public static IContainer Build()
    {
        var builder = new ContainerBuilder();
        builder.Register(_ => new WebSocketCaptureService()).As<IWebSocketCaptureService>().SingleInstance();
        builder.Register(_ => new UpdateService()).As<IUpdateService>().SingleInstance();
        builder.Register(_ => new EmojiService()).As<IEmojiService>().SingleInstance();
        builder.Register(_ => new RoundEndStyleService()).As<IRoundEndStyleService>().SingleInstance();
        builder.Register(_ => new ThemeService()).As<IThemeService>().SingleInstance();
        builder.Register(_ => new PlayerJoinService()).As<IPlayerJoinService>().SingleInstance();
        builder.Register(_ => new BigLogParser()).As<IBigLogParser>().SingleInstance();
        builder.Register(scope => new BigLogService(scope.Resolve<IBigLogParser>())).As<IBigLogService>().SingleInstance();
        builder.Register(scope => new LogService(scope.Resolve<IPlayerJoinService>())).As<ILogService>().SingleInstance();
        builder.Register(scope => new StandardLogLoader(scope.Resolve<ILogService>())).As<IStandardLogLoader>();
        builder.Register(scope => new RoundEndLoader(scope.Resolve<ILogService>())).As<IRoundEndLoader>();
        builder.Register(scope => new BigLogLoader(scope.Resolve<ILogService>(), scope.Resolve<IBigLogService>())).As<IBigLogLoader>();
        builder.Register(scope => new LogSourceRouter(scope.Resolve<IStandardLogLoader>(),
            scope.Resolve<IBigLogLoader>(), scope.Resolve<IRoundEndLoader>())).As<ILogSourceRouter>();
        builder.Register(_ => new MapPreparationService()).As<IMapPreparationService>().SingleInstance();
        builder.Register(_ => new MapViewService()).As<IMapViewService>().SingleInstance();
        builder.Register(scope => new MainWindowViewModel(scope.Resolve<ILogService>(), scope.Resolve<ILogSourceRouter>(),
            scope.Resolve<IMapPreparationService>(), scope.Resolve<IMapViewService>(), scope.Resolve<IThemeService>(), scope.Resolve<IRoundEndStyleService>(), scope.Resolve<IEmojiService>(), scope.Resolve<IUpdateService>(), scope.Resolve<IWebSocketCaptureService>(), scope.Resolve<IMcpService>())).SingleInstance();
        builder.Register(scope => new McpService(scope.Resolve<ILogService>()))
            .As<IMcpService>().SingleInstance();
        return builder.Build();
    }
}
