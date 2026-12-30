using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static PublicApiIntegrationTests.SubscriptionEndpoints.MaxioStub;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>The subscription endpoints through the real PublicApi host, with Maxio replaced by a stub.</summary>
[TestClass]
public class SubscriptionEndpointsTest
{
    private static HttpClient ClientFor(MaxioStub stub, string? token)
    {
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
                services.AddHttpClient(BillingServiceCollectionExtensions.MaxioHttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => stub)));
        var client = factory.CreateClient();
        if (token is not null)
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static StringContent Body(string json) => new(json, Encoding.UTF8, "application/json");

    [TestMethod]
    public async Task EndpointsRequireAToken()
    {
        var client = ClientFor(new MaxioStub(), token: null);

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsync("api/subscriptions", Body("{\"planHandle\":\"eshop-pro\"}"))).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsync("api/subscriptions/1/switch", Body("{\"planHandle\":\"basic-plan\"}"))).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsync("api/subscriptions/1/cancel", null)).StatusCode);
    }

    [TestMethod]
    public async Task ListsPlansOfTheConfiguredFamily()
    {
        var stub = new MaxioStub().On($"GET {FamilyPath}", HttpStatusCode.OK, Products("eshop-pro", "basic-plan"));
        var client = ClientFor(stub, ApiTokenHelper.GetNormalUserToken());

        var response = await client.GetAsync("api/subscription-plans");

        response.EnsureSuccessStatusCode();
        var model = (await response.Content.ReadAsStringAsync()).FromJson<ListSubscriptionPlansResponse>();
        Assert.AreEqual(2, model!.Plans.Count);
        Assert.AreEqual("eshop-pro", model.Plans[0].Handle);
        Assert.IsFalse(model.IsTruncated);
        Assert.AreEqual("maxio.test", stub.Requests[0].Uri.Host);
    }

    [TestMethod]
    public async Task SubscribeReturns201ThenTheSameSubscriptionWith200()
    {
        var created = false;
        var stub = new MaxioStub()
            .On($"GET {FamilyPath}", HttpStatusCode.OK, Products("eshop-pro", "basic-plan"))
            .On($"GET {LookupPath}", HttpStatusCode.OK, Customer(10, "demouser@microsoft.com"))
            .On($"GET {CustomerSubscriptionsPath(10)}", _ => Json(HttpStatusCode.OK, created ? SubscriptionList((21, "active", "eshop-pro")) : "[]"))
            .On($"POST {SubscriptionsPath}", _ => { created = true; return Json(HttpStatusCode.Created, Subscription(21, "active", "eshop-pro")); });
        var client = ClientFor(stub, ApiTokenHelper.GetNormalUserToken());

        var first = await client.PostAsync("api/subscriptions", Body("{\"planHandle\":\"eshop-pro\"}"));
        var second = await client.PostAsync("api/subscriptions", Body("{\"planHandle\":\"eshop-pro\"}"));

        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        var model = (await second.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>();
        Assert.AreEqual(21, model!.Subscription.Id);
        Assert.AreEqual("eshop-pro", model.Subscription.PlanHandle);
        Assert.AreEqual("active", model.Subscription.State);
        Assert.AreEqual(1, stub.Count("POST", SubscriptionsPath));
    }

    [TestMethod]
    public async Task UnknownPlanIs400()
    {
        var stub = new MaxioStub().On($"GET {FamilyPath}", HttpStatusCode.OK, Products("eshop-pro"));
        var client = ClientFor(stub, ApiTokenHelper.GetNormalUserToken());

        var response = await client.PostAsync("api/subscriptions", Body("{\"planHandle\":\"nope\"}"));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task CancelOfAnotherUsersSubscriptionIs404()
    {
        var stub = new MaxioStub()
            .On($"GET {LookupPath}", HttpStatusCode.OK, Customer(10, "demouser@microsoft.com"))
            .On($"GET {CustomerSubscriptionsPath(10)}", HttpStatusCode.OK, SubscriptionList((21, "active", "eshop-pro")));
        var client = ClientFor(stub, ApiTokenHelper.GetNormalUserToken());

        var response = await client.PostAsync("api/subscriptions/999/cancel", null);

        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        Assert.AreEqual(0, stub.Count("DELETE", SubscriptionPath(999)));
    }

    [TestMethod]
    public async Task MaxioOutageIs502WithoutLeakingDetails()
    {
        var stub = new MaxioStub().On($"GET {FamilyPath}", _ => throw new HttpRequestException("connection refused to secret-host"));
        var client = ClientFor(stub, ApiTokenHelper.GetNormalUserToken());

        var response = await client.GetAsync("api/subscription-plans");
        var text = await response.Content.ReadAsStringAsync();

        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.IsFalse(text.Contains("secret-host"));
        Assert.IsFalse(text.Contains("MaxioAdvancedBilling"));
    }
}
