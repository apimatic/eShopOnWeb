using System;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>Stands in for Maxio so the Subscribe flow can be exercised without the network.</summary>
internal sealed class FakeMaxioHandler : HttpMessageHandler
{
    public int SubscriptionPosts;
    public bool RefuseSubscription;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var path = request.RequestUri!.AbsolutePath;
        static HttpResponseMessage Json(HttpStatusCode code, string body) =>
            new(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

        if (path.Contains("/products") && request.Method == HttpMethod.Get)
            return Json(HttpStatusCode.OK, """[{"product":{"handle":"eshop-pro","name":"Pro","price_in_cents":29900,"interval":1,"interval_unit":"month"}}]""");
        if (path.Contains("customers/lookup"))
            return Json(HttpStatusCode.NotFound, """{"errors":["not found"]}""");
        if (path.EndsWith("/customers.json") && request.Method == HttpMethod.Post)
            return Json(HttpStatusCode.Created, """{"customer":{"id":11,"reference":"demouser@microsoft.com"}}""");
        if (path.EndsWith("/subscriptions.json") && request.Method == HttpMethod.Post)
        {
            Interlocked.Increment(ref SubscriptionPosts);
            await Task.Delay(400, ct);
            if (RefuseSubscription)
                return Json(HttpStatusCode.UnprocessableEntity, """{"errors":["No payment method was on file"]}""");
            return Json(HttpStatusCode.Created,
                """{"subscription":{"id":77,"state":"active","product_price_in_cents":29900,"next_assessment_at":"2030-01-01T00:00:00Z","product":{"handle":"eshop-pro","name":"Pro","interval":1,"interval_unit":"month"}}}""");
        }
        if (path.Contains("/subscriptions/77"))
            return Json(HttpStatusCode.OK,
                """{"subscription":{"id":77,"state":"active","product_price_in_cents":29900,"next_assessment_at":"2030-01-01T00:00:00Z","product":{"handle":"eshop-pro","name":"Pro","interval":1,"interval_unit":"month"}}}""");
        return Json(HttpStatusCode.NotFound, "{}");
    }
}

[TestClass]
public class SubscriptionEndpointsTests
{
    private static (HttpClient Client, FakeMaxioHandler Maxio) NewClient()
    {
        var maxio = new FakeMaxioHandler();
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b.ConfigureServices(services =>
            services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => maxio)));
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetTokenForUser($"shopper-{Guid.NewGuid():N}@test.local"));
        return (client, maxio);
    }

    private static StringContent Body(string plan) =>
        new($$"""{"planHandle":"{{plan}}"}""", Encoding.UTF8, "application/json");

    [TestMethod]
    public async Task RequiresAuthentication()
    {
        var (client, _) = NewClient();
        client.DefaultRequestHeaders.Authorization = null;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
    }

    [TestMethod]
    public async Task RejectsPlanNotInTheFamilyList()
    {
        var (client, maxio) = NewClient();
        var response = await client.PostAsync("api/subscriptions", Body("not-offered"));
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.AreEqual(0, maxio.SubscriptionPosts);
    }

    [TestMethod]
    public async Task DoubleSubmitReachesMaxioOnce()
    {
        var (client, maxio) = NewClient();
        var results = await Task.WhenAll(
            client.PostAsync("api/subscriptions", Body("eshop-pro")),
            client.PostAsync("api/subscriptions", Body("eshop-pro")));

        Assert.AreEqual(1, maxio.SubscriptionPosts);
        Assert.IsTrue(results.Any(r => r.StatusCode == HttpStatusCode.Created));
        var mine = await client.GetStringAsync("api/my-subscriptions");
        StringAssert.Contains(mine, "\"state\":\"active\"");
    }

    [TestMethod]
    public async Task RefusedSubscriptionReleasesTheClaim()
    {
        var (client, maxio) = NewClient();
        maxio.RefuseSubscription = true;
        var first = await client.PostAsync("api/subscriptions", Body("eshop-pro"));
        Assert.AreEqual((HttpStatusCode)422, first.StatusCode);

        maxio.RefuseSubscription = false;
        var second = await client.PostAsync("api/subscriptions", Body("eshop-pro"));
        Assert.AreEqual(HttpStatusCode.Created, second.StatusCode);
        Assert.AreEqual(2, maxio.SubscriptionPosts);
    }
}
