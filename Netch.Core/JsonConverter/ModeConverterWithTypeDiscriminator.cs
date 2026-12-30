using System.Text.Json;
using System.Text.Json.Serialization;
using Netch.Models.Modes;
using Netch.Models.Modes.ProcessMode;
using Netch.Models.Modes.ShareMode;
using Netch.Models.Modes.TunMode;
using Netch.Models.Modes.WebProxyMode;

namespace Netch.JsonConverter;

public class ModeConverterWithTypeDiscriminator : JsonConverter<Mode>
{
    public override Mode? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var jsonElement = JsonElement.ParseValue(ref reader);

        var modeTypePropertyName = JsonNamingPolicy.CamelCase.ConvertName(nameof(Mode.Type));
        if (!jsonElement.TryGetProperty(modeTypePropertyName, out var modeTypeToken))
            throw new JsonException();

        var modeTypeEnum = modeTypeToken.ValueKind switch
        {
            JsonValueKind.Number => (ModeType)modeTypeToken.GetInt32(),
            JsonValueKind.String when Enum.TryParse<ModeType>(modeTypeToken.GetString(), out var type) => type,
            _ => throw new JsonException()
        };

        var modeType = modeTypeEnum switch
        {
            ModeType.ProcessMode => typeof(Redirector),
            ModeType.TunMode => typeof(TunMode),
            ModeType.ShareMode => typeof(ShareMode),
            ModeType.WebProxyMode => typeof(WebProxyMode),
            _ => throw new JsonException("Unknown mode type.")
        };

        return (Mode?)jsonElement.Deserialize(options.GetTypeInfo(modeType));
    }

    public override void Write(Utf8JsonWriter writer, Mode value, JsonSerializerOptions options)
    {
        JsonSerializer.Serialize(writer, value, options.GetTypeInfo(value.GetType()));
    }
}