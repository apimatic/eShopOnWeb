using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private sealed class FakeMaxio : DelegatingHandler
    {
        public ConcurrentBag<string> Calls { get; } = new();
        public int SubscriptionPosts;
        public bool CustomerExists;
        public bool SubscriptionExists;
        public bool DropConnectionAfterCreatingSubscription;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, System.Threading.CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            Calls.Add(request.Method + " " + path);
            if (request.Method == HttpMethod.Post) await Task.Delay(300, ct); // widen the double-click window
            HttpResponseMessage Json(HttpStatusCode code, string body) =>
                new(code) { Content = new StringContent(body, Encoding.UTF8, "application/json"), RequestMessage = request };

            if (path.Contains("/product_families/") && path.EndsWith("/products.json"))
                return Json(HttpStatusCode.OK, """[{"product":{"id":1,"handle":"eshop-pro","name":"Pro Plan","price_in_cents":29900,"interval":1,"interval_unit":"month"}}]""");
            if (path.EndsWith("/customers/lookup.json"))
                return CustomerExists
                    ? Json(HttpStatusCode.OK, """{"customer":{"id":10,"reference":"x"}}""")
                    : Json(HttpStatusCode.NotFound, "{}");
            if (request.Method == HttpMethod.Post && path.EndsWith("/customers.json"))
            {
                CustomerExists = true;
                return Json(HttpStatusCode.Created, """{"customer":{"id":10}}""");
            }
            if (request.Method == HttpMethod.Post && path.EndsWith("/subscriptions.json"))
            {
                System.Threading.Interlocked.Increment(ref SubscriptionPosts);
                SubscriptionExists = true;
                if (DropConnectionAfterCreatingSubscription) throw new HttpRequestException("connection reset");
                return Json(HttpStatusCode.Created, SubJson);
            }
            if (path.EndsWith("/subscriptions/lookup.json"))
                return SubscriptionExists ? Json(HttpStatusCode.OK, SubJson) : Json(HttpStatusCode.NotFound, "{}");
            return Json(HttpStatusCode.NotFound, "{}");
        }

        private const string SubJson =
            """{"subscription":{"id":5,"state":"active","product_price_in_cents":29900,"next_assessment_at":"2027-01-01T00:00:00Z","product":{"id":1,"handle":"eshop-pro","name":"Pro Plan"}}}""";
    }

    private static (HttpClient client, FakeMaxio fake) NewClient(bool admin = false)
    {
        var fake = new FakeMaxio();
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b.ConfigureServices(s =>
            s.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => { fake.InnerHandler = new HttpClientHandler(); return fake; })));
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", admin ? ApiTokenHelper.GetAdminUserToken() : ApiTokenHelper.GetNormalUserToken());
        return (client, fake);
    }

    [TestMethod]
    public async Task RequiresJwt()
    {
        var (client, _) = NewClient();
        client.DefaultRequestHeaders.Authorization = null;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/my-subscriptions")).StatusCode);
    }

    [TestMethod]
    public async Task ListsPlans()
    {
        var (client, _) = NewClient();
        var response = await client.GetAsync("api/subscription-plans");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "eshop-pro");
    }

    [TestMethod]
    public async Task RejectsPlanNotOfferedByMaxio()
    {
        var (client, fake) = NewClient();
        var response = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "made-up" });
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.AreEqual(0, fake.SubscriptionPosts);
    }

    [TestMethod]
    public async Task DoubleSubmitCreatesOneSubscription()
    {
        var (client, fake) = NewClient();
        var first = client.PostAsJsonAsync("api/subscriptions", new { planHandle = "eshop-pro" });
        var second = client.PostAsJsonAsync("api/subscriptions", new { planHandle = "eshop-pro" });
        var results = await Task.WhenAll(first, second);

        Assert.AreEqual(1, fake.SubscriptionPosts);
        Assert.IsTrue(results[0].StatusCode == HttpStatusCode.OK || results[1].StatusCode == HttpStatusCode.OK);

        var again = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "eshop-pro" });
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode);
        StringAssert.Contains(await again.Content.ReadAsStringAsync(), "\"alreadySubscribed\":true");
        Assert.AreEqual(1, fake.SubscriptionPosts);
    }

    [TestMethod]
    public async Task ConnectionFailureAfterMaxioActedIsReconciledNotReportedAsFailure()
    {
        var (client, fake) = NewClient(admin: true); // own user: the in-memory claim store is shared across hosts
        fake.DropConnectionAfterCreatingSubscription = true;

        var response = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "eshop-pro" });

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "\"id\":5");
        Assert.AreEqual(1, fake.SubscriptionPosts); // the SDK does not resend a POST
    }
}
