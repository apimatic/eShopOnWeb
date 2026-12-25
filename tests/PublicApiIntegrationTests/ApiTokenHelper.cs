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
        using var client = ProgramTest.NewClient;
        using var body = new StringContent(JsonSerializer.Serialize(new
        {
            username,
            password = AuthorizationConstants.DEFAULT_PASSWORD
        }), Encoding.UTF8, "application/json");
        using var response = client.PostAsync("/api/authenticate", body).GetAwaiter().GetResult();
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(response.Content.ReadAsStringAsync().GetAwaiter().GetResult());
        return json.RootElement.GetProperty("token").GetString()!;
    }
}
