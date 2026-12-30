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

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioException : Exception
{
    public HttpStatusCode? StatusCode { get; }

    internal MaxioException(string message, HttpStatusCode? statusCode = null) : base(message)
    {
        StatusCode = statusCode;
    }
}

public sealed class MaxioClient
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private readonly HttpClient _http;
    internal string FamilyHandle { get; }

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> settings)
    {
        var options = settings.Value;
        _http = http;
        _http.BaseAddress = options.GetBaseAddress();
        FamilyHandle = options.ProductFamilyHandle!;
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{options.ApiKey}:x"));
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        _http.Timeout = TimeSpan.FromSeconds(15);
    }

    internal Task<T> GetAsync<T>(string path, CancellationToken token) =>
        SendAsync<T>(HttpMethod.Get, path, null, token);

    internal Task<T> PostAsync<T>(string path, object body, CancellationToken token) =>
        SendAsync<T>(HttpMethod.Post, path, body, token);

    private async Task<T> SendAsync<T>(HttpMethod method, string path, object? body, CancellationToken token)
    {
        // Preserve any proxy path in BaseUrl even when it has no trailing slash.
        var prefix = _http.BaseAddress!.AbsoluteUri;
        var address = prefix.EndsWith('/') ? prefix + path : prefix + "/" + path;
        using var request = new HttpRequestMessage(method, address);
        if (body != null)
            request.Content = JsonContent.Create(body, options: Json);

        try
        {
            using var response = await _http.SendAsync(request, token);
            if (!response.IsSuccessStatusCode)
                throw new MaxioException("Billing request failed.", response.StatusCode);

            await using var content = await response.Content.ReadAsStreamAsync(token);
            return await JsonSerializer.DeserializeAsync<T>(content, Json, token)
                ?? throw new MaxioException("Empty billing response.");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new MaxioException("Billing request timed out.", HttpStatusCode.GatewayTimeout);
        }
        catch (HttpRequestException)
        {
            throw new MaxioException("Billing service unreachable.", HttpStatusCode.ServiceUnavailable);
        }
        catch (JsonException)
        {
            throw new MaxioException("Invalid billing response.");
        }
    }
}
