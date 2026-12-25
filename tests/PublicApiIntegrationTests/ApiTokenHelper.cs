using System.Net.Http.Json;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;

namespace PublicApiIntegrationTests;

public static class ApiTokenHelper
{
    public static string GetAdminUserToken() => GetToken("admin@microsoft.com");
    public static string GetNormalUserToken() => GetToken("demouser@microsoft.com");

    private static string GetToken(string username)
    {
        using var client = ProgramTest.NewClient;
        using var response = client.PostAsJsonAsync("api/authenticate", new AuthenticateRequest
        {
            Username = username,
            Password = AuthorizationConstants.DEFAULT_PASSWORD
        }).GetAwaiter().GetResult();
        response.EnsureSuccessStatusCode();
        var result = response.Content.ReadFromJsonAsync<AuthenticateResponse>().GetAwaiter().GetResult()!;
        if (!result.Result || string.IsNullOrWhiteSpace(result.Token)) throw new System.InvalidOperationException("Test authentication did not return a token.");
        return result.Token;
    }
}
