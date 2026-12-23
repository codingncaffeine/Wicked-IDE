using System.Net;
using System.Net.Sockets;
using System.Text;
using Wicked.Core.Web;

namespace Wicked.Tests.Web;

/// <summary>Pages as text for the agent, and the addresses it is never let near.</summary>
public sealed class WebReaderTests
{
    /// <summary>Answers by address, and remembers what was asked.</summary>
    internal sealed class FakeWeb(Func<Uri, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<Uri> Asked { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (Asked) Asked.Add(request.RequestUri!);
            var response = answer(request.RequestUri!);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }

    internal static HttpResponseMessage Page(string body, string type = "text/html") => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, type) };

    private static HttpResponseMessage Moved(string to) => new(HttpStatusCode.Found) { Headers = { Location = new Uri(to, UriKind.RelativeOrAbsolute) } };

    [Fact]
    public void APageIsReadAsMarkdownWithoutItsScriptsStylesAndNavigation()
    {
        var (title, text) = HtmlText.Read("""
            <!DOCTYPE html><html><head><title>The  Guide &amp; more</title><style>p { color: red }</style>
            <script>if (a < b) document.write("<p>no</p>")</script></head>
            <body><nav><ul><li><a href="/x">Menu</a></li></ul><nav>inner</nav></nav>
            <!-- not <b>this</b> -->
            <h2>Install</h2><p>Run it   from
            a <b>shell</b>, see <a class="q" title="a > b" href="../api?x=1&amp;y=2">the API</a> or <a href="#top">the top</a>.</p>
            <ul><li>one</li><li>two &lt;three&gt;</li></ul>
            <pre><code>if (x)
                run();</code></pre>
            <p>Use <code>--fast</code>.</p><footer>Legal</footer></body></html>
            """, new Uri("https://docs.example.com/guide/start"));
        Assert.Equal("The Guide & more", title);
        Assert.Equal("""
            ## Install

            Run it from a shell, see [the API](https://docs.example.com/api?x=1&y=2) or the top.

            - one
            - two <three>

            ```
            if (x)
                run();
            ```

            Use `--fast`.
            """, text);
    }

    [Theory]
    [InlineData("")]
    [InlineData("<")]
    [InlineData("<p")]
    [InlineData("<a href=")]
    [InlineData("<a href>x</a>")]
    [InlineData("<!--")]
    [InlineData("<script>never closed")]
    [InlineData("<title>")]
    [InlineData("</pre></a></nav>text")]
    [InlineData("a < b and <b>c")]
    public void ABrokenPageNeverThrows(string html) => Assert.NotNull(HtmlText.Read(html, new Uri("https://example.com/")).Text);

    [Theory]
    [InlineData("http://localhost:3000/")]
    [InlineData("http://127.0.0.1/")]
    [InlineData("http://2130706433/")]
    [InlineData("http://[::1]/")]
    [InlineData("http://[::ffff:10.0.0.1]/")]
    [InlineData("http://192.168.1.1/admin")]
    [InlineData("http://169.254.169.254/latest/meta-data")]
    [InlineData("http://router/")]
    [InlineData("http://printer.local/")]
    [InlineData("file:///etc/passwd")]
    [InlineData("https://user:secret@example.com/")]
    [InlineData("example.com")]
    public void AnAddressOnThisPcOrTheLocalNetworkIsRefused(string address) => Assert.Throws<WebReadException>(() => WebReader.Check(address));

    [Theory]
    [InlineData("93.184.216.34", true)]
    [InlineData("2606:4700::1111", true)]
    [InlineData("172.15.0.1", true)]
    [InlineData("172.16.0.1", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("0.0.0.0", false)]
    [InlineData("fe80::1", false)]
    [InlineData("fd00::1", false)]
    [InlineData("2002:0a00:0001::", false)]
    [InlineData("::ffff:192.168.0.1", false)]
    public void OnlyThePublicInternetIsPublic(string ip, bool expected) => Assert.Equal(expected, WebReader.IsPublic(IPAddress.Parse(ip)));

    [Fact]
    public async Task ARedirectIsFollowedOnTheSameSiteAndReportedWhenItLeavesOrTurnsInward()
    {
        using var web = new FakeWeb(uri => uri.AbsoluteUri switch
        {
            "http://example.com/old" => Moved("https://example.com/old"),
            "https://example.com/old" => Moved("/new"),
            "https://example.com/new" => Page("<p>here</p>"),
            "https://example.com/away" => Moved("https://other.example.org/?q=1"),
            "https://example.com/inward" => Moved("http://127.0.0.1:1337/"),
            _ => Moved(uri.AbsoluteUri),
        });
        using var reader = new WebReader(web);
        var ct = TestContext.Current.CancellationToken;
        Assert.Equal(("here", "https://example.com/new"), (await reader.ReadAsync("http://example.com/old", ct)) is var page ? (page.Text, page.Address.AbsoluteUri) : default);
        Assert.Contains("https://other.example.org/?q=1", (await Assert.ThrowsAsync<WebReadException>(() => reader.ReadAsync("https://example.com/away", ct))).Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<WebReadException>(() => reader.ReadAsync("https://example.com/inward", ct));
        await Assert.ThrowsAsync<WebReadException>(() => reader.ReadAsync("https://example.com/round", ct));
        Assert.All(web.Asked, uri => Assert.Equal("example.com", uri.Host));
    }

    [Fact]
    public async Task APictureIsRefusedAndAnEndlessPageIsCut()
    {
        using var web = new FakeWeb(uri => uri.AbsolutePath == "/picture" ? Page("x", "image/png") : Page(new string('a', 5_000_000), "text/plain"));
        using var reader = new WebReader(web);
        var ct = TestContext.Current.CancellationToken;
        Assert.Contains("image/png", (await Assert.ThrowsAsync<WebReadException>(() => reader.ReadAsync("https://example.com/picture", ct))).Message, StringComparison.Ordinal);
        Assert.InRange((await reader.ReadAsync("https://example.com/long", ct)).Text.Length, 3_000_000, 3_300_000);
    }

    [Fact]
    public async Task ASearchAsksTheServerTheUserNamedAndSaysWhenItsJsonIsOff()
    {
        using var web = new FakeWeb(uri => uri.Host == "search.lan"
            ? Page("""{"results":[{"title":"Docs","url":"https://example.com/docs","content":"All of it"},{"title":"No address"}]}""", "application/json")
            : new HttpResponseMessage(HttpStatusCode.Forbidden));
        using var reader = new WebReader(web);
        var ct = TestContext.Current.CancellationToken;
        Assert.Equal([new WebResult("Docs", "https://example.com/docs", "All of it")], await reader.SearchAsync("http://search.lan/", "a & b", ct));
        Assert.Equal("http://search.lan/search?format=json&q=a%20%26%20b", web.Asked[0].AbsoluteUri);
        Assert.Contains("settings.yml", (await Assert.ThrowsAsync<WebReadException>(() => reader.SearchAsync("http://other.lan", "x", ct))).Message, StringComparison.Ordinal);
    }

    /// <summary>The check on the address really dialed: a public-looking name that leads to this PC is not connected to.</summary>
    [Fact]
    public async Task ANameThatPointsAtThisPcIsNotDialed()
    {
        const string name = "localtest.me";
        IPAddress[] found;
        try
        {
            found = await Dns.GetHostAddressesAsync(name, TestContext.Current.CancellationToken);
        }
        catch (SocketException)
        {
            found = [];
        }

        Assert.SkipUnless(found.Length > 0 && found.All(IPAddress.IsLoopback) && !Wicked.Core.Http.WickedHttp.IsOffline, "needs the network, and a public name that points at this PC");
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var reader = new WebReader();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var refused = await Assert.ThrowsAsync<WebReadException>(() => reader.ReadAsync($"http://{name}:{port}/", TestContext.Current.CancellationToken));
        Assert.Contains("local network", refused.Message, StringComparison.Ordinal);
        Assert.False(listener.Pending());
    }
}
