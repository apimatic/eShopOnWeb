using System.Net.Http;
using System.Text;
using System.Text.Json;
using Microsoft.eShopWeb.ApplicationCore.Constants;

namespace PublicApiIntegrationTests;

public static class ApiTokenHelper
{
    public static string GetAdminUserToken() => Authenticate("admin@microsoft.com");
    public static string GetNormalUserToken() => Authenticate("demouser@microsoft.com");

    private static string Authenticate(string username)
    {
        using var content = new StringContent(JsonSerializer.Serialize(new { username, password = AuthorizationConstants.DEFAULT_PASSWORD }), Encoding.UTF8, "application/json");
        using var response = ProgramTest.NewClient.PostAsync("api/authenticate", content).GetAwaiter().GetResult();
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(response.Content.ReadAsStringAsync().GetAwaiter().GetResult());
        return json.RootElement.GetProperty("token").GetString()!;
    }
}
