using Newtonsoft.Json;
using Newtonsoft.Json.Converters;

namespace SteamDroplerApi.Core.Configs;

[JsonConverter(typeof(StringEnumConverter))]
public enum RunOrder
{
    UpdateTimeAsc,
    UpdateTimeDesc,
    NameAsc,
    NameDesc,
    LastDropAsc,
    Random
}
