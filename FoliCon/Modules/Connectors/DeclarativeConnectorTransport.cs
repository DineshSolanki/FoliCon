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
    private static readonly HttpClient SharedClient = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        UseCookies = false,
        ConnectCallback = ConnectToPublicAddressAsync,
        MaxConnectionsPerServer = 2,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli
    }) { Timeout = Timeout.InfiniteTimeSpan };
    private readonly HttpClient _client = httpClient ?? SharedClient;
    private static readonly Lazy<string> PreviewDirectory = new(CreatePreviewDirectory);
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

    public Task<byte[]> GetJsonAsync(Uri uri, Uri origin, CancellationToken token) =>
        ReadAsync(uri, origin, MaxJsonBytes, image: false, [], token);

    public Task<byte[]> GetDefinitionAsync(Uri uri, Uri origin, CancellationToken token) =>
        ReadAsync(uri, origin, DeclarativeConnectorDefinition.MaxDefinitionBytes, image: false, [], token);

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
            return await ReadAsync(uri, origin, MaxJsonBytes, image: false, [], token, authenticated: true, header)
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
        CancellationToken token)
    {
        var key = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(uri.AbsoluteUri)));
        var path = Path.Combine(PreviewDirectory.Value, key + ".jpg");
        if (File.Exists(path))
        {
            return path;
        }

        await DownloadImageAsync(uri, origin, path, redirectRules, token).ConfigureAwait(false);
        return path;
    }

    public async Task DownloadImageAsync(Uri uri, Uri origin, string destination,
        IReadOnlyList<ConnectorArtworkRedirect> redirectRules, CancellationToken token)
    {
        var bytes = await ReadAsync(uri, origin, MaxImageBytes, image: true, redirectRules, token).ConfigureAwait(false);
        using var input = new MemoryStream(bytes, writable: false);
        BitmapDecoder decoder = bytes is [0xff, 0xd8, ..]
            ? new JpegBitmapDecoder(input, BitmapCreateOptions.DelayCreation, BitmapCacheOption.OnDemand)
            : bytes is [0x89, 0x50, 0x4e, 0x47, ..]
                ? new PngBitmapDecoder(input, BitmapCreateOptions.DelayCreation, BitmapCacheOption.OnDemand)
                : throw new InvalidDataException("Unsupported connector image format.");
        var frame = decoder.Frames[0];
        if ((long)frame.PixelWidth * frame.PixelHeight > MaxImagePixels)
        {
            throw new InvalidDataException("Connector image dimensions exceed the limit.");
        }

        var stagingPath = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(stagingPath, bytes, token).ConfigureAwait(false);
            File.Move(stagingPath, destination, overwrite: true);
        }
        finally
        {
            File.Delete(stagingPath);
        }
    }

    private async Task<byte[]> ReadAsync(Uri uri, Uri origin, int byteLimit, bool image,
        IReadOnlyList<ConnectorArtworkRedirect> redirectRules, CancellationToken token, bool authenticated = false,
        KeyValuePair<string, string>? credentialHeader = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            for (var redirects = 0; redirects <= 2; redirects++)
            {
                if (!IsAllowedDestination(uri, origin, image && redirects > 0, redirectRules))
                {
                    throw new InvalidDataException("The connector request left its declared HTTPS origin.");
                }

                using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                if (credentialHeader is { } header &&
                    !request.Headers.TryAddWithoutValidation(header.Key, header.Value))
                {
                    throw new InvalidDataException("The connector API-key header could not be added.");
                }

                request.Headers.UserAgent.ParseAdd("FoliCon/5.4 (+https://folicon.app)");
                using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead,
                    deadline.Token).ConfigureAwait(false);
                if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } location)
                {
                    if (authenticated)
                    {
                        throw new InvalidDataException("The authenticated API request was redirected.");
                    }

                    uri = new Uri(uri, location);
                    continue;
                }

                response.EnsureSuccessStatusCode();
                if (image && response.Content.Headers.ContentType?.MediaType is not ("image/jpeg" or "image/png") ||
                    response.Content.Headers.ContentLength > byteLimit)
                {
                    throw new InvalidDataException("Invalid connector response type or size.");
                }

                await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
                using var output = new MemoryStream();
                var buffer = new byte[8192];
                int read;
                while ((read = await stream.ReadAsync(buffer, deadline.Token).ConfigureAwait(false)) > 0)
                {
                    if (output.Length + read > byteLimit)
                    {
                        throw new InvalidDataException("Connector response exceeds the size limit.");
                    }

                    output.Write(buffer, 0, read);
                }

                return output.ToArray();
            }

            throw new InvalidDataException("Too many connector redirects.");
        }
        catch (OperationCanceledException ex) when (!token.IsCancellationRequested)
        {
            throw new HttpRequestException("The connector request timed out.", ex);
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
