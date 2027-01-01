using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class MaxioOptions
{
    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }
}

public sealed class MaxioGate
{
    public SemaphoreSlim Semaphore { get; } = new(4, 4);
    private long _resumeAt;
    public bool IsCoolingDown => DateTimeOffset.UtcNow.ToUnixTimeSeconds() < Interlocked.Read(ref _resumeAt);
    public void CoolDown() => Interlocked.Exchange(ref _resumeAt, DateTimeOffset.UtcNow.AddMinutes(3).ToUnixTimeSeconds());
}

public sealed class MaxioException : Exception
{
    public MaxioException(HttpStatusCode status) : base("The billing service could not complete the request.") => Status = status;
    public HttpStatusCode Status { get; }
}

public sealed class MaxioClient
{
    private readonly HttpClient _http;
    private readonly MaxioOptions _options;
    private readonly MaxioGate _gate;
    public string Family => _options.ProductFamilyHandle ?? throw new InvalidOperationException("Maxio product family is not configured.");

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options, MaxioGate gate)
    {
        _http = http;
        _options = options.Value;
        _gate = gate;
        _http.Timeout = TimeSpan.FromSeconds(130);
    }

    public async Task<JsonNode?> SendAsync(HttpMethod method, string path, object? body, CancellationToken ct, bool allowNotFound = false)
    {
        if (string.IsNullOrWhiteSpace(_options.ApiKey) || (string.IsNullOrWhiteSpace(_options.BaseUrl) && string.IsNullOrWhiteSpace(_options.Subdomain)))
            throw new InvalidOperationException("Maxio is not configured.");
        var baseUrl = string.IsNullOrWhiteSpace(_options.BaseUrl) ? $"https://{_options.Subdomain}.chargify.com" : _options.BaseUrl;
        var uri = new Uri(baseUrl!.TrimEnd('/') + "/" + path);
        if (uri.Scheme != Uri.UriSchemeHttps && !uri.IsLoopback)
            throw new InvalidOperationException("Maxio requires HTTPS.");
        if (_gate.IsCoolingDown) throw new MaxioException(HttpStatusCode.TooManyRequests);
        await _gate.Semaphore.WaitAsync(ct);
        try
        {
            if (_gate.IsCoolingDown) throw new MaxioException(HttpStatusCode.TooManyRequests);
            using var request = new HttpRequestMessage(method, uri);
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(_options.ApiKey + ":X")));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            if (body != null) request.Content = JsonContent.Create(body);
            using var response = await _http.SendAsync(request, ct);
            if (response.StatusCode == HttpStatusCode.TooManyRequests) _gate.CoolDown();
            if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound) return null;
            if (!response.IsSuccessStatusCode) throw new MaxioException(response.StatusCode);
            return await JsonNode.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        }
        finally { _gate.Semaphore.Release(); }
    }

    public Task<JsonNode?> GetAsync(string path, CancellationToken ct, bool allowNotFound = false) => SendAsync(HttpMethod.Get, path, null, ct, allowNotFound);
    public Task<JsonNode?> PostAsync(string path, object body, CancellationToken ct) => SendAsync(HttpMethod.Post, path, body, ct);
}
