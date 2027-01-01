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
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public enum BillingError { Configuration, Rejected, Conflict, RateLimited, Busy, Unavailable, InvalidResponse }

public sealed class BillingException : Exception
{
    public BillingError Error { get; }

    public BillingException(BillingError error) : base("Billing request failed.")
    {
        Error = error;
    }
}

public sealed class MaxioClient
{
    private static readonly JsonSerializerOptions _json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        NumberHandling = JsonNumberHandling.AllowReadingFromString
    };
    private readonly HttpClient _http;
    private readonly MaxioConcurrency _concurrency;
    private readonly MaxioOptions _options;

    public MaxioClient(HttpClient http, MaxioConcurrency concurrency, IOptions<MaxioOptions> options)
    {
        _http = http;
        _concurrency = concurrency;
        _options = options.Value;
    }

    internal Task<T?> LookupAsync<T>(string path, CancellationToken token) where T : class =>
        SendAsync<T>(path, null, true, token);

    internal async Task<T> GetAsync<T>(string path, CancellationToken token) where T : class =>
        await SendAsync<T>(path, null, false, token) ?? throw new BillingException(BillingError.InvalidResponse);

    internal async Task<T> PostAsync<T>(string path, object body, CancellationToken token) where T : class =>
        await SendAsync<T>(path, body, false, token) ?? throw new BillingException(BillingError.InvalidResponse);

    private Task<T?> SendAsync<T>(string path, object? body, bool allowNotFound, CancellationToken token) where T : class =>
        _concurrency.SendAsync(async () =>
        {
            _http.BaseAddress ??= _options.GetBaseAddress();
            var uri = _http.BaseAddress.AbsoluteUri.TrimEnd('/') + "/" + path;
            using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, uri);
            var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes(_options.ApiKey + ":X"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            if (body != null)
                request.Content = JsonContent.Create(body, options: _json);

            try
            {
                using var response = await _http.SendAsync(request, token);
                if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound)
                    return null;

                if (!response.IsSuccessStatusCode)
                    throw new BillingException(response.StatusCode switch
                    {
                        HttpStatusCode.Conflict => BillingError.Conflict,
                        HttpStatusCode.UnprocessableEntity when body != null => BillingError.Rejected,
                        HttpStatusCode.TooManyRequests => BillingError.RateLimited,
                        _ => BillingError.Unavailable
                    });

                return await response.Content.ReadFromJsonAsync<T>(_json, token)
                    ?? throw new BillingException(BillingError.InvalidResponse);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new BillingException(BillingError.Unavailable);
            }
            catch (HttpRequestException)
            {
                throw new BillingException(BillingError.Unavailable);
            }
            catch (JsonException)
            {
                throw new BillingException(BillingError.InvalidResponse);
            }
        }, token);
}
