using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioClient
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private readonly HttpClient _http;
    internal string FamilyHandle { get; }

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> settings)
    {
        _http = http;
        var options = settings.Value;
        FamilyHandle = options.ProductFamilyHandle ?? string.Empty;
        if (string.IsNullOrWhiteSpace(options.ApiKey) || string.IsNullOrWhiteSpace(FamilyHandle))
        {
            return;
        }

        _http.BaseAddress = options.GetBaseAddress();
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{options.ApiKey}:x"));
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
    }

    internal Task<T> GetAsync<T>(string path, CancellationToken token) => SendAsync<T>(path, null, token);

    internal Task<T> PostAsync<T>(string path, object body, CancellationToken token) => SendAsync<T>(path, body, token);

    private async Task<T> SendAsync<T>(string path, object? body, CancellationToken token)
    {
        if (_http.BaseAddress == null)
        {
            // Missing billing configuration must not prevent ordinary checkout from running.
            throw new MaxioConfigurationException();
        }

        // Preserve a configured base path even when the override has no trailing slash.
        var url = $"{_http.BaseAddress.AbsoluteUri.TrimEnd('/')}/{path}";
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, url);
        if (body != null)
        {
            request.Content = JsonContent.Create(body, options: Json);
        }

        using var response = await _http.SendAsync(request, token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<T>(Json, token) ?? throw new JsonException();
    }
}

public sealed class MaxioConfigurationException : Exception { }
