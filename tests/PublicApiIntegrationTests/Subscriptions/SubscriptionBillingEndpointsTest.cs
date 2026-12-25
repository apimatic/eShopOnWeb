using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.Subscriptions;

[TestClass]
public class SubscriptionBillingEndpointsTest
{
    [TestMethod]
    public async Task ShopperCanBrowseSubscribeAndReadTheirSubscriptionIdempotently()
    {
        ProgramTest.MaxioHandler.Reset(dropCustomerResponse: true, dropSubscriptionResponse: true);
        using var client = ProgramTest.NewClient;

        var anonymous = await client.GetAsync("api/subscription-plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.AreEqual(0, ProgramTest.MaxioHandler.Requests.Count);

        var authenticateRequest = new AuthenticateRequest
        {
            Username = "demouser@microsoft.com",
            Password = AuthorizationConstants.DEFAULT_PASSWORD
        };
        var authenticateResponse = await client.PostAsync(
            "api/authenticate",
            new StringContent(JsonSerializer.Serialize(authenticateRequest), Encoding.UTF8, "application/json"));
        Assert.AreEqual(HttpStatusCode.OK, authenticateResponse.StatusCode);
        using var authenticateDocument = JsonDocument.Parse(await authenticateResponse.Content.ReadAsStringAsync());
        Assert.IsTrue(authenticateDocument.RootElement.GetProperty("result").GetBoolean());
        var accessToken = authenticateDocument.RootElement.GetProperty("token").GetString();
        Assert.IsTrue(accessToken?.Length > 20, "The authenticate endpoint did not return a JWT.");
        using var plansRequest = new HttpRequestMessage(HttpMethod.Get, "api/subscription-plans");
        plansRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        var plansRequestStart = ProgramTest.MaxioHandler.Requests.Count;
        var plansResponse = await client.SendAsync(plansRequest);
        Assert.AreEqual(
            HttpStatusCode.OK,
            plansResponse.StatusCode,
            $"Auth challenge: {string.Join(",", plansResponse.Headers.WwwAuthenticate)}. {await plansResponse.Content.ReadAsStringAsync()}");
        using (var plansDocument = JsonDocument.Parse(await plansResponse.Content.ReadAsStringAsync()))
        {
            var plans = plansDocument.RootElement.GetProperty("plans");
            Assert.AreEqual(2, plans.GetArrayLength());
            Assert.AreEqual("stub-pro", plans[0].GetProperty("handle").GetString());
            Assert.AreEqual(299m, plans[0].GetProperty("price").GetDecimal());
            Assert.AreEqual("USD", plans[0].GetProperty("currency").GetString());
        }
        AssertSiteIsFirstMaxioRequestSince(plansRequestStart);

        var subscribeBody = new StringContent(
            """{"planHandle":"stub-pro","firstName":"Demo","lastName":"Shopper"}""",
            Encoding.UTF8,
            "application/json");
        var subscribeRequestStart = ProgramTest.MaxioHandler.Requests.Count;
        var subscribed = await client.PostAsync("api/subscriptions", subscribeBody);
        Assert.AreEqual(HttpStatusCode.OK, subscribed.StatusCode);
        AssertSiteIsFirstMaxioRequestSince(subscribeRequestStart);

        using (var subscriptionDocument = JsonDocument.Parse(await subscribed.Content.ReadAsStringAsync()))
        {
            var subscription = subscriptionDocument.RootElement.GetProperty("subscription");
            Assert.IsFalse(subscriptionDocument.RootElement.GetProperty("isPending").GetBoolean());
            Assert.AreEqual("stub-pro", subscription.GetProperty("planHandle").GetString());
            Assert.AreEqual(299m, subscription.GetProperty("price").GetDecimal());
            Assert.AreEqual("USD", subscription.GetProperty("currency").GetString());
            Assert.AreEqual("active", subscription.GetProperty("state").GetString());
            Assert.AreEqual("2027-01-15T12:00:00+00:00", subscription.GetProperty("nextBillingDate").GetString());
        }

        var duplicateRequestStart = ProgramTest.MaxioHandler.Requests.Count;
        var duplicate = await client.PostAsync(
            "api/subscriptions",
            new StringContent("""{"planHandle":"stub-pro","firstName":"Demo","lastName":"Shopper"}""", Encoding.UTF8, "application/json"));
        Assert.AreEqual(HttpStatusCode.OK, duplicate.StatusCode);
        AssertSiteIsFirstMaxioRequestSince(duplicateRequestStart);
        Assert.AreEqual(1, ProgramTest.MaxioHandler.CustomerCreateCount);
        Assert.AreEqual(1, ProgramTest.MaxioHandler.SubscriptionCreateCount);

        var mySubscriptionsRequestStart = ProgramTest.MaxioHandler.Requests.Count;
        var mySubscriptionsResponse = await client.GetAsync("api/my-subscriptions");
        Assert.AreEqual(HttpStatusCode.OK, mySubscriptionsResponse.StatusCode);
        AssertSiteIsFirstMaxioRequestSince(mySubscriptionsRequestStart);
        using (var mySubscriptionsDocument = JsonDocument.Parse(await mySubscriptionsResponse.Content.ReadAsStringAsync()))
        {
            var subscriptions = mySubscriptionsDocument.RootElement.GetProperty("subscriptions");
            Assert.AreEqual(1, subscriptions.GetArrayLength());
            Assert.AreEqual("stub-pro", subscriptions[0].GetProperty("planHandle").GetString());
            Assert.AreEqual("active", subscriptions[0].GetProperty("state").GetString());
        }

        Assert.AreEqual(1, ProgramTest.MaxioHandler.Requests.Count(request =>
            request.Method == HttpMethod.Post && request.Path.EndsWith("/customers.json", StringComparison.Ordinal)));
        Assert.AreEqual(1, ProgramTest.MaxioHandler.Requests.Count(request =>
            request.Method == HttpMethod.Post && request.Path.EndsWith("/subscriptions.json", StringComparison.Ordinal)));

        var createSubscriptionRequest = ProgramTest.MaxioHandler.Requests.Single(request =>
            request.Method == HttpMethod.Post && request.Path.EndsWith("/subscriptions.json", StringComparison.Ordinal));
        using var createSubscriptionDocument = JsonDocument.Parse(createSubscriptionRequest.Body!);
        Assert.AreEqual(
            "remittance",
            createSubscriptionDocument.RootElement.GetProperty("subscription").GetProperty("payment_collection_method").GetString());
    }

    private static void AssertSiteIsFirstMaxioRequestSince(int requestStart)
    {
        var firstRequest = ProgramTest.MaxioHandler.Requests.Skip(requestStart).FirstOrDefault();
        Assert.IsNotNull(firstRequest);
        Assert.IsTrue(firstRequest.Path.EndsWith("/site.json", StringComparison.Ordinal));
    }
}
