using System;
using System.IO;
using System.Text.Json;
using Loggepector.Models;

namespace Loggepector.Services;

public sealed class WebSocketWindowSettingsService : IWebSocketWindowSettingsService
{
    private readonly string _path = Path.Combine(AppContext.BaseDirectory, "websocket-windows.json");

    public WebSocketWindowSettings[] Load()
    {
        if (!File.Exists(_path)) return [];
        var windows = JsonSerializer.Deserialize(File.ReadAllText(_path), AppJsonContext.Default.WebSocketWindowSettingsArray)
            ?? throw new InvalidDataException("В websocket-windows.json отсутствует список окон.");
        foreach (var window in windows)
            if (window is null || !double.IsFinite(window.Width) || !double.IsFinite(window.Height) ||
                window.Width <= 0 || window.Height <= 0 || window.State is not ("Normal" or "Maximized" or "FullScreen") ||
                window.TypePreset is not (null or "IC" or "OOC") || window.Query is null || window.FindText is null ||
                window.TypeFilters is null || window.Badges is null)
                throw new InvalidDataException("Некорректные настройки окна в websocket-windows.json.");
        return windows;
    }

    public void Save(WebSocketWindowSettings[] windows)
    {
        var temporary = _path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(windows, AppJsonContext.Default.WebSocketWindowSettingsArray));
        File.Move(temporary, _path, true);
    }
}
