using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class MaxioOptions
{
    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }
}

public sealed class MaxioException : Exception
{
    public HttpStatusCode StatusCode { get; }
    public MaxioException(HttpStatusCode statusCode) : base("The billing service could not complete the request.")
        => StatusCode = statusCode;
}

// One instance per process: limit concurrency and pause after throttling.
public sealed class MaxioClient
{
    private readonly IHttpClientFactory _factory;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioClient> _logger;
    private readonly SemaphoreSlim _slots = new(4);
    private long _pausedUntilTicks;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    public MaxioClient(IHttpClientFactory factory, IOptions<MaxioOptions> options, ILogger<MaxioClient> logger)
    {
        _factory = factory;
        _options = options.Value;
        _logger = logger;
    }

    public string Family => !string.IsNullOrWhiteSpace(_options.ProductFamilyHandle)
        ? _options.ProductFamilyHandle : throw new InvalidOperationException("Maxio product family is not configured.");

    private Uri Address(string path)
    {
        if (string.IsNullOrWhiteSpace(_options.ApiKey))
            throw new InvalidOperationException("Maxio API key is not configured.");
        var root = _options.BaseUrl;
        if (string.IsNullOrWhiteSpace(root))
        {
            if (string.IsNullOrWhiteSpace(_options.Subdomain) ||
                !System.Text.RegularExpressions.Regex.IsMatch(_options.Subdomain, "^[a-zA-Z0-9-]+$"))
                throw new InvalidOperationException("Maxio subdomain is not configured.");
            root = $"https://{_options.Subdomain}.chargify.com";
        }
        if (!Uri.TryCreate(root, UriKind.Absolute, out var baseUri) ||
            (baseUri.Scheme != Uri.UriSchemeHttps && !baseUri.IsLoopback) ||
            !string.IsNullOrEmpty(baseUri.UserInfo) || !string.IsNullOrEmpty(baseUri.Query) || !string.IsNullOrEmpty(baseUri.Fragment))
            throw new InvalidOperationException("Maxio base URL must be an HTTPS URL.");
        return new Uri(root.TrimEnd('/') + "/" + path);
    }

    private async Task<JsonElement?> SendAsync(HttpMethod method, string path, object? body, bool allowNotFound, CancellationToken ct)
    {
        await _slots.WaitAsync(ct);
        try
        {
            if (DateTime.UtcNow.Ticks < Interlocked.Read(ref _pausedUntilTicks))
                throw new MaxioException(HttpStatusCode.TooManyRequests);
            using var request = new HttpRequestMessage(method, Address(path));
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes(_options.ApiKey + ":X")));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            if (body != null) request.Content = JsonContent.Create(body, options: JsonOptions);
            using var response = await _factory.CreateClient("Maxio").SendAsync(request, ct);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
                Interlocked.Exchange(ref _pausedUntilTicks, DateTime.UtcNow.AddMinutes(2).Ticks);
            if (response.StatusCode == HttpStatusCode.NotFound && allowNotFound) return null;
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Maxio returned HTTP {StatusCode} for {Method}", (int)response.StatusCode, method);
                throw new MaxioException(response.StatusCode);
            }
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(ct));
            return doc.RootElement.Clone();
        }
        finally { _slots.Release(); }
    }

    public async Task<JsonElement?> GetAsync(string path, bool allowNotFound, CancellationToken ct) =>
        await SendAsync(HttpMethod.Get, path, null, allowNotFound, ct);

    public async Task<JsonElement> PostAsync(string path, object body, CancellationToken ct) =>
        (await SendAsync(HttpMethod.Post, path, body, false, ct))!.Value;

    public async Task<List<JsonElement>> ListAsync(string path, string itemName, CancellationToken ct)
    {
        var items = new List<JsonElement>();
        for (var page = 1; ; page++)
        {
            var separator = path.Contains('?') ? '&' : '?';
            var result = (await GetAsync($"{path}{separator}page={page}&per_page=200", false, ct))!.Value;
            if (result.GetArrayLength() == 0) return items;
            foreach (var item in result.EnumerateArray()) items.Add(item.GetProperty(itemName).Clone());
        }
    }
}
