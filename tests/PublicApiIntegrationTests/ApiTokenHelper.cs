using System;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;

namespace PublicApiIntegrationTests;

public static class ApiTokenHelper
{
    public static Task<string> GetAdminUserTokenAsync(HttpClient client) =>
        GetTokenAsync(client, "admin@microsoft.com");

    public static Task<string> GetNormalUserTokenAsync(HttpClient client) =>
        GetTokenAsync(client, "demouser@microsoft.com");

    private static async Task<string> GetTokenAsync(HttpClient client, string username)
    {
        using var response = await client.PostAsJsonAsync("api/authenticate", new
        {
            Username = username,
            Password = "Pass@word1"
        });
        response.EnsureSuccessStatusCode();

        var result = await response.Content.ReadFromJsonAsync<AuthenticateResponse>();
        if (result is null || !result.Result || string.IsNullOrWhiteSpace(result.Token))
        {
            throw new HttpRequestException("The PublicApi authenticate endpoint did not issue a token.");
        }

        return result.Token;
    }
}
