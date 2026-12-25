using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.eShopWeb.ApplicationCore.Constants;

namespace PublicApiIntegrationTests;

public static class ApiTokenHelper
{
    public static string GetAdminUserToken() => GetToken("admin@microsoft.com");
    public static string GetNormalUserToken() => GetToken("demouser@microsoft.com");

    private static string GetToken(string username)
    {
        using var client = ProgramTest.NewClient;
        using var response = client.PostAsJsonAsync("/api/authenticate", new { username, password = AuthorizationConstants.DEFAULT_PASSWORD }).GetAwaiter().GetResult();
        response.EnsureSuccessStatusCode();
        using var body = JsonDocument.Parse(response.Content.ReadAsStringAsync().GetAwaiter().GetResult());
        return body.RootElement.GetProperty("token").GetString()!;
    }
}
