using System;
using Loggepector.Models;

namespace Loggepector.Services;

public interface IWebSocketLogParser
{
    WebSocketLog? Parse(WebSocketCapture capture, long connection, string json);
}
