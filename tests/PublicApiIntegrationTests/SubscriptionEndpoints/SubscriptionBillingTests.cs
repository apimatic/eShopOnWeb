using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MaxioClientServices = MaxioAdvancedBilling.ServiceCollectionExtensions;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionBillingTests
{
    [TestMethod]
    public async Task ConcurrentEnrollmentClaimsCustomerAndSubscriptionBeforeEachWrite()
    {
        var customerGate = new WriteGate();
        var subscriptionGate = new WriteGate();
        using var maxio = new BillingStub { CustomerGate = customerGate, SubscriptionGate = subscriptionGate };
        using var factory = CreateFactory(maxio);
        using var shopper = await SignInAsync(factory, "demouser@microsoft.com");
        using var otherShopper = await SignInAsync(factory, "admin@microsoft.com");

        var catalog = await shopper.GetAsync("api/subscription-plans");
        Assert.AreEqual(HttpStatusCode.OK, catalog.StatusCode, await catalog.Content.ReadAsStringAsync());
        var plans = await catalog.Content.ReadFromJsonAsync<SubscriptionPlansResponse>();
        Assert.AreEqual("example-plan", plans!.Plans.Single().Handle);
        Assert.IsFalse(plans.HasMore);
        var invalid = await shopper.PostAsJsonAsync("api/subscriptions", new SubscribeRequest("other-family"));
        Assert.AreEqual(HttpStatusCode.NotFound, invalid.StatusCode);
        Assert.AreEqual(0, maxio.CustomerWrites);

        var first = SubscribeAsync(shopper);
        try
        {
            await customerGate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.AreEqual(HttpStatusCode.Accepted, (await SubscribeAsync(shopper)).StatusCode);
            Assert.AreEqual(1, maxio.CustomerWrites);
            customerGate.Release.TrySetResult();

            await subscriptionGate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.AreEqual(HttpStatusCode.Accepted, (await SubscribeAsync(shopper)).StatusCode);
            Assert.AreEqual(1, maxio.SubscriptionWrites);
        }
        finally
        {
            customerGate.Release.TrySetResult();
            subscriptionGate.Release.TrySetResult();
        }

        var created = await first;
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
        var enrollment = (await created.Content.ReadFromJsonAsync<SubscriptionDetails>())!;
        Assert.AreEqual("active", enrollment.State);
        Assert.AreEqual(2900L, enrollment.PriceInCents);
        Assert.IsNotNull(enrollment.NextBillingDate);
        var replay = await SubscribeAsync(shopper);
        Assert.AreEqual(HttpStatusCode.OK, replay.StatusCode);
        Assert.AreEqual(enrollment, await replay.Content.ReadFromJsonAsync<SubscriptionDetails>());

        var own = await shopper.GetFromJsonAsync<MySubscriptionsResponse>("api/my-subscriptions");
        var other = await otherShopper.GetFromJsonAsync<MySubscriptionsResponse>("api/my-subscriptions");
        Assert.AreEqual(enrollment, own!.Subscriptions.Single());
        Assert.AreEqual(0, other!.Subscriptions.Count);
    }

    [TestMethod]
    public async Task LostWriteResponsesAreReconciledByProviderReference()
    {
        using var maxio = new BillingStub { DropCustomerResponse = true, DropSubscriptionResponse = true };
        using var factory = CreateFactory(maxio);
        using var shopper = await SignInAsync(factory, "demouser@microsoft.com");

        var recovered = await SubscribeAsync(shopper);
        Assert.AreEqual(HttpStatusCode.OK, recovered.StatusCode);
        var subscription = (await recovered.Content.ReadFromJsonAsync<SubscriptionDetails>())!;
        Assert.AreEqual(87, subscription.Id);
        Assert.AreEqual(1, maxio.CustomerWrites);
        Assert.AreEqual(1, maxio.SubscriptionWrites);
    }

    [TestMethod]
    public async Task UnresolvedWriteStaysPendingUntilProviderCanConfirmIt()
    {
        using var maxio = new BillingStub { DropSubscriptionResponse = true, HideSubscription = true };
        using var factory = CreateFactory(maxio);
        using var shopper = await SignInAsync(factory, "demouser@microsoft.com");

        var unknown = await SubscribeAsync(shopper);
        Assert.AreEqual(HttpStatusCode.Accepted, unknown.StatusCode);
        Assert.AreEqual(TimeSpan.FromSeconds(2), unknown.Headers.RetryAfter?.Delta);
        Assert.AreEqual(HttpStatusCode.Accepted, (await SubscribeAsync(shopper)).StatusCode);
        Assert.AreEqual(1, maxio.SubscriptionWrites);

        maxio.HideSubscription = false;
        Assert.AreEqual(HttpStatusCode.OK, (await SubscribeAsync(shopper)).StatusCode);
        Assert.AreEqual(1, maxio.SubscriptionWrites);
    }

    private static Task<HttpResponseMessage> SubscribeAsync(HttpClient shopper) =>
        shopper.PostAsJsonAsync("api/subscriptions", new SubscribeRequest("example-plan"));

    private static async Task<HttpClient> SignInAsync(WebApplicationFactory<Program> factory, string username)
    {
        var shopper = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        var login = await shopper.PostAsJsonAsync("api/authenticate",
            new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        login.EnsureSuccessStatusCode();
        var payload = await login.Content.ReadFromJsonAsync<JsonElement>();
        var token = payload.GetProperty("token").GetString();
        Assert.IsFalse(string.IsNullOrWhiteSpace(token));
        shopper.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return shopper;
    }

    private static WebApplicationFactory<Program> CreateFactory(BillingStub maxio) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["UseOnlyInMemoryDatabase"] = "true",
                    ["Maxio:ApiKey"] = "fixture-api-key",
                    ["Maxio:Subdomain"] = "unused-test-subdomain",
                    ["Maxio:ProductFamilyHandle"] = "example-family",
                    ["Maxio:BaseUrl"] = "https://billing.example.invalid/gateway"
                }));
            builder.ConfigureTestServices(services =>
            {
                var run = Guid.NewGuid().ToString("N");
                services.RemoveAll<DbContextOptions<CatalogContext>>();
                services.RemoveAll<DbContextOptions<AppIdentityDbContext>>();
                services.AddDbContext<CatalogContext>(options => options.UseInMemoryDatabase($"BillingCatalog-{run}"));
                services.AddDbContext<AppIdentityDbContext>(options => options.UseInMemoryDatabase($"BillingIdentity-{run}"));
                services.AddHttpClient(MaxioClientServices.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => maxio);
            });
        });

    private sealed class WriteGate
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal async Task WaitAsync(CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
        }
    }

    private sealed class BillingStub : HttpMessageHandler
    {
        private const string Plan = """
            {"handle":"example-plan","name":"Example plan","price_in_cents":2900,"interval":1,"interval_unit":"month","require_credit_card":false}
            """;
        private readonly ConcurrentDictionary<string, string> _customers = new();
        private readonly ConcurrentDictionary<string, string> _subscriptions = new();
        private int _customerWrites;
        private int _subscriptionWrites;

        internal int CustomerWrites => _customerWrites;
        internal int SubscriptionWrites => _subscriptionWrites;
        internal WriteGate? CustomerGate { get; init; }
        internal WriteGate? SubscriptionGate { get; init; }
        internal bool DropCustomerResponse { get; init; }
        internal bool DropSubscriptionResponse { get; init; }
        internal volatile bool HideSubscription;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            Assert.AreEqual("billing.example.invalid", uri.Host);
            Assert.AreEqual("Basic", request.Headers.Authorization?.Scheme);
            var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
            var reference = query["reference"] ?? string.Empty;

            switch (request.Method.Method, Uri.UnescapeDataString(uri.AbsolutePath))
            {
                case ("GET", "/gateway/product_families/handle:example-family/products.json"):
                    return Reply(request, HttpStatusCode.OK, query["page"] == "1" ? $$"""[{"product":{{Plan}}}]""" : "[]");
                case ("GET", "/gateway/customers/lookup.json"):
                    return _customers.TryGetValue(reference, out var customer)
                        ? Reply(request, HttpStatusCode.OK, customer) : Reply(request, HttpStatusCode.NotFound);
                case ("GET", "/gateway/subscriptions/lookup.json"):
                    return !HideSubscription && _subscriptions.TryGetValue(reference, out var subscription)
                        ? Reply(request, HttpStatusCode.OK, subscription) : Reply(request, HttpStatusCode.NotFound);
                case ("GET", "/gateway/customers/42/subscriptions.json"):
                    return Reply(request, HttpStatusCode.OK, $"[{string.Join(",", _subscriptions.Values)}]");
                case ("POST", "/gateway/customers.json"):
                    Interlocked.Increment(ref _customerWrites);
                    if (CustomerGate is not null)
                    {
                        await CustomerGate.WaitAsync(cancellationToken);
                    }

                    using (var document = await ReadBodyAsync(request, cancellationToken))
                    {
                        reference = document.RootElement.GetProperty("customer").GetProperty("reference").GetString()!;
                        var created = JsonSerializer.Serialize(new { customer = new { id = 42, reference } });
                        Assert.IsTrue(_customers.TryAdd(reference, created));
                        return AfterWrite(request, created, DropCustomerResponse);
                    }
                case ("POST", "/gateway/subscriptions.json"):
                    Interlocked.Increment(ref _subscriptionWrites);
                    if (SubscriptionGate is not null)
                    {
                        await SubscriptionGate.WaitAsync(cancellationToken);
                    }

                    using (var document = await ReadBodyAsync(request, cancellationToken))
                    {
                        var body = document.RootElement.GetProperty("subscription");
                        Assert.AreEqual(42, body.GetProperty("customer_id").GetInt32());
                        Assert.AreEqual("example-plan", body.GetProperty("product_handle").GetString());
                        Assert.AreEqual("remittance", body.GetProperty("payment_collection_method").GetString());
                        reference = body.GetProperty("reference").GetString()!;
                        var created = $$$"""
                            {"subscription":{"id":87,"reference":"{{{reference}}}","state":"active","customer":{"id":42},
                            "currency":"USD","product_price_in_cents":2900,"next_assessment_at":"2026-02-01T00:00:00Z",
                            "product":{{{Plan}}}}}
                            """;
                        Assert.IsTrue(_subscriptions.TryAdd(reference, created));
                        return AfterWrite(request, created, DropSubscriptionResponse);
                    }
                default:
                    Assert.Fail($"Unexpected Maxio request {request.Method} {uri.AbsolutePath}.");
                    return Reply(request, HttpStatusCode.NotFound);
            }
        }

        private static async Task<JsonDocument> ReadBodyAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));

        private static HttpResponseMessage AfterWrite(HttpRequestMessage request, string body, bool dropResponse) =>
            dropResponse ? throw new HttpRequestException("Fixture dropped the response after storing the write.")
                : Reply(request, HttpStatusCode.Created, body);

        private static HttpResponseMessage Reply(HttpRequestMessage request, HttpStatusCode status, string? body = null) =>
            new(status)
            {
                RequestMessage = request,
                Content = body is null ? null : new StringContent(body, Encoding.UTF8, "application/json")
            };
    }
}
