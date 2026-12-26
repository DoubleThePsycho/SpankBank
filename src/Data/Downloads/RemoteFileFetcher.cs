using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace SpankBank.Data.Downloads;

/// <summary>A file fetched from a link and staged in the uploads folder; <paramref name="Token"/> is its file name there, like a file the page uploaded.</summary>
public sealed record RemoteFile(string Token, string Md5, long Size, string Ext, string Name);

/// <summary>The link cannot be used; the message is meant for the user.</summary>
public sealed class RemoteFetchException(string message) : Exception(message);

/// <summary>
/// Fetches the file behind a link the user pasted (an image address from a site that serves it without a login) into the uploads folder.
/// The server does the fetching, so it must not be turned against the network it sits in: only http(s), every address a name resolves to
/// has to be public (checked at connect time, so a name that changes its answer cannot slip through), redirects are followed by hand
/// and every hop is checked again, the size is capped, and the file's type comes from its first bytes, not from what the server claims.
/// </summary>
public sealed class RemoteFileFetcher : IDisposable
{
    public const long MaxBytes = 2L * 1024 * 1024 * 1024;
    private const int MaxRedirects = 5;
    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(60);

    private readonly HttpClient _http;
    private readonly Func<IPAddress, bool> _allowed;

    /// <param name="allowed">Which addresses may be connected to; public ones only unless a test says otherwise.</param>
    public RemoteFileFetcher(Func<IPAddress, bool>? allowed = null)
    {
        _allowed = allowed ?? IsPublic;
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(15),
            PooledConnectionLifetime = TimeSpan.FromMinutes(1),
            UseCookies = false,
            ConnectCallback = ConnectAsync,
        };
        _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    /// <summary>Not loopback, private, link-local, shared (CGNAT, which includes Tailscale), multicast or otherwise reserved.</summary>
    public static bool IsPublic(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any)
            || address.Equals(IPAddress.None) || address.Equals(IPAddress.IPv6None)) return false;

        var b = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            return !(b[0] == 0 || b[0] == 10 || b[0] == 127
                || (b[0] == 100 && b[1] is >= 64 and <= 127)
                || (b[0] == 169 && b[1] == 254)
                || (b[0] == 172 && b[1] is >= 16 and <= 31)
                || (b[0] == 192 && b[1] == 168)
                || (b[0] == 192 && b[1] == 0 && b[2] == 0)
                || (b[0] == 198 && b[1] is 18 or 19)
                || b[0] >= 224);
        }

        return !(address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast || address.IsIPv6UniqueLocal);
    }

    /// <summary>The file type of a file that starts with these bytes, or null when it is none that the site hosts.</summary>
    private static bool LooksLikeHtml(HttpResponseMessage response, ReadOnlySpan<byte> head)
        => response.Content.Headers.ContentType?.MediaType is "text/html" or "application/xhtml+xml" || head.TrimStart((byte)' ').TrimStart((byte)'\n').TrimStart((byte)'\r').StartsWith("<"u8);

    public static string? SniffExtension(ReadOnlySpan<byte> head)
    {
        if (head.Length >= 3 && head[0] == 0xFF && head[1] == 0xD8 && head[2] == 0xFF) return "jpg";
        if (head.Length >= 4 && head[0] == 0x89 && head[1] == 0x50 && head[2] == 0x4E && head[3] == 0x47) return "png";
        if (head.Length >= 4 && head[0] == (byte)'G' && head[1] == (byte)'I' && head[2] == (byte)'F' && head[3] == (byte)'8') return "gif";
        if (head.Length >= 12 && head[..4].SequenceEqual("RIFF"u8) && head[8..12].SequenceEqual("WEBP"u8)) return "webp";
        if (head.Length >= 4 && head[0] == 0x1A && head[1] == 0x45 && head[2] == 0xDF && head[3] == 0xA3) return "webm";
        if (head.Length >= 8 && head[4..8].SequenceEqual("ftyp"u8)) return "mp4";
        if (head.Length >= 3 && (head[0] is (byte)'F' or (byte)'C' or (byte)'Z') && head[1] == (byte)'W' && head[2] == (byte)'S') return "swf";
        return null;
    }

    public async Task<RemoteFile> FetchAsync(string address, string folder, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(address.Trim(), UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https"))
            throw new RemoteFetchException("That is not a web address (http or https).");

        Directory.CreateDirectory(folder);
        var part = Path.Combine(folder, $"{CustomPostStore.FilePrefix}{Guid.NewGuid():N}.part");
        try
        {
            for (var hop = 0; ; hop++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.UserAgent.ParseAdd("Mozilla/5.0 (X11; Linux x86_64) SpankBank/1.0");
                request.Headers.Accept.ParseAdd("image/*,video/*,*/*;q=0.5");
                // Image hosts often refuse a request that does not come from one of their own pages (hotlink protection).
                request.Headers.Referrer = new Uri(url.GetLeftPart(UriPartial.Authority) + "/");

                using var response = await SendAsync(request, cancellationToken);
                if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } location)
                {
                    if (hop >= MaxRedirects) throw new RemoteFetchException("That link redirects too many times.");
                    url = new Uri(url, location);
                    if (url.Scheme is not ("http" or "https")) throw new RemoteFetchException("That link redirects somewhere that is not a web address.");
                    continue;
                }
                if (!response.IsSuccessStatusCode)
                    throw new RemoteFetchException($"The server answered {(int)response.StatusCode} {response.ReasonPhrase}. The link may need a login or may have expired.");

                if (response.Content.Headers.ContentLength > MaxBytes)
                    throw new RemoteFetchException("That file is too large.");

                var (md5, size, ext) = await SaveAsync(response, part, cancellationToken);
                var token = CustomPostStore.NewToken(ext);
                File.Move(part, Path.Combine(folder, token));
                return new RemoteFile(token, md5, size, ext, NameOf(response, url, ext));
            }
        }
        catch
        {
            try { File.Delete(part); } catch (IOException) { }
            throw;
        }
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(30)); // until the headers arrive
            return await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new RemoteFetchException("The server did not answer in time.");
        }
        catch (HttpRequestException ex)
        {
            throw new RemoteFetchException(ex.InnerException is RemoteFetchException inner ? inner.Message : $"Could not reach that address: {ex.Message}");
        }
    }

    private const string NotAFileType = "That is not a file type the site hosts (jpg, png, gif, webp, webm, mp4, swf).";
    private const string WebPage = "That link is a web page, not a file. Copy the address of the image or video itself.";

    // The file's own first bytes decide what it is, not the Content-Type header: some hosts label real files text/html. A page is
    // recognised by its bytes (or, failing that, by a html header) only once they are known not to be a file.
    private static async Task<(string Md5, long Size, string Ext)> SaveAsync(HttpResponseMessage response, string part, CancellationToken cancellationToken)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        long size = 0;
        string? ext = null;
        var head = new byte[16];
        var headLength = 0;

        await using var source = await response.Content.ReadAsStreamAsync(cancellationToken);
        await using var file = File.Create(part);
        var buffer = new byte[81920];
        while (true)
        {
            using var stall = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            stall.CancelAfter(StallTimeout);
            int read;
            try { read = await source.ReadAsync(buffer, stall.Token); }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { throw new RemoteFetchException("The transfer stalled."); }
            if (read == 0) break;

            if (headLength < head.Length)
            {
                var take = Math.Min(read, head.Length - headLength);
                Array.Copy(buffer, 0, head, headLength, take);
                headLength += take;
            }
            if (ext is null && (headLength >= head.Length || size + read >= head.Length))
            {
                ext = SniffExtension(head.AsSpan(0, headLength)) ?? throw new RemoteFetchException(LooksLikeHtml(response, head.AsSpan(0, headLength)) ? WebPage : NotAFileType);
            }

            size += read;
            if (size > MaxBytes) throw new RemoteFetchException("That file is too large.");
            hash.AppendData(buffer, 0, read);
            await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }

        if (size == 0) throw new RemoteFetchException("The file is empty.");
        ext ??= SniffExtension(head.AsSpan(0, headLength)) ?? throw new RemoteFetchException(LooksLikeHtml(response, head.AsSpan(0, headLength)) ? WebPage : NotAFileType);
        return (Convert.ToHexStringLower(hash.GetHashAndReset()), size, ext);
    }

    private static string NameOf(HttpResponseMessage response, Uri url, string ext)
    {
        var name = response.Content.Headers.ContentDisposition?.FileNameStar ?? response.Content.Headers.ContentDisposition?.FileName;
        name = name?.Trim('"');
        if (string.IsNullOrWhiteSpace(name)) name = Uri.UnescapeDataString(Path.GetFileName(url.AbsolutePath));
        name = new string((name ?? "").Where(c => !Path.GetInvalidFileNameChars().Contains(c)).ToArray());
        if (string.IsNullOrWhiteSpace(name)) name = "file";
        return Path.HasExtension(name) ? name : $"{name}.{ext}";
    }

    private async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, cancellationToken);
        var allowed = addresses.Where(_allowed).ToArray();
        if (allowed.Length == 0)
            throw new RemoteFetchException("That address is not on the public internet, so it is not fetched.");

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(allowed, context.DnsEndPoint.Port, cancellationToken);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public void Dispose() => _http.Dispose();
}
