using System.Net;
using System.Text;
using Leaflet.Core.Reading;
using Leaflet.Core.Settings;

namespace Leaflet.Core.Tests;

public sealed class ReadingTests
{
    [Fact]
    public void TrackerReportsTheOpeningAndEachPageOnce()
    {
        var tracker = new ReadingTracker();
        Assert.Empty(tracker.Take());

        tracker.Shown(@"C:\books\a.zip", 0, 0);
        Assert.True(tracker.HasNewOpening);
        Assert.Equal([new ReadingReport(@"C:\books\a.zip", true, 1)], tracker.Take());
        Assert.False(tracker.HasNewOpening);
        Assert.Empty(tracker.Take());

        tracker.Shown(@"C:\books\a.zip", 1, 2);
        tracker.Shown(@"C:\BOOKS\A.zip", 0, 0);  // the same book: page 1 is not counted again
        tracker.Shown(@"C:\books\a.zip", 1, 2);
        Assert.Equal([new ReadingReport(@"C:\books\a.zip", false, 2)], tracker.Take());
    }

    [Fact]
    public void TrackerCountsAnotherBookOrAReopeningAsANewOpening()
    {
        var tracker = new ReadingTracker();
        tracker.Shown(@"C:\books\a.zip", 0, 1);
        tracker.Shown(@"C:\books\b.zip", 0, 0);
        Assert.Equal(
            [new ReadingReport(@"C:\books\a.zip", true, 2), new ReadingReport(@"C:\books\b.zip", true, 1)],
            tracker.Take());

        tracker.Shown(@"C:\books\b.zip", 1, 1);
        tracker.Close();
        Assert.Null(tracker.Current);
        tracker.Shown(@"C:\books\b.zip", 0, 0);
        Assert.Equal(
            [new ReadingReport(@"C:\books\b.zip", false, 1), new ReadingReport(@"C:\books\b.zip", true, 1)],
            tracker.Take());
    }

    [Fact]
    public void SettingsKeepTheReadingServer()
    {
        var path = Path.Combine(Path.GetTempPath(), "LeafletTests", Guid.NewGuid().ToString("N"), "settings.json");
        try
        {
            new AppSettings { ReadingServer = new ReadingServerOptions("http://127.0.0.1:8765", "secret") }.Save(path);
            Assert.Equal(new ReadingServerOptions("http://127.0.0.1:8765", "secret"), AppSettings.Load(path).ReadingServer);
            new AppSettings().Save(path);
            Assert.Null(AppSettings.Load(path).ReadingServer);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
        }
    }

    [Theory]
    [InlineData("http://127.0.0.1:8765", "http://127.0.0.1:8765/")]
    [InlineData(" http://localhost:8765/ ", "http://localhost:8765/")]
    [InlineData("https://example.test/app/", "https://example.test/app/")]
    [InlineData("ftp://127.0.0.1/", null)]
    [InlineData("127.0.0.1:8765", null)]
    [InlineData("", null)]
    public void ParsesTheServerUrl(string url, string? expected) =>
        Assert.Equal(expected, ReadingServerClient.ParseUrl(url)?.ToString());

    [Fact]
    public async Task ClientSendsTheTokenAndTheReport()
    {
        var handler = new FakeHandler(_ => Respond(HttpStatusCode.OK, """{"book_id": 3}"""));
        using var client = new ReadingServerClient(new ReadingServerOptions("http://127.0.0.1:8765/", " secret "), handler);

        Assert.True(await client.ReportAsync(new ReadingReport(@"D:\本\a.zip", true, 4)));

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("http://127.0.0.1:8765/api/v1/reading", request.Uri);
        Assert.Equal("Bearer secret", request.Authorization);
        Assert.Contains("application/json", request.ContentType);
        using var body = System.Text.Json.JsonDocument.Parse(request.Body!);
        Assert.Equal(@"D:\本\a.zip", body.RootElement.GetProperty("path").GetString());
        Assert.True(body.RootElement.GetProperty("opened").GetBoolean());
        Assert.Equal(4, body.RootElement.GetProperty("pages").GetInt32());
    }

    [Fact]
    public async Task ClientTellsAnUnknownBookFromErrors()
    {
        var status = HttpStatusCode.NotFound;
        using var client = new ReadingServerClient(new ReadingServerOptions("http://127.0.0.1:8765", "t"),
            new FakeHandler(_ => Respond(status, """{"error": "not_registered"}""")));
        Assert.False(await client.ReportAsync(new ReadingReport(@"C:\a.zip", true, 1)));

        status = HttpStatusCode.Unauthorized;
        var error = await Assert.ThrowsAsync<ReadingServerException>(() => client.ReportAsync(new ReadingReport(@"C:\a.zip", true, 1)));
        Assert.Contains("トークン", error.Message);
        await Assert.ThrowsAsync<ReadingServerException>(() => client.CheckAsync());

        using var down = new ReadingServerClient(new ReadingServerOptions("http://127.0.0.1:8765", "t"),
            new FakeHandler(_ => throw new HttpRequestException("refused")));
        error = await Assert.ThrowsAsync<ReadingServerException>(() => down.CheckAsync());
        Assert.Contains("接続できません", error.Message);
    }

