using System.Net;
using System.Security.Cryptography;
using SpankBank.Data.Downloads;

namespace SpankBank.Tests;

public class RemoteFileFetcherTests : IDisposable
{
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10];

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "spankbank-remote-" + Guid.NewGuid().ToString("N"));
    private readonly HttpListener _listener = new();
    private readonly string _base;
    private readonly Task _serving;

    public RemoteFileFetcherTests()
    {
        var port = new Random().Next(20000, 40000);
        _base = $"http://127.0.0.1:{port}/";
        _listener.Prefixes.Add(_base);
        _listener.Start();
        _serving = Task.Run(async () =>
        {
            while (_listener.IsListening)
            {
                HttpListenerContext context;
                try { context = await _listener.GetContextAsync(); }
                catch (Exception) { return; }
                Handle(context);
            }
        });
    }

    public void Dispose()
    {
        _listener.Close();
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { }
    }

    private static void Handle(HttpListenerContext context)
    {
        var response = context.Response;
        switch (context.Request.Url!.AbsolutePath)
        {
            case "/pics/cat.png":
                response.ContentType = "application/octet-stream"; // the type the server claims does not matter
                response.OutputStream.Write(Png);
                break;
            case "/mislabelled.png":
                response.ContentType = "text/html"; // a real file that its host labels as a page
                response.OutputStream.Write(Png);
                break;
            case "/hop":
                response.StatusCode = 302;
                response.RedirectLocation = "/pics/cat.png";
                break;
            case "/loop":
                response.StatusCode = 302;
                response.RedirectLocation = "/loop";
                break;
            case "/page":
                response.ContentType = "text/html";
                response.OutputStream.Write("<html></html>"u8);
                break;
            case "/notimage":
                response.ContentType = "image/png"; // claims to be an image, is not
                response.OutputStream.Write("just some text, not a picture"u8);
                break;
            default:
                response.StatusCode = 404;
                break;
        }
        response.Close();
    }

    private static RemoteFileFetcher AllowingEverything() => new(_ => true);

    [Fact]
    public async Task A_link_to_a_file_is_staged_with_its_md5_and_a_type_taken_from_its_bytes()
    {
        using var fetcher = AllowingEverything();

        var file = await fetcher.FetchAsync(_base + "pics/cat.png", _folder, CancellationToken.None);

        Assert.Equal("png", file.Ext);
        Assert.Equal(Png.Length, file.Size);
        Assert.Equal(Convert.ToHexStringLower(MD5.HashData(Png)), file.Md5);
        Assert.Equal("cat.png", file.Name);
        Assert.True(CustomPostStore.IsToken(file.Token));
        Assert.Equal(Png, File.ReadAllBytes(Path.Combine(_folder, file.Token)));
        Assert.Empty(Directory.GetFiles(_folder, "*.part"));
    }

    [Fact]
    public async Task A_file_labelled_as_html_is_still_a_file()
    {
        using var fetcher = AllowingEverything();
        Assert.Equal("png", (await fetcher.FetchAsync(_base + "mislabelled.png", _folder, CancellationToken.None)).Ext);
    }

    [Fact]
    public async Task A_redirect_is_followed_and_a_redirect_loop_is_not()
    {
        using var fetcher = AllowingEverything();

        Assert.Equal("png", (await fetcher.FetchAsync(_base + "hop", _folder, CancellationToken.None)).Ext);
        var ex = await Assert.ThrowsAsync<RemoteFetchException>(() => fetcher.FetchAsync(_base + "loop", _folder, CancellationToken.None));
        Assert.Contains("redirects", ex.Message);
    }

    [Theory]
    [InlineData("page", "web page")]
    [InlineData("notimage", "not a file type")]
    [InlineData("missing", "404")]
    public async Task Links_that_are_not_files_are_refused_and_leave_nothing_behind(string path, string expected)
    {
        using var fetcher = AllowingEverything();

        var ex = await Assert.ThrowsAsync<RemoteFetchException>(() => fetcher.FetchAsync(_base + path, _folder, CancellationToken.None));

        Assert.Contains(expected, ex.Message);
        Assert.Empty(Directory.GetFiles(_folder));
    }

    [Theory]
    [InlineData("ftp://example.org/a.png")]
    [InlineData("file:///etc/passwd")]
    [InlineData("not a link")]
    public async Task Only_web_addresses_are_accepted(string address)
    {
        using var fetcher = AllowingEverything();
        await Assert.ThrowsAsync<RemoteFetchException>(() => fetcher.FetchAsync(address, _folder, CancellationToken.None));
    }

    [Fact]
    public async Task The_server_never_connects_to_its_own_network()
    {
        using var fetcher = new RemoteFileFetcher(); // the real rule: public addresses only

        var ex = await Assert.ThrowsAsync<RemoteFetchException>(() => fetcher.FetchAsync(_base + "pics/cat.png", _folder, CancellationToken.None));

        Assert.Contains("not on the public internet", ex.Message);
    }

    [Theory]
    [InlineData("127.0.0.1", false)]
    [InlineData("10.1.2.3", false)]
    [InlineData("172.16.0.1", false)]
    [InlineData("172.32.0.1", true)]
    [InlineData("192.168.1.10", false)]
    [InlineData("169.254.169.254", false)]
    [InlineData("100.64.0.1", false)]   // shared address space: Tailscale
    [InlineData("100.128.0.1", true)]
    [InlineData("0.0.0.0", false)]
    [InlineData("224.0.0.1", false)]
    [InlineData("93.184.216.34", true)]
    [InlineData("::1", false)]
    [InlineData("fe80::1", false)]
    [InlineData("fd00::1", false)]
    [InlineData("::ffff:10.0.0.1", false)]  // a private IPv4 address written as IPv6
    [InlineData("::ffff:93.184.216.34", true)]
    [InlineData("2606:2800:220:1:248:1893:25c8:1946", true)]
    public void Only_public_addresses_may_be_connected_to(string address, bool expected)
        => Assert.Equal(expected, RemoteFileFetcher.IsPublic(IPAddress.Parse(address)));

    [Theory]
    [InlineData(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 }, "jpg")]
    [InlineData(new byte[] { 0x89, 0x50, 0x4E, 0x47 }, "png")]
    [InlineData(new byte[] { 0x47, 0x49, 0x46, 0x38, 0x39, 0x61 }, "gif")]
    [InlineData(new byte[] { 0x1A, 0x45, 0xDF, 0xA3 }, "webm")]
    [InlineData(new byte[] { 0, 0, 0, 0x18, 0x66, 0x74, 0x79, 0x70, 0x69, 0x73, 0x6F, 0x6D }, "mp4")]
    [InlineData(new byte[] { 0x43, 0x57, 0x53, 9 }, "swf")]
    [InlineData(new byte[] { 0x3C, 0x68, 0x74, 0x6D, 0x6C }, null)]
    public void The_type_comes_from_the_first_bytes(byte[] head, string? expected)
        => Assert.Equal(expected, RemoteFileFetcher.SniffExtension(head));

    [Fact]
    public void Webp_is_recognised()
        => Assert.Equal("webp", RemoteFileFetcher.SniffExtension("RIFF\0\0\0\0WEBPVP8 "u8));
}
