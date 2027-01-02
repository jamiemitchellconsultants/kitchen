using System.Net;
using System.Net.Sockets;

namespace Kitchen.Api;

/// <summary>Why a page couldn't be fetched or read, in words to show the user.</summary>
public sealed class PageException(string message, Exception? inner = null) : Exception(message, inner)
{
    public static PageException CannotRead(Exception? inner = null) => new("That page couldn't be read. Type the details in yourself.", inner);
}

/// <summary>
/// Fetches one product page when asked. It only talks to public web servers, so that a link, or a redirect
/// from one, can't be used to reach other machines on your network.
/// </summary>
public sealed class PageFetcher : IDisposable
{
    private readonly HttpClient http;

    public PageFetcher() : this(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
        UseCookies = false,
        UseProxy = false,
        MaxAutomaticRedirections = 5,
        ConnectCallback = Connect,
    })
    {
    }

    /// <summary>For tests, which answer without a network.</summary>
    internal PageFetcher(HttpMessageHandler handler)
    {
        http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20), MaxResponseContentBufferSize = 10_000_000 };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (compatible; KitchenPlanner/1.0)");
        http.DefaultRequestHeaders.Accept.ParseAdd("text/html,application/xhtml+xml");
        http.DefaultRequestHeaders.AcceptLanguage.ParseAdd("en-GB,en;q=0.8");
    }

    public async Task<(Stream Html, Uri Address)> Fetch(Uri address, CancellationToken cancel)
    {
        try
        {
            using var response = await http.GetAsync(address, cancel);
            if (!response.IsSuccessStatusCode)
                throw new PageException($"{address.Host} didn't give us the page (error {(int)response.StatusCode}).");
            if (response.Content.Headers.ContentType?.MediaType is not ("text/html" or "application/xhtml+xml"))
                throw new PageException("That link isn't a web page.");
            return (new MemoryStream(await response.Content.ReadAsByteArrayAsync(cancel)), response.RequestMessage!.RequestUri!);
        }
        catch (HttpRequestException e)
        {
            throw e.InnerException as PageException ?? new PageException($"{address.Host} couldn't be reached.", e);
        }
        catch (TaskCanceledException e) when (!cancel.IsCancellationRequested)
        {
            throw new PageException($"{address.Host} took too long to answer.", e);
        }
    }

    private static async ValueTask<Stream> Connect(SocketsHttpConnectionContext context, CancellationToken cancel)
    {
        var (host, port) = (context.DnsEndPoint.Host, context.DnsEndPoint.Port);
        var addresses = (await Dns.GetHostAddressesAsync(host, cancel)).Where(IsPublic).ToArray();
        if (addresses.Length == 0 || port is not (80 or 443))
            throw new PageException($"{host} isn't a public website.");

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(addresses, port, cancel);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public static bool IsPublic(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
            return (address.GetAddressBytes()[0] & 0xE0) == 0x20 // 2000::/3, the public range
                && !address.IsIPv6Teredo && !(address.GetAddressBytes() is [0x20, 0x02, ..]); // these wrap an IPv4 address
        return address.GetAddressBytes() switch
        {
            [0 or 10 or 127, ..] or [>= 224, ..] => false,
            [100, >= 64 and <= 127, ..] or [169, 254, ..] or [172, >= 16 and <= 31, ..] => false,
            [192, 168, ..] or [192, 0, 0 or 2, _] or [198, 18 or 19, ..] or [198, 51, 100, _] or [203, 0, 113, _] => false,
            _ => true,
        };
    }

    public void Dispose() => http.Dispose();
}
