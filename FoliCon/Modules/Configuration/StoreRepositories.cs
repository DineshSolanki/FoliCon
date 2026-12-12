#nullable enable
using FoliCon.Modules.Protocol;
using System.Security.Cryptography;
using System.Text;

namespace FoliCon.Modules.Configuration;

internal static class StoreRepositories
{
    internal const string Official = "DineshSolanki/FoliCon-Overlays";
    internal const int Limit = 16;
    private const string GitHubPrefix = "https://github.com/";

    internal static string? Parse(string? input)
    {
        var value = input?.Trim();
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        if (value.StartsWith(GitHubPrefix, StringComparison.OrdinalIgnoreCase))
        {
            value = value[GitHubPrefix.Length..].TrimEnd('/');
        }

        return DeepLinkDispatcher.IsConnectorRepository(value) ? value : null;
    }

    internal static string[] Normalize(IEnumerable<string>? repositories) =>
        repositories?.Select(Parse).OfType<string>()
            .Where(repository => !string.Equals(repository, Official, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(Limit).ToArray() ?? [];

    internal static Uri Root(string repository) => new($"https://raw.githubusercontent.com/{repository}/main/");

    internal static string CacheKey(string repository) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(repository.ToLowerInvariant())));
}
