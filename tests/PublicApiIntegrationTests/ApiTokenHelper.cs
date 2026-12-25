using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

internal static class ApiTokenHelper
{
    public static Task<string> GetAdminUserTokenAsync(HttpClient client) => GetTokenAsync(client, "admin@microsoft.com");

    public static Task<string> GetNormalUserTokenAsync(HttpClient client) => GetTokenAsync(client, "demouser@microsoft.com");

    public static async Task<string> GetTokenAsync(HttpClient client, string username)
    {
        using var response = await client.PostAsJsonAsync("/api/authenticate", new
        {
            username,
            password = AuthorizationConstants.DEFAULT_PASSWORD
        });
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<AuthenticateResponse>();
        Assert.IsNotNull(body);
        Assert.IsTrue(body.Result);
        Assert.IsFalse(string.IsNullOrWhiteSpace(body.Token));
        return body.Token;
    }
}
