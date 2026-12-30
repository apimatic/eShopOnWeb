using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

public static class ApiTokenHelper
{
    public static Task<string> GetAdminUserTokenAsync(HttpClient client) => GetTokenAsync(client, "admin@microsoft.com");

    public static Task<string> GetNormalUserTokenAsync(HttpClient client) => GetTokenAsync(client, "demouser@microsoft.com");

    private static async Task<string> GetTokenAsync(HttpClient client, string username)
    {
        using var login = await client.PostAsJsonAsync("api/authenticate", new AuthenticateRequest
        {
            Username = username,
            Password = AuthorizationConstants.DEFAULT_PASSWORD
        });
        login.EnsureSuccessStatusCode();
        var credentials = await login.Content.ReadFromJsonAsync<AuthenticateResponse>();
        Assert.IsTrue(credentials?.Result);
        return credentials!.Token;
    }
}
