#nullable enable

using STJ = System.Text.Json.Serialization;

namespace FoliCon.Modules.Configuration;

public sealed class StoredConnectorCredential
{
    [STJ.JsonConverter(typeof(StoredConnectorKeyConverter))]
    public string? ApiKey { get; init; }
}

internal sealed class StoredConnectorKeyConverter : DpapiEncryptingConverter
{
    public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        Decrypt(reader.GetString());
}
