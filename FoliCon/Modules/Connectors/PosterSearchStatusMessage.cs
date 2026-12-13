namespace FoliCon.Modules.Connectors;

internal static class PosterSearchStatusMessage
{
    public static string Get(ConnectorSearchResult result, string title, ConnectorRegistry registry)
    {
        var isGameProvider = result.ConnectorId == ConnectorRegistry.IgdbId;
        var provider = registry.ProviderName(result.ConnectorId) ?? title;
        return result.Status switch
        {
            ConnectorSearchStatus.CredentialsMissing => LangProvider.GetLang("ConnectorCredentialsMissing").Format(provider),
            ConnectorSearchStatus.Unavailable when result.ConnectorId != null => Lang.ServiceNotConfigured.Format(provider),
            ConnectorSearchStatus.AuthenticationRequired => isGameProvider
                ? Lang.InvalidClientIdOrSecret
                : Lang.InvalidApiKey,
            ConnectorSearchStatus.RateLimited => Lang.CouldNotReachService.Format(provider, "HTTP 429"),
            ConnectorSearchStatus.InvalidQuery => LangProvider.GetLang("ConnectorInvalidQuery").Format(provider),
            ConnectorSearchStatus.Failed => Lang.CouldNotReachService.Format(provider, Lang.NetworkError),
            _ => Lang.NothingFoundFor.Format(title)
        };
    }
}