    [Fact]
    public async Task ClientReadsRecommendationsAndStatus()
    {
        var handler = new FakeHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/v1/status" => Respond(HttpStatusCode.OK, """{"app": "Server", "version": "0.1.0", "books": 12}"""),
            _ => Respond(HttpStatusCode.OK, """
                {"items": [
                  {"id": 5, "path": "D:\\books\\a.zip", "title": "A", "authors": ["X"], "circle": null,
                   "reason": "よく読む", "analysis_status": "complete", "cover_url": "/cover/5.jpg", "extra": 1,
                   "series": {"title": "A", "volumes": 3, "url": "/?series=a"}},
                  {"id": 6, "path": "D:\\books\\b.zip", "title": null, "reason": "ほかの書庫から", "cover_url": null},
                  {"id": 7, "title": "no path"}
                ]}
                """),
        });
        using var client = new ReadingServerClient(new ReadingServerOptions("http://127.0.0.1:8765", "t"), handler);

        Assert.Equal(new ReadingServerStatus("Server", "0.1.0", 12), await client.CheckAsync());
        var items = await client.GetRecommendationsAsync(20);

        Assert.Equal("http://127.0.0.1:8765/api/v1/recommendations?limit=20", handler.Requests[^1].Uri);
        Assert.Equal(2, items.Count);
        Assert.Equal(@"D:\books\a.zip", items[0].Path);
        Assert.Equal(["X"], items[0].Authors);
        Assert.Equal("よく読む", items[0].Reason);
        Assert.Equal(new Uri("http://127.0.0.1:8765/cover/5.jpg"), items[0].Cover);
        Assert.Equal(new RecommendedSeries("A", 3), items[0].Series);
        Assert.Equal("b", items[1].Title);
        Assert.Null(items[1].Cover);
        Assert.Null(items[1].Series);
    }

    private static Recommendation Book(string path, string reason, RecommendedSeries? series = null) =>
        new(0, path, Path.GetFileNameWithoutExtension(path), [], null, reason, "", null, series);

    [Fact]
    public void ShelfShowsASeriesAsItsFolderOnce()
    {
        var ten = new RecommendedSeries("Ten", 12);
        var other = new RecommendedSeries("Other", 2);
        var shelf = RecommendationShelf.Arrange(
        [
            Book(@"D:\Books\Ten\Ten 03.zip", "続き", ten),
            Book(@"D:\Books\One.zip", "よく読む"),
            Book(@"D:\Books\Ten\Ten 05.zip", "近い", ten),
            Book(@"D:\Books\Author\Other 1.zip", "作者", other),  // in a folder with subfolders: a book
            Book(@"E:\Gone\Ten 01.zip", "続き", ten),  // not on this computer
            Book(@"D:\Books\One.zip", "重複"),
            Book(@"relative\x.zip", "?"),
        ],
            exists: path => !path.StartsWith(@"E:\"),
            isSeriesFolder: folder => !folder.EndsWith("Author"));

        Assert.Equal([@"D:\Books\Ten", @"D:\Books\One.zip", @"D:\Books\Author\Other 1.zip"], shelf.Select(s => s.Path));
        Assert.True(shelf[0].IsSeriesFolder);
        Assert.Equal([@"D:\Books\Ten\Ten 03.zip", @"D:\Books\Ten\Ten 05.zip"], shelf[0].Items.Select(i => i.Path));
        Assert.False(shelf[1].IsSeriesFolder);
        Assert.False(shelf[2].IsSeriesFolder);
        Assert.Equal("シリーズ「Ten」 全 12 冊: Ten 03（続き）、Ten 05（近い）", RecommendationShelf.Note(shelf[0]));
        Assert.Equal("作者", RecommendationShelf.Note(shelf[2]));
    }

    private static HttpResponseMessage Respond(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed record SeenRequest(HttpMethod Method, string Uri, string? Authorization, string? ContentType, string? Body);

    private sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<SeenRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            Requests.Add(new SeenRequest(request.Method, request.RequestUri!.ToString(), request.Headers.Authorization?.ToString(),
                request.Content?.Headers.ContentType?.ToString(), body));
            return respond(request);
        }
    }
}
