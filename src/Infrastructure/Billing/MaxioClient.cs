using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public enum MaxioError { Unconfigured, NotFound, Conflict, Rejected, RateLimited, Timeout, BadResponse }

public sealed class MaxioException(MaxioError error) : Exception("Billing request failed.")
{
    public MaxioError Error { get; } = error;
}

// Shared by all requests for this site. Fixed stripes bound memory even for one-off signups.
public sealed class MaxioConcurrency
{
    private readonly SemaphoreSlim[] _enrollments = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    internal SemaphoreSlim EnrollmentFor(string userId) => _enrollments[(uint)userId.GetHashCode() % _enrollments.Length];
    internal SemaphoreSlim Requests { get; } = new(4, 4);
    private long _resumeAt;
    internal bool Paused => Environment.TickCount64 < Interlocked.Read(ref _resumeAt);
    internal void BackOff() => Interlocked.Exchange(ref _resumeAt, Environment.TickCount64 + 120_000);
}

public sealed class MaxioClient
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private readonly HttpClient _http;
    private readonly MaxioConcurrency _limits;
    internal string FamilyHandle { get; }

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options, MaxioConcurrency limits)
    {
        var settings = options.Value;
        _limits = limits;
        _http = http;
        _http.BaseAddress = settings.GetAddress();
        _http.Timeout = TimeSpan.FromSeconds(30);
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{settings.ApiKey}:X")));
        FamilyHandle = settings.ProductFamilyHandle!;
    }

    internal async Task<T> SendAsync<T>(string path, CancellationToken ct, object? body = null) where T : class
    {
        // Keep any path prefix on a configured API base, with or without a trailing slash.
        var url = _http.BaseAddress!.AbsoluteUri.TrimEnd('/') + "/" + path;
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, url);
        if (body != null) request.Content = JsonContent.Create(body, options: Json);

        await _limits.Requests.WaitAsync(ct);
        try
        {
            if (_limits.Paused) throw new MaxioException(MaxioError.RateLimited);
            using var response = await _http.SendAsync(request, ct);
            if (response.StatusCode == HttpStatusCode.TooManyRequests) _limits.BackOff();
            if (!response.IsSuccessStatusCode)
            {
                throw new MaxioException(response.StatusCode switch
                {
                    HttpStatusCode.NotFound => MaxioError.NotFound,
                    HttpStatusCode.Conflict => MaxioError.Conflict,
                    HttpStatusCode.UnprocessableEntity => MaxioError.Rejected,
                    HttpStatusCode.TooManyRequests => MaxioError.RateLimited,
                    HttpStatusCode.RequestTimeout or HttpStatusCode.GatewayTimeout => MaxioError.Timeout,
                    _ => MaxioError.BadResponse
                });
            }

            return await response.Content.ReadFromJsonAsync<T>(Json, ct) ?? throw new MaxioException(MaxioError.BadResponse);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new MaxioException(MaxioError.Timeout);
        }
        catch (Exception ex) when (ex is JsonException or HttpRequestException or NotSupportedException)
        {
            throw new MaxioException(MaxioError.BadResponse);
        }
        finally
        {
            _limits.Requests.Release();
        }
    }
}
