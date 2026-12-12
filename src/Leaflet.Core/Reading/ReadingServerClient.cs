using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Leaflet.Core.Reading;

/// <summary>Where the reading server is, and the token it asks for.</summary>
public sealed record ReadingServerOptions(string Url, string Token)
{
    public const string DefaultUrl = "http://127.0.0.1:8765";
}

/// <summary>A book the reading server recommends, and why.</summary>
/// <param name="Series">The series the book is a volume of, if the server knows of one.</param>
public sealed record Recommendation(
    int Id, string Path, string Title, IReadOnlyList<string> Authors, string? Circle, string Reason,
    string AnalysisStatus, Uri? Cover, RecommendedSeries? Series = null);

/// <summary>A series as the reading server sees it: its title and how many of its volumes it knows.</summary>
public sealed record RecommendedSeries(string Title, int Volumes);

public sealed record ReadingServerStatus(string App, string Version, int Books);

/// <summary>The reading server could not be used. The message is for the user.</summary>
public sealed class ReadingServerException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Talks to a reading server: an HTTP service (on this PC, as a rule) that keeps what is read and recommends
/// books from it (docs/05-reading-server.md). Leaflet sends the archive's path, whether it was opened and
/// how many pages were shown, never the pages themselves.
/// </summary>
public sealed class ReadingServerClient : IDisposable
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    private readonly HttpClient _http;

    public Uri BaseUri { get; }

    public ReadingServerClient(ReadingServerOptions options, HttpMessageHandler? handler = null)
    {
        BaseUri = ParseUrl(options.Url) ?? throw new ReadingServerException("URL は http:// か https:// で始まる形で指定してください");
        _http = handler is null ? new HttpClient() : new HttpClient(handler);
        _http.Timeout = TimeSpan.FromSeconds(10);
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", options.Token.Trim());
    }

    /// <summary>The URL as a base for the API ("http://host:port/"), or null if it is not an http(s) URL.</summary>
    public static Uri? ParseUrl(string url)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            return null;
        return new Uri(uri.GetLeftPart(UriPartial.Path).TrimEnd('/') + "/");
    }

    /// <summary>Checks the URL and the token.</summary>
    public async Task<ReadingServerStatus> CheckAsync(CancellationToken ct = default)
    {
        using var response = await SendAsync(new HttpRequestMessage(HttpMethod.Get, "api/v1/status"), ct).ConfigureAwait(false);
        var body = await ReadAsync<StatusBody>(response, ct).ConfigureAwait(false);
        return new ReadingServerStatus(body.App ?? "", body.Version ?? "", body.Books);
    }

    /// <summary>Sends what was read. False when the server does not know the book (it keeps only some books).</summary>
    public async Task<bool> ReportAsync(ReadingReport report, CancellationToken ct = default)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "api/v1/reading")
        {
            Content = JsonContent.Create(new ReadingBody(report.Path, report.Opened, report.Pages), options: Json),
        };
        using var response = await SendAsync(request, ct, allowNotFound: true).ConfigureAwait(false);
        return response.StatusCode != HttpStatusCode.NotFound;
    }

    /// <summary>Books recommended now (they change from call to call).</summary>
    public async Task<IReadOnlyList<Recommendation>> GetRecommendationsAsync(int limit, CancellationToken ct = default)
    {
        using var response = await SendAsync(new HttpRequestMessage(HttpMethod.Get, $"api/v1/recommendations?limit={limit}"), ct).ConfigureAwait(false);
        var body = await ReadAsync<RecommendationsBody>(response, ct).ConfigureAwait(false);
        return (body.Items ?? [])
            .Where(i => !string.IsNullOrEmpty(i.Path))
            .Select(i => new Recommendation(i.Id, i.Path!, i.Title ?? System.IO.Path.GetFileNameWithoutExtension(i.Path!),
                i.Authors ?? [], i.Circle, i.Reason ?? "", i.AnalysisStatus ?? "",
                i.CoverUrl is { Length: > 0 } cover ? new Uri(BaseUri, cover.TrimStart('/')) : null,
                i.Series is { Title: { Length: > 0 } title } series ? new RecommendedSeries(title, series.Volumes) : null))
            .ToList();
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct, bool allowNotFound = false)
    {
        request.RequestUri = new Uri(BaseUri, request.RequestUri!.ToString());
        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new ReadingServerException($"{BaseUri} に接続できません（サーバーが動いているか確かめてください）", ex);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new ReadingServerException($"{BaseUri} から応答がありません", ex);
        }
        if (response.IsSuccessStatusCode || (allowNotFound && response.StatusCode == HttpStatusCode.NotFound)) return response;
        var status = (int)response.StatusCode;
        response.Dispose();
        throw new ReadingServerException(response.StatusCode switch
        {
            HttpStatusCode.Unauthorized => "トークンが違います",
            HttpStatusCode.NotFound => "読書記録の API がありません（URL を確かめてください）",
            _ => $"サーバーがエラーを返しました（HTTP {status}）",
        });
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            return await response.Content.ReadFromJsonAsync<T>(Json, ct).ConfigureAwait(false)
                ?? throw new ReadingServerException("サーバーの応答が空です");
        }
        catch (JsonException ex)
        {
            throw new ReadingServerException("サーバーの応答を読めません（読書記録の API ではないかもしれません）", ex);
        }
    }

    public void Dispose() => _http.Dispose();

    private sealed record ReadingBody(string Path, bool Opened, int Pages);

    private sealed class StatusBody
    {
        public string? App { get; set; }
        public string? Version { get; set; }
        public int Books { get; set; }
    }

    private sealed class RecommendationsBody
    {
        public List<RecommendationBody>? Items { get; set; }
    }

    private sealed class RecommendationBody
    {
        public int Id { get; set; }
        public string? Path { get; set; }
        public string? Title { get; set; }
        public List<string>? Authors { get; set; }
        public string? Circle { get; set; }
        public string? Reason { get; set; }
        public string? AnalysisStatus { get; set; }
        public string? CoverUrl { get; set; }
        public SeriesBody? Series { get; set; }
    }

    private sealed class SeriesBody
    {
        public string? Title { get; set; }
        public int Volumes { get; set; }
    }
}
