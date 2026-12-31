using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests;

/// <summary>
/// Never reaches Maxio: settings are blanked, so these cover routing, authentication, validation
/// and error mapping only.
/// </summary>
[TestClass]
public class SubscriptionEndpointsTest
{
    private static WebApplicationFactory<Program> _unconfigured = null!;

    [ClassInitialize]
    public static void ClassInitialize(TestContext _)
    {
        _unconfigured = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            foreach (var key in new[] { "ApiKey", "Subdomain", "ProductFamilyHandle", "BaseUrl" })
            {
                builder.UseSetting($"Maxio:{key}", "");
            }
        });
    }

    [ClassCleanup]
    public static void ClassCleanup() => _unconfigured.Dispose();

    private static HttpClient Client(string? token)
    {
        // https, so that the redirect middleware can't drop the Authorization header.
        var client = _unconfigured.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new System.Uri("https://localhost")
        });
        if (token is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        return client;
    }

    [TestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("GET", "api/my-subscriptions")]
    [DataRow("POST", "api/subscriptions")]
    public async Task RequiresAToken(string method, string path)
    {
        var response = await Client(null).SendAsync(new HttpRequestMessage(new HttpMethod(method), path));

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task RejectsARequestWithoutAPlanHandle()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken())
            .PostAsJsonAsync("api/subscriptions", new Dictionary<string, string>());

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    [DataRow("api/subscription-plans")]
    [DataRow("api/my-subscriptions")]
    public async Task ReportsUnavailableWithoutLeakingDetailsWhenNotConfigured(string path)
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync(path);

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.IsFalse(body.Contains("Maxio"), body);
    }
}
