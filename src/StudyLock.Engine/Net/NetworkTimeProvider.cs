using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace StudyLock.Engine.Net;

public sealed record NetworkTimeSample(DateTimeOffset UtcNow, TimeSpan Uncertainty, string Source, TimeSpan RoundTrip)
{
    public DateTimeOffset Earliest => UtcNow - Uncertainty;

    public DateTimeOffset Latest => UtcNow + Uncertainty;
}

/// <summary>
/// 多源 HTTPS 校时。只读 HTTP 响应的 Date 头（多数站点都有，精确到秒），
/// 取往返时延最小的那个样本，误差按半个 RTT 估计。
/// 目的不是毫秒级准确，而是发现"本机时间被改了几天"。
/// </summary>
public sealed class NetworkTimeProvider : IDisposable
{
    private readonly HttpClient _http;

    private readonly IReadOnlyList<string> _sources;

    public NetworkTimeProvider(IEnumerable<string>? sources = null, HttpClient? http = null)
    {
        _sources = (sources ?? DefaultSources).ToList();
        _http = http ?? new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = true,
            AutomaticDecompression = DecompressionMethods.All,
        })
        {
            Timeout = TimeSpan.FromSeconds(6),
        };

        _http.DefaultRequestHeaders.UserAgent.ParseAdd("StudyLock/1.0 (+time-check)");
        _http.DefaultRequestHeaders.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoCache = true };
    }

    public static IReadOnlyList<string> DefaultSources { get; } = new[]
    {
        "https://www.microsoft.com/",
        "https://www.cloudflare.com/",
        "https://www.baidu.com/",
        "https://www.qq.com/",
    };

    public async Task<NetworkTimeSample?> SampleAsync(CancellationToken cancellationToken = default)
    {
        var samples = new List<NetworkTimeSample>();
        foreach (var source in _sources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var sample = await TrySampleAsync(source, cancellationToken).ConfigureAwait(false);
            if (sample is not null)
            {
                samples.Add(sample);
            }
        }

        return samples.Count == 0 ? null : samples.OrderBy(s => s.RoundTrip).First();
    }

    private async Task<NetworkTimeSample?> TrySampleAsync(string url, CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Head, url);
            var sw = Stopwatch.StartNew();
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            sw.Stop();

            if (response.Headers.Date is not { } date)
            {
                return null;
            }

            // Date 头只有秒级精度，给 ±1 秒的额外余量。
            var uncertainty = TimeSpan.FromMilliseconds(sw.ElapsedMilliseconds / 2.0 + 1000);
            return new NetworkTimeSample(date, uncertainty, new Uri(url).Host, sw.Elapsed);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or UriFormatException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>从 JSON API 读 Unix 时间，作为 Date 头之外的备选（部分国内网络下更稳）。</summary>
    public async Task<NetworkTimeSample?> SampleJsonApiAsync(string url, CancellationToken cancellationToken = default)
    {
        try
        {
            var sw = Stopwatch.StartNew();
            using var response = await _http.GetAsync(url, cancellationToken).ConfigureAwait(false);
            sw.Stop();
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);

            if (response.Headers.Date is { } headerDate)
            {
                return new NetworkTimeSample(headerDate, TimeSpan.FromMilliseconds(sw.ElapsedMilliseconds / 2.0 + 1000), new Uri(url).Host, sw.Elapsed);
            }

            if (doc.RootElement.TryGetProperty("unixtime", out var unixtime) && unixtime.TryGetInt64(out var seconds))
            {
                var utc = DateTimeOffset.FromUnixTimeSeconds(seconds);
                return new NetworkTimeSample(utc, TimeSpan.FromMilliseconds(sw.ElapsedMilliseconds / 2.0 + 1500), new Uri(url).Host, sw.Elapsed);
            }

            return null;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or UriFormatException)
        {
            return null;
        }
    }

    public static string Describe(NetworkTimeSample? sample)
        => sample is null
            ? "无网络时间样本"
            : string.Create(
                CultureInfo.InvariantCulture,
                $"{sample.UtcNow:yyyy-MM-dd HH:mm:ss}Z（{sample.Source}，误差 ±{sample.Uncertainty.TotalSeconds:0.#}s）");

    public void Dispose() => _http.Dispose();
}