using Loggepector.Models;

namespace Loggepector.Services;

public interface IWebSocketWindowSettingsService
{
    WebSocketWindowSettings[] Load();
    void Save(WebSocketWindowSettings[] windows);
}
