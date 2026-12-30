using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Loggepector.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Loggepector.Services;

public sealed class WebSocketCaptureService : IWebSocketCaptureService
{
    private readonly object _gate = new();
    private readonly List<WebSocketLog> _entries = new();
    private readonly HashSet<string> _knownTypes = new(StringComparer.Ordinal);
    private readonly string _typesPath = Path.Combine(AppContext.BaseDirectory, "websocket-types.json");
    private bool _typesLoaded;
    private readonly IWebSocketLogParser _parser = new WebSocketLogParser();
    private readonly CancellationTokenSource _lifetime = new();
    private Task? _host;
    public string Status { get; private set; } = "Сервер остановлен.";
    public string CaptureDirectory { get; private set; } = string.Empty;
    public event Action<WebSocketLog>? Received;
    public event Action<string>? StatusChanged;
    public event Action<string>? TypeAdded;

    public IReadOnlyList<string> GetKnownTypes()
    {
        lock (_gate) return _knownTypes.OrderBy(type => type, StringComparer.Ordinal).ToArray();
    }

    public void RememberTypes(IEnumerable<string> types)
    {
        string[] added;
        lock (_gate)
        {
            if (!_typesLoaded) throw new InvalidOperationException("Каталог WebSocket-типов не загружен.");
            added = types.Distinct(StringComparer.Ordinal).Where(type => !_knownTypes.Contains(type)).ToArray();
            if (added.Length == 0) return;
            if (added.Any(string.IsNullOrWhiteSpace)) throw new ArgumentException("Не задано название WebSocket-типа.");
            var values = _knownTypes.Concat(added).OrderBy(type => type, StringComparer.Ordinal).ToArray();
            var temporary = _typesPath + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(values, AppJsonContext.Default.StringArray));
            File.Move(temporary, _typesPath, true);
            _knownTypes.UnionWith(added);
        }
        foreach (var type in added) TypeAdded?.Invoke(type);
    }

    private void LoadTypes()
    {
        var types = File.Exists(_typesPath)
            ? JsonSerializer.Deserialize(File.ReadAllText(_typesPath), AppJsonContext.Default.StringArray)
                ?? throw new InvalidDataException("В websocket-types.json отсутствует список типов.")
            : Array.Empty<string>();
        if (types.Any(string.IsNullOrWhiteSpace)) throw new InvalidDataException("Некорректный тип в websocket-types.json.");
        lock (_gate)
        {
            _knownTypes.UnionWith(types);
            _typesLoaded = true;
        }
    }
    public IReadOnlyList<WebSocketLog> GetSnapshot()
    {
        lock (_gate) return _entries.ToArray();
    }

    public void Start()
    {
        if (_host is not null) throw new InvalidOperationException("WebSocket-сервер уже запущен.");
        CaptureDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Loggepector", "WebSocketCaptures", DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N"));
        _host = RunAsync();
    }

    public void Stop() => _lifetime.Cancel();

    private void SetStatus(string value)
    {
        Status = value;
        StatusChanged?.Invoke(value);
    }

    private void WriteDiagnostic(string message, Exception? exception = null)
    {
        lock (_gate)
            File.AppendAllText(Path.Combine(CaptureDirectory, "events.log"),
                $"{DateTimeOffset.Now:O} {message}\n" + (exception is null ? string.Empty : exception + "\n"));
    }

    private async Task RunAsync()
    {
        try
        {
            Directory.CreateDirectory(CaptureDirectory);
            LoadTypes();
            await HostAsync(new Uri("ws://localhost:4242/"), CaptureDirectory, _ => Task.CompletedTask, SetStatus, _lifetime.Token);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { SetStatus("Сервер остановлен."); }
        catch (Exception exception)
        {
            SetStatus($"Ошибка WebSocket-сервера: {exception.Message}");
            WriteDiagnostic("Ошибка сервера", exception);
        }
    }

    private async Task PublishAsync(WebSocketCapture capture, long connection)
    {
        if (capture.Kind != "Text") return;
        var json = await File.ReadAllTextAsync(capture.Path).ConfigureAwait(false);
        WebSocketLog? entry;
        try
        {
            lock (_gate)
            {
                entry = _parser.Parse(capture, connection, json);
                if (entry is not null) _entries.Add(entry);
            }
        }
        catch (Exception exception)
        {
            WriteDiagnostic($"Ошибка разбора: клиент #{connection}, файл {capture.Path}", exception);
            SetStatus($"Ошибка разбора {Path.GetFileName(capture.Path)}: {exception.Message}. Подробности: events.log");
            entry = new WebSocketLog(capture.Sequence, connection, capture.Timestamp, "Без метаданных", "PARSE ERROR",
                exception.Message, new[] { new LogMessagePart(exception.Message, LogMessagePartKind.Text) }, json, capture.Path, null, string.Empty);
            lock (_gate) _entries.Add(entry);
        }
        if (entry is not null)
        {
            RememberTypes(new[] { entry.Type });
            Received?.Invoke(entry);
        }
    }

    private async Task HostAsync(Uri address, string directory, Func<WebSocketCapture, Task> received,
        Action<string> status, CancellationToken cancellationToken)
    {
        if (address.Scheme != "ws" || address.UserInfo.Length > 0 || address.AbsolutePath != "/" ||
            address.Query.Length > 0 || address.Fragment.Length > 0)
            throw new ArgumentException("Укажите адрес хоста в формате ws://localhost:4242/.");
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = Array.Empty<string>() });
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls(new UriBuilder(address) { Scheme = "http" }.Uri.GetLeftPart(UriPartial.Authority));
        await using var app = builder.Build();
        using var manifestGate = new SemaphoreSlim(1, 1);
        long sequence = 0;
        long connections = 0;
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(Path.Combine(directory, "connection.txt"),
            $"{DateTimeOffset.Now:O}\n{address}\n", cancellationToken).ConfigureAwait(false);
        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(20) });
        app.Run(async context =>
        {
            if (!context.WebSockets.IsWebSocketRequest)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await context.Response.WriteAsync("WebSocket endpoint", context.RequestAborted);
                return;
            }
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            var connection = Interlocked.Increment(ref connections);
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, context.RequestAborted);
            WriteDiagnostic($"Клиент #{connection} подключён");
            status($"Клиент #{connection} подключён. Приём сообщений…");
            try
            {
                await ReceiveAsync(socket, directory, () => Interlocked.Increment(ref sequence), connection,
                    manifestGate, async capture =>
                    {
                        await PublishAsync(capture, connection).ConfigureAwait(false);
                        await received(capture).ConfigureAwait(false);
                    }, lifetime.Token).ConfigureAwait(false);
                WriteDiagnostic($"Клиент #{connection} отключён: код {socket.CloseStatus}, причина {socket.CloseStatusDescription}");
                status($"Клиент #{connection} отключён. Сервер продолжает слушать {address}");
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
                WriteDiagnostic($"Приём клиента #{connection} отменён; остановка приложения: {cancellationToken.IsCancellationRequested}");
                if (cancellationToken.IsCancellationRequested && socket.State == WebSocketState.Open)
                {
                    using var closeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    try { await socket.CloseOutputAsync(WebSocketCloseStatus.EndpointUnavailable, "Application stopping", closeTimeout.Token); }
                    catch (Exception exception) when (exception is WebSocketException or OperationCanceledException)
                    { WriteDiagnostic($"Не удалось отправить закрытие клиенту #{connection}", exception); }
                }
            }
            catch (Exception exception)
            {
                WriteDiagnostic($"Ошибка соединения клиента #{connection}", exception);
                status($"Ошибка клиента #{connection}: {exception.Message}. Подробности: events.log. Сервер продолжает слушать.");
                if (socket.State == WebSocketState.Open)
                {
                    using var closeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    try { await socket.CloseOutputAsync(WebSocketCloseStatus.InternalServerError, "Processing failed; see events.log", closeTimeout.Token); }
                    catch (Exception closeException) when (closeException is WebSocketException or OperationCanceledException)
                    { WriteDiagnostic($"Не удалось отправить закрытие клиенту #{connection}", closeException); }
                }
            }
        });
        status($"Запуск сервера {address}…");
        await app.StartAsync(cancellationToken).ConfigureAwait(false);
        status($"Сервер слушает {address}. Ожидание клиентов…");
        try { await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false); }
        finally { await app.StopAsync(CancellationToken.None).ConfigureAwait(false); }
    }

    private static async Task ReceiveAsync(WebSocket socket, string directory, Func<long> nextSequence, long connection,
        SemaphoreSlim manifestGate, Func<WebSocketCapture, Task> received, CancellationToken cancellationToken)
    {
        var buffer = new byte[16384];
        while (!cancellationToken.IsCancellationRequested)
        {
            var result = await socket.ReceiveAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                await socket.CloseOutputAsync(socket.CloseStatus ?? WebSocketCloseStatus.NormalClosure, socket.CloseStatusDescription, cancellationToken).ConfigureAwait(false);
                return;
            }
            var timestamp = DateTimeOffset.Now;
            var kind = result.MessageType;
            var sequence = nextSequence();
            var fileName = $"{sequence:D8}." + (kind == WebSocketMessageType.Text ? "txt" : "bin");
            var path = Path.Combine(directory, fileName);
            using var preview = new MemoryStream();
            long length = 0;
            await using (var output = new FileStream(path + ".partial", FileMode.CreateNew, FileAccess.Write, FileShare.Read,
                             65536, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                while (true)
                {
                    if (result.MessageType != kind)
                        throw new InvalidDataException("Тип WebSocket-сообщения изменился между фрагментами.");
                    await output.WriteAsync(buffer.AsMemory(0, result.Count), cancellationToken).ConfigureAwait(false);
                    length += result.Count;
                    var count = Math.Min(result.Count, 65536 - (int)preview.Length);
                    if (count > 0) preview.Write(buffer, 0, count);
                    if (result.EndOfMessage) break;
                    result = await socket.ReceiveAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
                }
            }
            File.Move(path + ".partial", path);
            using var metadata = new MemoryStream();
            using (var writer = new Utf8JsonWriter(metadata))
            {
                writer.WriteStartObject();
                writer.WriteNumber("sequence", sequence);
                writer.WriteNumber("connection", connection);
                writer.WriteString("timestamp", timestamp);
                writer.WriteString("type", kind.ToString());
                writer.WriteNumber("bytes", length);
                writer.WriteString("file", fileName);
                writer.WriteEndObject();
            }
            await manifestGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await File.AppendAllTextAsync(Path.Combine(directory, "messages.jsonl"),
                    Encoding.UTF8.GetString(metadata.ToArray()) + "\n", cancellationToken).ConfigureAwait(false);
            }
            finally { manifestGate.Release(); }
            var display = kind == WebSocketMessageType.Text ? Encoding.UTF8.GetString(preview.ToArray())
                : Convert.ToHexString(preview.ToArray());
            if (length > preview.Length) display += "\n[Превью сокращено; полное сообщение сохранено в файле.]";
            await received(new WebSocketCapture(sequence, timestamp, kind.ToString(), length, path, display)).ConfigureAwait(false);
        }
    }
}
