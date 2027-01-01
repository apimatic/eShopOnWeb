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

public sealed class MaxioClient
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private readonly HttpClient _http;
    private readonly ILogger<MaxioClient> _logger;
    internal string FamilyHandle { get; }

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options, ILogger<MaxioClient> logger)
    {
        var settings = options.Value;
        _logger = logger;
        _http = http;
        _http.BaseAddress = settings.GetBaseAddress();
        FamilyHandle = settings.ProductFamilyHandle!;
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{settings.ApiKey}:X"));
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
    }

    internal async Task<T> SendAsync<T>(string path, CancellationToken ct, object? body = null)
    {
        // Preserve an override's path prefix, including when it has no trailing slash.
        var url = $"{_http.BaseAddress!.AbsoluteUri.TrimEnd('/')}/{path}";
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, url);
        if (body != null)
            request.Content = JsonContent.Create(body, options: Json);

        try
        {
            using var response = await _http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                var level = response.StatusCode == HttpStatusCode.NotFound ? LogLevel.Debug : LogLevel.Warning;
                _logger.Log(level, "Billing {Method} returned HTTP {Status}", request.Method, (int)response.StatusCode);
                throw new MaxioRequestException(response.StatusCode);
            }

            return await response.Content.ReadFromJsonAsync<T>(Json, ct) ?? throw new JsonException();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BillingException(BillingFailure.Timeout);
        }
        catch (HttpRequestException)
        {
            throw new BillingException(BillingFailure.Unavailable);
        }
        catch (JsonException)
        {
            throw new BillingException(BillingFailure.InvalidResponse);
        }
    }
}

internal sealed class MaxioRequestException : BillingException
{
    public HttpStatusCode Status { get; }

    public MaxioRequestException(HttpStatusCode status) : base(status switch
    {
        HttpStatusCode.Conflict => BillingFailure.Pending,
        HttpStatusCode.UnprocessableEntity => BillingFailure.Rejected,
        HttpStatusCode.TooManyRequests => BillingFailure.RateLimited,
        HttpStatusCode.ServiceUnavailable => BillingFailure.Unavailable,
        _ => BillingFailure.InvalidResponse
    })
    {
        Status = status;
    }
}
