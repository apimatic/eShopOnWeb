using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public sealed class MaxioClient
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _http;

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options)
    {
        _http = http;
        var settings = options.Value;
        var baseUrl = settings.BaseUrl;
        if (string.IsNullOrEmpty(baseUrl) && IsSubdomain(settings.Subdomain))
        {
            baseUrl = $"https://{settings.Subdomain}.chargify.com";
        }

        if (string.IsNullOrWhiteSpace(settings.ApiKey) ||
            string.IsNullOrWhiteSpace(settings.ProductFamilyHandle) ||
            !Uri.TryCreate(baseUrl, UriKind.Absolute, out var address) ||
            (address.Scheme != Uri.UriSchemeHttps && address.Scheme != Uri.UriSchemeHttp) ||
            address.UserInfo.Length != 0 || address.Query.Length != 0 || address.Fragment.Length != 0)
        {
            throw new MaxioException("Subscription billing is unavailable because Maxio is not configured.",
                StatusCodes.Status503ServiceUnavailable);
        }

        _http.BaseAddress = address;
        _http.Timeout = TimeSpan.FromSeconds(15);
        _http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{settings.ApiKey}:x"));
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
    }

    internal async Task<T> GetAsync<T>(string path, CancellationToken cancellationToken) where T : class =>
        (await SendAsync<T>(HttpMethod.Get, path, null, false, cancellationToken))!;

    internal Task<T?> FindAsync<T>(string path, CancellationToken cancellationToken) where T : class =>
        SendAsync<T>(HttpMethod.Get, path, null, true, cancellationToken);

    internal async Task<T> PostAsync<T>(string path, object body, CancellationToken cancellationToken) where T : class =>
        (await SendAsync<T>(HttpMethod.Post, path, body, false, cancellationToken))!;

    private async Task<T?> SendAsync<T>(HttpMethod method, string path, object? body, bool allowNotFound,
        CancellationToken cancellationToken) where T : class
    {
        var baseAddress = _http.BaseAddress!.AbsoluteUri;
        var address = baseAddress.EndsWith('/') ? $"{baseAddress}{path}" : $"{baseAddress}/{path}";
        using var request = new HttpRequestMessage(method, address);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, options: JsonOptions);
        }

        try
        {
            using var response = await _http.SendAsync(request, cancellationToken);
            if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            if (!response.IsSuccessStatusCode)
            {
                var status = response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable
                    ? StatusCodes.Status503ServiceUnavailable
                    : StatusCodes.Status502BadGateway;
                throw new MaxioException("Maxio could not complete the billing request.", status, response.StatusCode);
            }

            return await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken)
                ?? throw new MaxioException("Maxio returned an empty billing response.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MaxioException("Maxio took too long to respond.", StatusCodes.Status504GatewayTimeout);
        }
        catch (HttpRequestException)
        {
            throw new MaxioException("Maxio is currently unreachable.", StatusCodes.Status503ServiceUnavailable);
        }
        catch (JsonException)
        {
            throw new MaxioException("Maxio returned an invalid billing response.");
        }
    }

    private static bool IsSubdomain(string? value) =>
        !string.IsNullOrEmpty(value) && !value.Contains('.') && Uri.CheckHostName(value) == UriHostNameType.Dns;
}
