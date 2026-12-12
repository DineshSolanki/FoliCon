#nullable enable annotations

using STJ = System.Text.Json.Serialization;

namespace FoliCon.Modules.Configuration;

public sealed class StoredConnectorCredential
{
    [STJ.JsonConverter(typeof(DpapiEncryptingConverter))]
    public string? ApiKey { get; init; }
}
