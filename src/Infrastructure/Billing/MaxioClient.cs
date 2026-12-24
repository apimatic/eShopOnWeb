using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public class MaxioOptions
{
    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }
}

// One per site. Limit all callers together, including reads and reconciliation.
public sealed class MaxioClient(IHttpClientFactory clients, IOptions<MaxioOptions> options, ILogger<MaxioClient> logger)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };
    private readonly SemaphoreSlim _inFlight = new(4, 4);
    private long _resumeAt;

    internal string Family => !string.IsNullOrWhiteSpace(options.Value.ProductFamilyHandle)
        ? options.Value.ProductFamilyHandle : throw new BillingException(BillingError.Unavailable);

    private Uri BaseAddress()
    {
        var settings = options.Value;
        var address = settings.BaseUrl;
        if (string.IsNullOrWhiteSpace(address))
        {
            if (string.IsNullOrWhiteSpace(settings.Subdomain) ||
                Uri.CheckHostName(settings.Subdomain) != UriHostNameType.Dns || settings.Subdomain.Contains('.'))
                throw new BillingException(BillingError.Unavailable);

            address = $"https://{settings.Subdomain}.chargify.com";
        }

        if (string.IsNullOrWhiteSpace(settings.ApiKey) || !Uri.TryCreate(address, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && !(uri.IsLoopback && uri.Scheme == Uri.UriSchemeHttp)) ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new BillingException(BillingError.Unavailable);

        return uri;
    }

    internal async Task<T> GetAsync<T>(string path, CancellationToken ct) where T : class =>
        await SendAsync<T>(path, null, ct) ?? throw new BillingException();

    internal async Task<T> PostAsync<T>(string path, object body, CancellationToken ct) where T : class =>
        await SendAsync<T>(path, body, ct) ?? throw new BillingException();

    internal Task<T?> LookupAsync<T>(string path, CancellationToken ct) where T : class =>
        SendAsync<T>(path, null, ct, allowMissing: true);

    private async Task<T?> SendAsync<T>(string path, object? body, CancellationToken ct, bool allowMissing = false) where T : class
    {
        using var client = clients.CreateClient(nameof(MaxioClient));
        client.BaseAddress = BaseAddress();
        // Preserve an override's path prefix even if it has no trailing slash.
        var address = client.BaseAddress.AbsoluteUri.TrimEnd('/') + "/" + path;
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, address);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes(options.Value.ApiKey + ":X")));
        if (body != null) request.Content = JsonContent.Create(body, options: Json);

        await _inFlight.WaitAsync(ct);
        try
        {
            if (Environment.TickCount64 < Interlocked.Read(ref _resumeAt))
                throw new BillingException(BillingError.Unavailable);

            using var response = await client.SendAsync(request, ct);
            if (allowMissing && response.StatusCode == HttpStatusCode.NotFound) return null;
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("Maxio {Operation} returned HTTP {Status}", typeof(T).Name, (int)response.StatusCode);
                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                    Interlocked.Exchange(ref _resumeAt, Environment.TickCount64 + 120_000);

                throw new BillingException(response.StatusCode switch
                {
                    HttpStatusCode.Conflict => BillingError.Conflict,
                    HttpStatusCode.UnprocessableEntity => BillingError.Rejected,
                    HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError => BillingError.Unavailable,
                    _ => BillingError.InvalidResponse
                });
            }

            return await response.Content.ReadFromJsonAsync<T>(Json, ct) ?? throw new BillingException();
        }
        catch (JsonException)
        {
            logger.LogWarning("Invalid Maxio {Operation} response", typeof(T).Name);
            throw new BillingException();
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning("Maxio {Operation} failed: {Error}", typeof(T).Name, ex.GetType().Name);
            throw new BillingException(BillingError.Unavailable);
        }
        finally
        {
            _inFlight.Release();
        }
    }
}
