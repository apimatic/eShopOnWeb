using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;

namespace PublicApiIntegrationTests;

public static class ApiTokenHelper
{
    public static Task<string> GetAdminUserTokenAsync(HttpClient client) => GetTokenAsync(client, "admin@microsoft.com");

    public static Task<string> GetNormalUserTokenAsync(HttpClient client) => GetTokenAsync(client, "demouser@microsoft.com");

    private static async Task<string> GetTokenAsync(HttpClient client, string userName)
    {
        var request = new AuthenticateRequest
        {
            Username = userName,
            Password = AuthorizationConstants.DEFAULT_PASSWORD
        };
        using var content = new StringContent(JsonSerializer.Serialize(request), Encoding.UTF8, "application/json");
        using var response = await client.PostAsync("api/authenticate", content);
        response.EnsureSuccessStatusCode();

        var body = await response.Content.ReadAsStringAsync();
        var result = JsonSerializer.Deserialize<AuthenticateResponse>(body, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        });
        if (result is not { Result: true, Token: not null })
        {
            throw new HttpRequestException("The test account could not obtain a PublicApi bearer token.");
        }

        return result.Token;
    }
}
