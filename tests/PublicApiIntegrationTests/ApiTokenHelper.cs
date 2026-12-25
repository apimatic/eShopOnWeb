using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

internal static class ApiTokenHelper
{
    public const string AdminEmail = "admin@microsoft.com";
    public const string DemoEmail = "demouser@microsoft.com";

    public static async Task<string> AuthenticateAsync(HttpClient client, string email, bool expectCookie = false)
    {
        using var response = await client.PostAsJsonAsync("/api/authenticate", new AuthenticateRequest
        {
            Username = email,
            Password = AuthorizationConstants.DEFAULT_PASSWORD
        });
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var auth = await response.Content.ReadFromJsonAsync<AuthenticateResponse>();
        Assert.IsTrue(auth?.Result == true, "Expected the seeded PublicApi account to authenticate.");
        if (expectCookie)
        {
            Assert.IsTrue(response.Headers.Contains("Set-Cookie"));
        }
        Assert.IsFalse(string.IsNullOrWhiteSpace(auth!.Token));
        return auth.Token!;
    }
}
