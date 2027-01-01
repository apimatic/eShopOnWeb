using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class MaxioSettings
{
    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }
}

public sealed class MaxioException : Exception
{
    public HttpStatusCode? Status { get; }
    public MaxioException(HttpStatusCode? status = null) : base("The billing service could not complete the request.") => Status = status;
}

public sealed class MaxioTransport : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private readonly SemaphoreSlim _requests = new(3);
    private readonly HttpClient _http;
    private long _blockedUntilTicks;
    public string SiteKey { get; }
    public string Family { get; }

    public MaxioTransport(IOptions<MaxioSettings> options, HttpMessageHandler? handler = null)
    {
        var settings = options.Value;
        if (string.IsNullOrWhiteSpace(settings.ApiKey) || string.IsNullOrWhiteSpace(settings.ProductFamilyHandle) ||
            (string.IsNullOrWhiteSpace(settings.BaseUrl) && string.IsNullOrWhiteSpace(settings.Subdomain)))
            throw new InvalidOperationException("Maxio configuration is incomplete.");
        var address = string.IsNullOrWhiteSpace(settings.BaseUrl) ? $"https://{settings.Subdomain}.chargify.com/" : settings.BaseUrl;
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)) || !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            throw new InvalidOperationException("Maxio:BaseUrl must be HTTPS (or HTTP on loopback) without credentials, query, or fragment.");
        // A slash makes relative endpoint URLs resolve beneath an overridden base path.
        SiteKey = uri.AbsoluteUri.TrimEnd('/');
        if (SiteKey.Length > 200) throw new InvalidOperationException("Maxio base URL is too long.");
        Family = settings.ProductFamilyHandle;
        _http = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = new Uri(SiteKey + "/"), Timeout = TimeSpan.FromSeconds(150) };
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(settings.ApiKey + ":X")));
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    public async Task<T?> Get<T>(string path, bool allowNotFound = false, CancellationToken ct = default)
        => await Send<T>(HttpMethod.Get, path, null, allowNotFound, ct);

    public async Task<T?> Post<T>(string path, object body, CancellationToken ct = default)
        => await Send<T>(HttpMethod.Post, path, body, false, ct);

    private async Task<T?> Send<T>(HttpMethod method, string path, object? body, bool allowNotFound, CancellationToken ct)
    {
        if (DateTime.UtcNow.Ticks < Interlocked.Read(ref _blockedUntilTicks)) throw new MaxioException(HttpStatusCode.TooManyRequests);
        await _requests.WaitAsync(ct);
        try
        {
            if (DateTime.UtcNow.Ticks < Interlocked.Read(ref _blockedUntilTicks)) throw new MaxioException(HttpStatusCode.TooManyRequests);
            using var request = new HttpRequestMessage(method, path);
            if (body != null) request.Content = JsonContent.Create(body, options: JsonOptions);
            using var response = await _http.SendAsync(request, ct);
            if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound) return default;
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
                Interlocked.Exchange(ref _blockedUntilTicks, DateTime.UtcNow.AddMinutes(3).Ticks);
            if (!response.IsSuccessStatusCode) throw new MaxioException(response.StatusCode);
            return await response.Content.ReadFromJsonAsync<T>(JsonOptions, ct) ?? throw new MaxioException();
        }
        catch (HttpRequestException) { throw new MaxioException(); }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested) { throw new MaxioException(); }
        catch (JsonException) { throw new MaxioException(); }
        finally { _requests.Release(); }
    }

    public static string Encode(string value) => Uri.EscapeDataString(value);
    public void Dispose() { _http.Dispose(); _requests.Dispose(); }
}

public sealed class Envelope<T>
{
    public T? Product { get; set; }
    public T? Customer { get; set; }
    public T? Subscription { get; set; }
    public T? Site { get; set; }
}
public sealed class MaxioProduct
{
    public string? Name { get; set; }
    public string? Handle { get; set; }
    public string? Description { get; set; }
    public long PriceInCents { get; set; }
    public int Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public DateTimeOffset? ArchivedAt { get; set; }
    public bool RequireCreditCard { get; set; }
}
public sealed class MaxioCustomer { public long Id { get; set; } public string? Reference { get; set; } }
public sealed class MaxioSite { public string? Currency { get; set; } public bool RelationshipInvoicingEnabled { get; set; } }
public sealed class MaxioSubscription
{
    public long Id { get; set; }
    public string? Reference { get; set; }
    public string? State { get; set; }
    public string? PaymentCollectionMethod { get; set; }
    public long ProductPriceInCents { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public MaxioProduct? Product { get; set; }
    public MaxioCustomer? Customer { get; set; }
}
