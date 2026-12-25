using System.Net.Http.Json;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;

namespace PublicApiIntegrationTests;

public static class ApiTokenHelper
{
    public static string GetAdminUserToken() => Authenticate("admin@microsoft.com");
    public static string GetNormalUserToken() => Authenticate("demouser@microsoft.com");

    private static string Authenticate(string username)
    {
        using var client = ProgramTest.NewClient;
        using var response = client.PostAsJsonAsync("/api/authenticate", new { username, password = AuthorizationConstants.DEFAULT_PASSWORD }).GetAwaiter().GetResult();
        response.EnsureSuccessStatusCode();
        return response.Content.ReadFromJsonAsync<AuthenticateResponse>().GetAwaiter().GetResult()!.Token;
    }
}
