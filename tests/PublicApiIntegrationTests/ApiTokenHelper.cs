using System.Net.Http.Json;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;

namespace PublicApiIntegrationTests;

public static class ApiTokenHelper
{
    public static string GetAdminUserToken() => CreateToken("admin@microsoft.com");
    public static string GetNormalUserToken() => CreateToken("demouser@microsoft.com");

    private static string CreateToken(string userName)
    {
        using var client = ProgramTest.NewClient;
        using var response = client.PostAsJsonAsync("api/authenticate", new { username = userName, password = AuthorizationConstants.DEFAULT_PASSWORD }).GetAwaiter().GetResult();
        response.EnsureSuccessStatusCode();
        var result = response.Content.ReadFromJsonAsync<AuthenticateResponse>().GetAwaiter().GetResult();
        return !string.IsNullOrEmpty(result?.Token) ? result.Token : throw new System.InvalidOperationException("Test authentication failed.");
    }
}
