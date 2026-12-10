#nullable enable

namespace FoliCon.Modules.Connectors;

internal sealed record ConnectorCredentialScope(string Id, string ApiOrigin, string Placement, string Name, string? ValuePrefix)
{
    public static ConnectorCredentialScope From(string id, string origin, ConnectorAuthentication auth) =>
        new(id, new Uri(origin).GetLeftPart(UriPartial.Authority), auth.Placement!,
            auth.Placement == "header" ? auth.Name!.ToLowerInvariant() : auth.Name!, auth.ValuePrefix);

    // Components are validated by the manifest loader and cannot contain the separator.
    public string StorageKey => string.Join('|', Id, ApiOrigin, Placement, Name, ValuePrefix ?? "");
}

internal sealed record ConnectorCredentialOption(ConnectorCredentialScope Scope, string DisplayName, string? PortalUrl)
{
    public override string ToString() => DisplayName;
}
