using System.Text.Json.Serialization;

namespace Loggepector.Models;

[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(WebSocketWindowSettings[]))]
[JsonSerializable(typeof(MapCacheState))]
[JsonSerializable(typeof(MapToolsSettings))]
[JsonSerializable(typeof(MapTileManifest))]
internal partial class AppJsonContext : JsonSerializerContext
{
}
