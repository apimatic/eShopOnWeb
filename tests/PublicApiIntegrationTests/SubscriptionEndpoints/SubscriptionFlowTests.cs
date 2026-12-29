using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionFlowTests
{
    [TestMethod]
    public async Task RejectsAnonymousRequestsAndHandlesOutsideTheOfferedFamily()
    {
        var provider = new MaxioStub();
        using var app = CreateApp(provider);
        using var client = CreateHttpsClient(app);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "sample" })).StatusCode);

        await SignInAsync(client, "demouser@microsoft.com");
        var plan = (await client.GetFromJsonAsync<SubscriptionPlanDto[]>("api/subscription-plans"))!.Single();
        Assert.AreEqual("sample", plan.Handle);
        Assert.AreEqual("USD", plan.Currency);
        Assert.AreEqual(HttpStatusCode.NotFound, (await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "other" })).StatusCode);
        Assert.AreEqual(0, provider.CustomerWrites);
        Assert.AreEqual(0, provider.SubscriptionWrites);
    }

    [TestMethod]
    public async Task ConcurrentEnrollmentCreatesOneOfEachResourceAndListsOnlyTheSignedInAccount()
    {
        var provider = new MaxioStub();
        using var app = CreateApp(provider);
        using var shopper = CreateHttpsClient(app);
        await SignInAsync(shopper, "demouser@microsoft.com");
        var enrollments = await Task.WhenAll(
            shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = "sample" }),
            shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = "sample" }));
        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.Created, HttpStatusCode.OK }, enrollments.Select(r => r.StatusCode).ToArray());
        foreach (var enrollment in enrollments)
        {
            var subscription = await enrollment.Content.ReadFromJsonAsync<SubscriptionDto>();
            Assert.AreEqual(901, subscription!.Id);
            Assert.AreEqual("active", subscription.State);
            Assert.AreEqual(2900L, subscription.PriceInCents);
            Assert.IsNotNull(subscription.NextBillingDate);
        }

        var subscriptions = await shopper.GetFromJsonAsync<SubscriptionDto[]>("api/my-subscriptions");
        Assert.AreEqual(901, subscriptions!.Single().Id);
        using var other = CreateHttpsClient(app);
        await SignInAsync(other, "admin@microsoft.com");
        Assert.AreEqual(0, (await other.GetFromJsonAsync<SubscriptionDto[]>("api/my-subscriptions"))!.Length);
        Assert.AreEqual(1, provider.CustomerWrites);
        Assert.AreEqual(1, provider.SubscriptionWrites);
    }

    [TestMethod]
    public async Task ReconcilesBothWritesAfterLostResponsesWithoutResending()
    {
        var provider = new MaxioStub(dropCreateResponses: true);
        using var app = CreateApp(provider);
        using var shopper = CreateHttpsClient(app);
        await SignInAsync(shopper, "demouser@microsoft.com");
        var response = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = "sample" });
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(901, (await response.Content.ReadFromJsonAsync<SubscriptionDto>())!.Id);
        Assert.AreEqual(1, provider.CustomerWrites);
        Assert.AreEqual(1, provider.SubscriptionWrites);
    }

    private static HttpClient CreateHttpsClient(WebApplicationFactory<Program> app) =>
        app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });

    private static WebApplicationFactory<Program> CreateApp(MaxioStub handler) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("UseOnlyInMemoryDatabase", "true");
            builder.UseSetting("Maxio:ApiKey", "test-key");
            builder.UseSetting("Maxio:Subdomain", "test-subdomain");
            builder.UseSetting("Maxio:ProductFamilyHandle", "sample-family");
            builder.UseSetting("Maxio:BaseUrl", "https://maxio.invalid/billing");
            var identityDatabase = $"BillingTest-{Guid.NewGuid():N}";
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<DbContextOptions<AppIdentityDbContext>>();
                services.AddScoped(_ => new DbContextOptionsBuilder<AppIdentityDbContext>()
                    .UseInMemoryDatabase(identityDatabase).Options);
                services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => handler);
            });
        });

    private static async Task SignInAsync(HttpClient client, string username)
    {
        var response = await client.PostAsJsonAsync("api/authenticate", new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        response.EnsureSuccessStatusCode();
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", body.RootElement.GetProperty("token").GetString());
    }

    private sealed class MaxioStub(bool dropCreateResponses = false) : HttpMessageHandler
    {
        private readonly ConcurrentDictionary<string, int> _customers = new();
        private readonly ConcurrentDictionary<string, string> _subscriptions = new();
        private int _customerWrites;
        private int _subscriptionWrites;

        public int CustomerWrites => _customerWrites;
        public int SubscriptionWrites => _subscriptionWrites;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.AreEqual("maxio.invalid", request.RequestUri!.Host);
            Assert.AreEqual("Basic", request.Headers.Authorization!.Scheme);
            var path = request.RequestUri.AbsolutePath;
            if (request.Method == HttpMethod.Get)
            {
                return path switch
                {
                    "/billing/products.json" => Json($"""[{Product("sample", "sample-family")},{Product("other", "other-family")}]"""),
                    "/billing/site.json" => Json("""{"site":{"relationship_invoicing_enabled":true,"currency":"USD","test":true}}"""),
                    "/billing/customers/lookup.json" => FindCustomer(ReferenceFrom(request)),
                    "/billing/subscriptions/lookup.json" => _subscriptions.TryGetValue(ReferenceFrom(request), out var subscription)
                        ? Json(subscription) : Json("{}", HttpStatusCode.NotFound),
                    "/billing/customers/801/subscriptions.json" => Json("[" + string.Join(",", _subscriptions.Values) + "]"),
                    _ => throw new AssertFailedException($"Unexpected read {path}")
                };
            }

            using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            // Keep the write in flight long enough to exercise a competing request's claim.
            await Task.Delay(100, cancellationToken);
            switch (path)
            {
                case "/billing/customers.json":
                    Interlocked.Increment(ref _customerWrites);
                    var customerReference = document.RootElement.GetProperty("customer").GetProperty("reference").GetString()!;
                    _customers[customerReference] = 801;
                    return CreateResponse(FindCustomer(customerReference));
                case "/billing/subscriptions.json":
                    Interlocked.Increment(ref _subscriptionWrites);
                    var subscriptionBody = document.RootElement.GetProperty("subscription");
                    var reference = subscriptionBody.GetProperty("reference").GetString()!;
                    Assert.AreEqual(801, subscriptionBody.GetProperty("customer_id").GetInt32());
                    Assert.AreEqual("sample", subscriptionBody.GetProperty("product_handle").GetString());
                    Assert.AreEqual("remittance", subscriptionBody.GetProperty("payment_collection_method").GetString());
                    var created = $$$"""{"subscription":{"id":901,"reference":"{{{reference}}}","product":{{{ProductBody("sample", "sample-family")}}},"customer":{"id":801},"state":"active","currency":"USD","product_price_in_cents":2900,"next_assessment_at":"2030-01-01T00:00:00Z"}}""";
                    _subscriptions[reference] = created;
                    return CreateResponse(Json(created, HttpStatusCode.Created));
                default:
                    throw new AssertFailedException($"Unexpected write {path}");
            }
        }

        private HttpResponseMessage FindCustomer(string reference) => _customers.TryGetValue(reference, out var id)
            ? Json($$$"""{"customer":{"id":{{{id}}},"reference":"{{{reference}}}"}}""")
            : Json("{}", HttpStatusCode.NotFound);

        private HttpResponseMessage CreateResponse(HttpResponseMessage response)
        {
            if (!dropCreateResponses)
            {
                return response;
            }

            response.Dispose();
            throw new HttpRequestException("The simulated connection dropped after the provider stored the record.");
        }

        private static string ReferenceFrom(HttpRequestMessage request) =>
            Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(request.RequestUri!.Query)["reference"].ToString();

        private static string Product(string handle, string family) => $$"""{"product":{{ProductBody(handle, family)}}}""";
        private static string ProductBody(string handle, string family) =>
            $$$"""{"handle":"{{{handle}}}","name":"Sample","price_in_cents":2900,"interval":1,"interval_unit":"month","product_family":{"handle":"{{{family}}}"}}""";
        private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };
    }
}
