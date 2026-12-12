#nullable enable

using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace FoliCon.Modules.Connectors;

internal sealed class DeclarativeConnectorTransport(HttpClient? httpClient = null)
{
    private const int MaxJsonBytes = 1024 * 1024;
    private const int MaxImageBytes = 8 * 1024 * 1024;
    private const long MaxImagePixels = 12_000_000;
    private static readonly string UserAgent =
        $"FoliCon/{typeof(DeclarativeConnectorTransport).Assembly.GetName().Version!.ToString(3)} (https://folicon.app)";
    private static readonly HttpClient SharedClient = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        UseCookies = false,
        ConnectCallback = ConnectToPublicAddressAsync,
        MaxConnectionsPerServer = 4,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli
    }) { Timeout = Timeout.InfiniteTimeSpan };
    private readonly HttpClient _client = httpClient ?? SharedClient;
    private static readonly Lazy<string> PreviewDirectory = new(CreatePreviewDirectory);
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

    public Task<byte[]> GetJsonAsync(Uri uri, Uri origin, CancellationToken token) =>
        ReadAsync(uri, origin, new(MaxJsonBytes, []), token);

    public Task<byte[]> GetArtworkJsonAsync(Uri uri, Uri origin, IReadOnlyList<ConnectorArtworkRedirect> redirectRules,
        CancellationToken token) => ReadAsync(uri, origin, new(MaxJsonBytes, redirectRules), token);

    public Task<byte[]> PostGraphQlAsync(Uri uri, Uri origin, string body, CancellationToken token) =>
        ReadAsync(uri, origin, new(MaxJsonBytes, [], GraphQlBody: body), token);

    public Task<byte[]> GetDefinitionAsync(Uri uri, Uri origin, CancellationToken token) =>
        ReadAsync(uri, origin, new(DeclarativeConnectorDefinition.MaxDefinitionBytes, []), token);

    public async Task<byte[]> GetAuthenticatedJsonAsync(Uri uri, Uri origin, ConnectorAuthentication auth, string key,
        CancellationToken token)
    {
        if (!IsOnOrigin(uri, origin) || auth.Type != "apiKey" || !auth.IsValid())
        {
            throw new InvalidDataException("Connector credentials require their approved HTTPS API origin.");
        }

        if (string.IsNullOrEmpty(key) || key.Length > 256 || key.Any(char.IsWhiteSpace) || key.Any(char.IsControl))
        {
            throw new InvalidDataException("The connector API key has an invalid format.");
        }

        if (auth.Placement == "query")
        {
            var query = uri.Query.TrimStart('?');
            uri = new UriBuilder(uri)
            {
                Query = (query.Length == 0 ? "" : query + "&") + $"{auth.Name}={Uri.EscapeDataString(key)}"
            }.Uri;
        }

        try
        {
            KeyValuePair<string, string>? header = auth.Placement == "header"
                ? KeyValuePair.Create(auth.Name!, (auth.ValuePrefix ?? "") + key)
                : null;
            return await ReadAsync(uri, origin, new(MaxJsonBytes, [], Authenticated: true, CredentialHeader: header), token)
                .ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            // The underlying request may contain credentials in its URL or headers.
            throw new HttpRequestException("The authenticated connector request failed.", null, ex.StatusCode);
        }
        catch (IOException)
        {
            throw new HttpRequestException("The authenticated connector response could not be read.");
        }
    }
    public async Task<string> CachePreviewAsync(Uri uri, Uri origin, IReadOnlyList<ConnectorArtworkRedirect> redirectRules,
        CancellationToken token, bool original = false)
    {
        var key = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(uri.AbsoluteUri)));
        var path = Path.Combine(PreviewDirectory.Value, key + (original ? "-original.jpg" : ".jpg"));
        if (File.Exists(path))
        {
            return path;
        }

        var purpose = original ? ImagePurpose.OriginalPreview : ImagePurpose.Thumbnail;
        await DownloadImageAsync(uri, origin, path, redirectRules, purpose, token).ConfigureAwait(false);
        return path;
    }

    public Task DownloadPosterAsync(Uri uri, Uri origin, string destination,
        IReadOnlyList<ConnectorArtworkRedirect> redirectRules, CancellationToken token) =>
        DownloadImageAsync(uri, origin, destination, redirectRules, ImagePurpose.Icon, token);

    private enum ImagePurpose { Thumbnail, Icon, OriginalPreview }

    private async Task DownloadImageAsync(Uri uri, Uri origin, string destination,
        IReadOnlyList<ConnectorArtworkRedirect> redirectRules, ImagePurpose purpose, CancellationToken token)
    {
        var stagingPath = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var output = new FileStream(stagingPath, FileMode.CreateNew, FileAccess.ReadWrite,
                FileShare.None, bufferSize: 8192, useAsync: true))
            {
                await CopyResponseAsync(uri, origin, output, new(purpose == ImagePurpose.Thumbnail ? MaxImageBytes : null, redirectRules, IsImage: true),
                    token).ConfigureAwait(false);
                ValidateImage(output, enforcePixelLimit: purpose != ImagePurpose.OriginalPreview);
            }

            token.ThrowIfCancellationRequested();
            File.Move(stagingPath, destination, overwrite: true);
        }
        finally
        {
            File.Delete(stagingPath);
        }
    }

    private static void ValidateImage(Stream input, bool enforcePixelLimit)
    {
        Span<byte> signature = stackalloc byte[4];
        input.Position = 0;
        if (input.ReadAtLeast(signature, signature.Length, throwOnEndOfStream: false) < signature.Length)
        {
            throw new InvalidDataException("Incomplete connector image.");
        }

        input.Position = 0;
        BitmapDecoder decoder = signature switch
        {
            [0xff, 0xd8, ..] => new JpegBitmapDecoder(input, BitmapCreateOptions.DelayCreation, BitmapCacheOption.OnDemand),
            [0x89, 0x50, 0x4e, 0x47] => new PngBitmapDecoder(input, BitmapCreateOptions.DelayCreation, BitmapCacheOption.OnDemand),
            _ => throw new InvalidDataException("Unsupported connector image format.")
        };
        var frame = decoder.Frames[0];
        if (enforcePixelLimit && (long)frame.PixelWidth * frame.PixelHeight > MaxImagePixels)
        {
            throw new InvalidDataException("Connector image dimensions exceed the limit.");
        }
    }

    private sealed record RequestOptions(int? ByteLimit, IReadOnlyList<ConnectorArtworkRedirect> RedirectRules,
        bool IsImage = false, bool Authenticated = false, KeyValuePair<string, string>? CredentialHeader = null,
        string? GraphQlBody = null)
    {
        public bool AllowsRedirects => !Authenticated && GraphQlBody == null;
    }

    private async Task<byte[]> ReadAsync(Uri uri, Uri origin, RequestOptions options, CancellationToken token)
    {
        using var output = new MemoryStream();
        await CopyResponseAsync(uri, origin, output, options, token).ConfigureAwait(false);
        return output.ToArray();
    }

    private async Task CopyResponseAsync(Uri uri, Uri origin, Stream output, RequestOptions options,
        CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(options.ByteLimit == null ? 60 : 15));
        try
        {
            for (var redirects = 0; redirects <= 2; redirects++)
            {
                if (!IsAllowedDestination(uri, origin, redirects > 0, options.RedirectRules))
                {
                    throw new InvalidDataException("The connector request left its declared HTTPS origin.");
                }

                using var request = CreateRequest(uri, options);
                using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead,
                    deadline.Token).ConfigureAwait(false);
                if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } location)
                {
                    if (!options.AllowsRedirects)
                    {
                        throw new InvalidDataException("The API request does not allow redirects.");
                    }

                    uri = new Uri(uri, location);
                    continue;
                }

                response.EnsureSuccessStatusCode();
                await CopyBodyAsync(response.Content, output, options, deadline.Token).ConfigureAwait(false);
                return;
            }

            throw new InvalidDataException("Too many connector redirects.");
        }
        catch (OperationCanceledException ex) when (!token.IsCancellationRequested)
        {
            throw new HttpRequestException("The connector request timed out.", ex);
        }
    }

    private static HttpRequestMessage CreateRequest(Uri uri, RequestOptions options)
    {
        var request = new HttpRequestMessage(options.GraphQlBody == null ? HttpMethod.Get : HttpMethod.Post, uri);
        if (options.GraphQlBody != null)
        {
            request.Content = new StringContent(options.GraphQlBody, System.Text.Encoding.UTF8, "application/json");
        }
        if (options.CredentialHeader is { } header &&
            !request.Headers.TryAddWithoutValidation(header.Key, header.Value))
        {
            request.Dispose();
            throw new InvalidDataException("The connector API-key header could not be added.");
        }

        request.Headers.UserAgent.ParseAdd(UserAgent);
        return request;
    }

    private static async Task CopyBodyAsync(HttpContent content, Stream output, RequestOptions options,
        CancellationToken token)
    {
        if (options.IsImage && content.Headers.ContentType?.MediaType is not ("image/jpeg" or "image/png") ||
            content.Headers.ContentLength > options.ByteLimit)
        {
            throw new InvalidDataException("Invalid connector response type or size.");
        }

        await using var stream = await OpenBodyStreamAsync(content, token).ConfigureAwait(false);
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
        var buffer = new byte[8192];
        long total = 0;
        int read;
        while ((read = await ReadBodyChunkAsync(stream, buffer, idle).ConfigureAwait(false)) > 0)
        {
            total += read;
            if (total > options.ByteLimit)
            {
                throw new InvalidDataException("Connector response exceeds the size limit.");
            }

            await output.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
        }
    }

    private static async Task<Stream> OpenBodyStreamAsync(HttpContent content, CancellationToken token)
    {
        try
        {
            return await content.ReadAsStreamAsync(token).ConfigureAwait(false);
        }
        catch (IOException ex)
        {
            token.ThrowIfCancellationRequested();
            throw new HttpRequestException("The connector response could not be opened.", ex);
        }
    }

    private static async ValueTask<int> ReadBodyChunkAsync(Stream stream, Memory<byte> buffer, CancellationTokenSource idle)
    {
        idle.CancelAfter(TimeSpan.FromSeconds(15));
        var token = idle.Token;
        try
        {
            return await stream.ReadAsync(buffer, token).ConfigureAwait(false);
        }
        catch (IOException ex)
        {
            token.ThrowIfCancellationRequested();
            throw new HttpRequestException("The connector response could not be read.", ex);
        }
    }

    internal static bool IsPublicHttpsUri(Uri uri) => uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps &&
        uri.IsDefaultPort && uri.HostNameType == UriHostNameType.Dns && uri.IdnHost.Contains('.') &&
        uri.UserInfo.Length == 0 && uri.Fragment.Length == 0;

    internal static bool IsOnOrigin(Uri uri, Uri origin) =>
        IsPublicHttpsUri(uri) && uri.IdnHost.Equals(origin.IdnHost, StringComparison.OrdinalIgnoreCase) &&
        uri.Port == origin.Port;

    internal static bool IsAllowedDestination(Uri uri, Uri origin, bool isArtworkRedirect,
        IReadOnlyList<ConnectorArtworkRedirect> rules) =>
        IsOnOrigin(uri, origin) ||
        isArtworkRedirect && IsPublicHttpsUri(uri) && rules.Any(rule => rule.Matches(uri));

    private static async ValueTask<Stream> ConnectToPublicAddressAsync(SocketsHttpConnectionContext context,
        CancellationToken token)
    {
        var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, token).ConfigureAwait(false);
        SocketException? failure = null;
        foreach (var address in addresses.Where(IsPublicAddress))
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                // Connect to the checked address so DNS is not resolved again after validation.
                await socket.ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), token).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException ex)
            {
                socket.Dispose();
                failure = ex;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        throw new HttpRequestException("The connector could not reach a public network address.", failure);
    }

    internal static bool IsPublicAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        var bytes = address.GetAddressBytes();
        return bytes.Length == 4
            ? bytes[0] is > 0 and < 224 and not (10 or 127) &&
              (bytes[0], bytes[1], bytes[2]) is not
                  ((100, >= 64 and <= 127, _) or (169, 254, _) or (172, >= 16 and <= 31, _) or
                   (192, 168, _) or (192, 0, _) or (192, 88, 99) or (198, 18 or 19, _) or
                   (198, 51, 100) or (203, 0, 113))
            : (bytes[0] & 0xe0) == 0x20 &&
              (bytes[0], bytes[1], bytes[2], bytes[3]) is not
                  ((0x20, 0x01, <= 0x01, _) or (0x20, 0x01, 0x0d, 0xb8) or (0x20, 0x02, _, _) or (0x3f, 0xff, _, _));
    }

    private static string CreatePreviewDirectory() =>
        Directory.CreateTempSubdirectory("folicon-connector-artwork-").FullName;

    public static void CleanUpPreviews()
    {
        if (!PreviewDirectory.IsValueCreated)
        {
            return;
        }

        try
        {
            Directory.Delete(PreviewDirectory.Value, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Debug(ex, "Could not remove temporary connector artwork");
        }
    }
}
