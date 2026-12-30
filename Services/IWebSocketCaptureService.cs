using System;
using System.Collections.Generic;
using Loggepector.Models;

namespace Loggepector.Services;

public interface IWebSocketCaptureService
{
    string Status { get; }
    string CaptureDirectory { get; }
    event Action<WebSocketLog>? Received;
    event Action<string>? StatusChanged;
    event Action<string>? TypeAdded;
    IReadOnlyList<string> GetKnownTypes();
    void RememberTypes(IEnumerable<string> types);
    IReadOnlyList<WebSocketLog> GetSnapshot();
    void Start();
    void Stop();
}
