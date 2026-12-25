using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

internal static class ApiTokenHelper
{
    public static async Task<string> GetTokenAsync(HttpClient client, string username = "demouser@microsoft.com")
    {
        using var response = await client.PostAsJsonAsync("api/authenticate", new
        {
            username,
            password = AuthorizationConstants.DEFAULT_PASSWORD
        });
        response.EnsureSuccessStatusCode();
        var auth = await response.Content.ReadFromJsonAsync<AuthenticateResponse>();
        Assert.IsTrue(auth?.Result);
        return auth!.Token;
    }
}
