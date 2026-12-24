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
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public class MaxioClient
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private readonly HttpClient _http;
    internal string FamilyHandle { get; }

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options)
    {
        var settings = options.Value;
        FamilyHandle = settings.ProductFamilyHandle;
        _http = http;
        _http.BaseAddress = settings.GetBaseAddress();
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes(settings.ApiKey + ":x"));
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
    }

    internal async Task<T> GetAsync<T>(string path, CancellationToken ct) where T : class =>
        await SendAsync<T>(path, null, false, ct) ?? throw new BillingException(BillingFailure.InvalidResponse);

    internal Task<T?> LookupAsync<T>(string resource, string reference, CancellationToken ct) where T : class =>
        SendAsync<T>($"{resource}/lookup.json?reference={Uri.EscapeDataString(reference)}", null, true, ct);

    internal async Task<(T Value, bool Created)> GetOrCreateAsync<T>(string resource, string reference, object body,
        CancellationToken ct) where T : class
    {
        var existing = await LookupAsync<T>(resource, reference, ct);
        if (existing != null) return (existing, false);

        try
        {
            var created = await SendAsync<T>($"{resource}.json", body, false, ct);
            return (created ?? throw new BillingException(BillingFailure.InvalidResponse), true);
        }
        catch (BillingException ex) when (ex.Failure is BillingFailure.Rejected or BillingFailure.Unavailable)
        {
            // Another host may have won the unique-reference race, or the write response may have been lost.
            // Never blindly replay a POST. Only a matching record can turn a failure into success.
            existing = await LookupAsync<T>(resource, reference, ct);
            if (existing == null) throw;
            return (existing, false);
        }
    }

    private async Task<T?> SendAsync<T>(string path, object? body, bool lookup, CancellationToken ct) where T : class
    {
        if (_http.BaseAddress == null) throw new BillingException(BillingFailure.Unavailable);
        // HttpClient's default URI resolution drops the last prefix segment when the override lacks a trailing slash.
        var prefix = _http.BaseAddress.AbsoluteUri;
        var address = prefix.EndsWith('/') ? prefix + path : prefix + "/" + path;
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, address);
        if (body != null) request.Content = JsonContent.Create(body, options: Json);

        try
        {
            using var response = await _http.SendAsync(request, ct);
            if (lookup && response.StatusCode == HttpStatusCode.NotFound) return null;
            if (!response.IsSuccessStatusCode)
            {
                throw new BillingException(response.StatusCode switch
                {
                    HttpStatusCode.UnprocessableEntity or HttpStatusCode.Conflict => BillingFailure.Rejected,
                    HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout or >= HttpStatusCode.InternalServerError
                        => BillingFailure.Unavailable,
                    _ => BillingFailure.InvalidResponse
                });
            }

            return await response.Content.ReadFromJsonAsync<T>(Json, ct)
                ?? throw new BillingException(BillingFailure.InvalidResponse);
        }
        catch (HttpRequestException)
        {
            throw new BillingException(BillingFailure.Unavailable);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BillingException(BillingFailure.Unavailable);
        }
        catch (JsonException)
        {
            throw new BillingException(BillingFailure.InvalidResponse);
        }
    }
}
