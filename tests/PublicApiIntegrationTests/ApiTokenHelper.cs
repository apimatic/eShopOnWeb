using System;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Constants;

namespace PublicApiIntegrationTests;

public static class ApiTokenHelper
{
    public static Task<string> GetAdminUserTokenAsync(HttpClient client) => AuthenticateAsync(client, "admin@microsoft.com");

    public static Task<string> GetNormalUserTokenAsync(HttpClient client) => AuthenticateAsync(client, "demouser@microsoft.com");

    private static async Task<string> AuthenticateAsync(HttpClient client, string username)
    {
        using var response = await client.PostAsJsonAsync("api/authenticate", new
        {
            username,
            password = AuthorizationConstants.DEFAULT_PASSWORD
        });
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        return body.GetProperty("token").GetString() ?? throw new InvalidOperationException("Demo user did not authenticate.");
    }
}
