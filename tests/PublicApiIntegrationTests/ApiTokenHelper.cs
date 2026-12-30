using System.Net.Http.Json;
using System;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;

namespace PublicApiIntegrationTests;

public static class ApiTokenHelper
{
    public static string GetAdminUserToken() => GetToken("admin@microsoft.com");
    public static string GetNormalUserToken() => GetToken("demouser@microsoft.com");

    private static string GetToken(string username)
    {
        using var client = ProgramTest.NewClient;
        using var response = client.PostAsJsonAsync("api/authenticate", new { username, password = "Pass@word1" }).GetAwaiter().GetResult();
        response.EnsureSuccessStatusCode();
        var result = response.Content.ReadFromJsonAsync<AuthenticateResponse>().GetAwaiter().GetResult();
        return !string.IsNullOrEmpty(result?.Token) ? result.Token : throw new InvalidOperationException("Test user authentication did not issue a token.");
    }
}
