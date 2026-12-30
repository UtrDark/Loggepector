using System;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Loggepector.ViewModels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;

namespace Loggepector.Services;

public interface IMcpService
{
    bool IsRunning { get; }
    Task StartAsync(MainWindowViewModel window);
    Task StopAsync();
}

internal sealed class McpService(ILogService logs) : IMcpService
{
    private readonly SemaphoreSlim _gate = new(1);
    private WebApplication? _host;

    public bool IsRunning => _host is not null;

    public Task StartAsync(MainWindowViewModel window) => Task.Run(async () =>
    {
        await _gate.WaitAsync();
        try
        {
            if (IsRunning) throw new InvalidOperationException("MCP уже запущен.");
            var builder = WebApplication.CreateSlimBuilder();
            builder.Configuration.Sources.Clear();
            builder.Logging.ClearProviders();
            var json = new JsonSerializerOptions(McpJsonUtilities.DefaultOptions);
            json.TypeInfoResolverChain.Insert(0, McpJsonContext.Default);
            builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 4243));
            var database = new McpDatabase(logs, window);
            builder.Services.AddMcpServer().WithHttpTransport(options => options.Stateless = true)
                .WithTools(new McpTools(logs, window, database), json);
            var app = builder.Build();
            app.Lifetime.ApplicationStopped.Register(database.Dispose);
            try
            {
                app.Use(async (context, next) =>
                {
                    var request = context.Request;
                    if (request.Host.Host != "127.0.0.1" || request.Headers.ContainsKey("Origin"))
                    {
                        context.Response.StatusCode = StatusCodes.Status403Forbidden;
                        return;
                    }
                    await next(context);
                });
                app.MapMcp("/mcp");
                await app.StartAsync();
                _host = app;
            }
            catch
            {
                await app.DisposeAsync();
                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    });

    public async Task StopAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_host is null) return;
            var app = _host;
            _host = null;
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await app.StopAsync(timeout.Token).ConfigureAwait(false);
            }
            finally
            {
                await app.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            _gate.Release();
        }
    }
}
