#nullable enable
using FoliCon.Models.Protocol;
using FoliCon.Modules.Connectors;

namespace FoliCon.Modules.Protocol;

/// <summary>
/// Default implementation of <see cref="IDeepLinkDispatcher"/> with strict route validation and SSRF defenses.
/// </summary>
public partial class DeepLinkDispatcher : IDeepLinkDispatcher
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

    [GeneratedRegex(@"^[a-zA-Z0-9_.-]+/[a-zA-Z0-9_.-]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex RepoRegex();

    [GeneratedRegex(@"^[a-zA-Z0-9_-]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex SafeIdRegex();

    public DeepLinkRequest Parse(string uriString)
    {
        var request = new DeepLinkRequest { RawUri = uriString };

        if (string.IsNullOrWhiteSpace(uriString))
        {
            return request;
        }

        Uri uri;
        try
        {
            uri = new Uri(uriString.Trim());
        }
        catch (UriFormatException ex)
        {
            Logger.Warn(ex, "Malformed deeplink URI format: {Uri}", uriString);
            return request;
        }

        if (!string.Equals(uri.Scheme, "folicon", StringComparison.OrdinalIgnoreCase))
        {
            Logger.Warn("Rejected non-folicon protocol URI: {Scheme}", uri.Scheme);
            return request;
        }

        var host = uri.Host.ToLowerInvariant();
        var path = uri.AbsolutePath.Trim('/').ToLowerInvariant();
        var queryParams = ParseQueryParameters(uri.Query);

        if (HasDangerousPayload(queryParams))
        {
            return request;
        }

        if (host == "theme")
        {
            ParseThemeRoute(request, path, queryParams);
        }
        else if (host == "overlay")
        {
            ParseOverlayRoute(request, path, queryParams);
        }
        else if (host == "connector" && path == "install" && uri.UserInfo.Length == 0 && uri.IsDefaultPort &&
                 uri.Fragment.Length == 0)
        {
            ParseConnectorRoute(request, uri.Query, queryParams);
        }
        else if (host == "store")
        {
            ParseStoreRoute(request, queryParams);
        }

        return request;
    }

    private static bool HasDangerousPayload(Dictionary<string, string> queryParams)
    {
        foreach (var (k, v) in queryParams)
        {
            if (v.Contains("javascript:", StringComparison.OrdinalIgnoreCase) ||
                v.Contains("file:", StringComparison.OrdinalIgnoreCase) ||
                v.Contains(".."))
            {
                Logger.Warn("Deeplink query parameter '{Key}' contains dangerous payload: {Value}", k, v);
                return true;
            }
        }

        return false;
    }

    private static void ParseThemeRoute(DeepLinkRequest request, string path, Dictionary<string, string> queryParams)
    {
        if (path == "install")
        {
            request.Action = DeepLinkAction.ThemeInstall;
        }
        else if (path == "preview")
        {
            request.Action = DeepLinkAction.ThemePreview;
        }

        AssignTargetAndRepo(request, queryParams);
    }

    private static void ParseOverlayRoute(DeepLinkRequest request, string path, Dictionary<string, string> queryParams)
    {
        if (path == "install")
        {
            request.Action = DeepLinkAction.OverlayInstall;
        }

        AssignTargetAndRepo(request, queryParams);
    }

    private static void AssignTargetAndRepo(DeepLinkRequest request, Dictionary<string, string> queryParams)
    {
        if (queryParams.TryGetValue("id", out var targetId) && IsPackageId(targetId))
        {
            request.TargetId = targetId;
        }

        if (!queryParams.TryGetValue("repo", out var repo))
        {
            return;
        }
        if (RepoRegex().IsMatch(repo))
        {
            request.Repository = repo;
        }
        else
        {
            request.Action = DeepLinkAction.Unknown;
        }
    }

    internal static bool IsPackageId(string id) => SafeIdRegex().IsMatch(id);

    private static void ParseConnectorRoute(DeepLinkRequest request, string query,
        Dictionary<string, string> queryParams)
    {
        if (!queryParams.TryGetValue("id", out var id) || !DeclarativeConnectorDefinition.IsConnectorId(id) ||
            query.Count(character => character == '&') != queryParams.Count - 1)
        {
            return;
        }

        queryParams.TryGetValue("repo", out var repository);
        if (queryParams.Count != (repository == null ? 1 : 2) ||
            (repository != null && !IsConnectorRepository(repository)))
        {
            return;
        }

        request.TargetId = id;
        request.Repository = repository;
        request.Action = DeepLinkAction.ConnectorInstall;
    }

    internal static bool IsConnectorRepository(string repository) => repository.Length <= 140 && RepoRegex().IsMatch(repository) &&
        !repository.Contains("..", StringComparison.Ordinal) &&
        !repository.StartsWith("./", StringComparison.Ordinal) && !repository.EndsWith("/.", StringComparison.Ordinal);

    private static void ParseStoreRoute(DeepLinkRequest request, Dictionary<string, string> queryParams)
    {
        request.Action = DeepLinkAction.OpenStore;
        if (queryParams.TryGetValue("tab", out var tab))
        {
            request.StoreTab = tab.ToLowerInvariant();
        }
        if (queryParams.TryGetValue("search", out var search))
        {
            request.SearchQuery = search;
        }
    }

    public async Task<bool> DispatchAsync(DeepLinkRequest request, IDialogService dialogService)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(dialogService);

        if (!request.IsValid)
        {
            Logger.Warn("Cannot dispatch invalid deeplink request: {Uri}", request.RawUri);
            return false;
        }

        // Ensure execution on UI thread
        if (Application.Current != null && !Application.Current.Dispatcher.CheckAccess())
        {
            return await Application.Current.Dispatcher.InvokeAsync(() => DispatchAsync(request, dialogService)).Task.Unwrap();
        }

        BringAppToForeground();

        switch (request.Action)
        {
            case DeepLinkAction.ThemeInstall:
            case DeepLinkAction.ThemePreview:
            case DeepLinkAction.OverlayInstall:
            case DeepLinkAction.ConnectorInstall:
                return ShowPackageDialog(request, dialogService);

            case DeepLinkAction.OpenStore:
                var storeParams = new DialogParameters();
                if (!string.IsNullOrEmpty(request.StoreTab))
                {
                    storeParams.Add("tab", request.StoreTab);
                }
                if (!string.IsNullOrEmpty(request.SearchQuery))
                {
                    storeParams.Add("search", request.SearchQuery);
                }

                // Opens Unified FoliConStore (supports tab=themes or tab=overlays)
                dialogService.ShowDialog("FoliConStore", storeParams, _ => { });
                return true;

            default:
                return false;
        }
    }

    private static bool ShowPackageDialog(DeepLinkRequest request, IDialogService dialogService)
    {
        var targetType = request.Action switch
        {
            DeepLinkAction.ConnectorInstall => "Connector",
            DeepLinkAction.OverlayInstall => "Overlay",
            _ => "Theme"
        };
        if (string.IsNullOrWhiteSpace(request.TargetId))
        {
            Logger.Warn("{TargetType} deeplink missing 'id' parameter.", targetType);
            return false;
        }

        var connector = request.Action == DeepLinkAction.ConnectorInstall;
        if (connector && (!DeclarativeConnectorDefinition.IsConnectorId(request.TargetId) ||
            (request.Repository != null && !IsConnectorRepository(request.Repository))))
        {
            return false;
        }

        var parameters = new DialogParameters
        {
            { KnownDialogParameters.WindowName, nameof(DeepLinkInstallWindow) },
            { "TargetType", targetType },
            { "TargetId", request.TargetId }
        };
        if (!connector)
        {
            parameters.Add("Repository", request.Repository ?? StoreRepositories.Official);
            parameters.Add("IsPreviewOnly", request.Action == DeepLinkAction.ThemePreview);
        }
        else if (request.Repository != null)
        {
            parameters.Add("Repository", request.Repository);
        }

        dialogService.ShowDialog("DeepLinkInstallDialog", parameters, _ => { });
        return true;
    }

    private static void BringAppToForeground()
    {
        try
        {
            var mainWindow = Application.Current?.MainWindow;
            if (mainWindow != null)
            {
                if (mainWindow.WindowState == WindowState.Minimized)
                {
                    mainWindow.WindowState = WindowState.Normal;
                }

                mainWindow.Activate();
                mainWindow.Topmost = true;
                mainWindow.Topmost = false;
                mainWindow.Focus();
            }
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "Failed to bring MainWindow to foreground during deeplink dispatch.");
        }
    }

    private static Dictionary<string, string> ParseQueryParameters(string query)
    {
        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(query))
        {
            return parameters;
        }

        var trimmed = query.TrimStart('?');
        var pairs = trimmed.Split('&', StringSplitOptions.RemoveEmptyEntries);

        foreach (var pair in pairs)
        {
            var keyValue = pair.Split('=', 2);
            var key = Uri.UnescapeDataString(keyValue[0]);
            var value = keyValue.Length > 1 ? Uri.UnescapeDataString(keyValue[1]) : string.Empty;
            parameters[key] = value;
        }

        return parameters;
    }
}
