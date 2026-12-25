using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using System;
using System.Net.Http.Json;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests;

public static class ApiTokenHelper
{
    public static Task<string> GetAdminUserTokenAsync() => AuthenticateAsync("admin@microsoft.com");

    public static Task<string> GetNormalUserTokenAsync() => AuthenticateAsync("demouser@microsoft.com");

    private static async Task<string> AuthenticateAsync(string username)
    {
        using var client = ProgramTest.NewClient;
        using var response = await client.PostAsJsonAsync("api/authenticate", new
        {
            username,
            password = AuthorizationConstants.DEFAULT_PASSWORD
        });
        response.EnsureSuccessStatusCode();
        var authentication = await response.Content.ReadFromJsonAsync<AuthenticateResponse>();
        return authentication is { Result: true, Token: { Length: > 0 } token }
            ? token : throw new InvalidOperationException("The test user could not authenticate.");
    }
}
