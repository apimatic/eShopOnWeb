using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// Tests for the Maxio-backed subscription endpoints. These cases are deterministic and
/// never call the Maxio API: they cover authentication enforcement and request validation,
/// which happen before any billing-system interaction. Full subscribe/list flows are
/// verified manually against a Maxio sandbox (see src/PublicApi/README.md).
/// </summary>
[TestClass]
public class SubscriptionEndpointsTest
{
    [TestMethod]
    public async Task SubscriptionPlans_RequireAuthentication()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/subscription-plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task MySubscriptions_RequireAuthentication()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/my-subscriptions");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task CreateSubscription_RequiresAuthentication()
    {
        var content = new StringContent(JsonSerializer.Serialize(new { productHandle = "eshop-pro" }), Encoding.UTF8, "application/json");
        var response = await ProgramTest.NewClient.PostAsync("api/subscriptions", content);
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task CreateSubscription_RejectsMissingProductHandle()
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());

        var content = new StringContent(JsonSerializer.Serialize(new { }), Encoding.UTF8, "application/json");
        var response = await client.PostAsync("api/subscriptions", content);

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }
}