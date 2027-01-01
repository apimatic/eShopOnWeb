using System.Net.Http.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests;

public static class ApiTokenHelper
{
    public static Task<string> GetAdminUserToken() => GetToken("admin@microsoft.com");
    public static Task<string> GetNormalUserToken() => GetToken("demouser@microsoft.com");

    private static async Task<string> GetToken(string username)
    {
        using var client = ProgramTest.NewClient;
        using var response = await client.PostAsJsonAsync("api/authenticate", new { username, password = "Pass@word1" });
        response.EnsureSuccessStatusCode();
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync());
        return body?["token"]?.GetValue<string>() ?? throw new System.InvalidOperationException("Authentication failed.");
    }
}
