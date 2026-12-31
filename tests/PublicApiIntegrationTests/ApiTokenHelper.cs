using Microsoft.eShopWeb;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests;

public static class ApiTokenHelper
{
    public static Task AuthenticateAdminAsync(HttpClient client) => AuthenticateAsync(client, "admin@microsoft.com");

    public static Task AuthenticateNormalUserAsync(HttpClient client) => AuthenticateAsync(client, "demouser@microsoft.com");

    private static async Task AuthenticateAsync(HttpClient client, string userName)
    {
        var request = new AuthenticateRequest
        {
            Username = userName,
            Password = AuthorizationConstants.DEFAULT_PASSWORD
        };
        using var content = new StringContent(JsonSerializer.Serialize(request), Encoding.UTF8, "application/json");
        using var response = await client.PostAsync("api/authenticate", content);
        response.EnsureSuccessStatusCode();

        var body = await response.Content.ReadAsStringAsync();
        var auth = body.FromJson<AuthenticateResponse>();
        if (auth is null || !auth.Result || string.IsNullOrWhiteSpace(auth.Token))
        {
            throw new InvalidOperationException("The PublicApi authenticate endpoint did not issue a test token.");
        }

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.Token);
    }
}
