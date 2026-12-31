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
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionBillingTest
{
    private const string PlansPath = "/api/subscription-plans";
    private const string SubscribePath = "/api/subscriptions";
    private const string AccountPath = "/api/my-subscriptions";
    private const string PlanHandle = "test-monthly";
    private static readonly WebApplicationFactoryClientOptions Https = new()
    {
        BaseAddress = new Uri("https://localhost"),
        AllowAutoRedirect = false
    };

    [TestMethod]
    public async Task PlansAndAccountRequireBillingJwtAndRejectOtherPlans()
    {
        using var maxio = new StubMaxio();
        using var app = CreateApp(maxio);
        using var client = app.CreateClient(Https);

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync(PlansPath)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync(AccountPath)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await SubscribeAsync(client)).StatusCode);

        client.DefaultRequestHeaders.Authorization = new("Bearer", ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await SubscribeAsync(client)).StatusCode);

        await SignInAsync(client);
        var plans = (await client.GetFromJsonAsync<SubscriptionPlan[]>(PlansPath))!;
        var plan = plans.Single();
        Assert.AreEqual(PlanHandle, plan.Handle);
        Assert.AreEqual(2900L, plan.PriceInCents);
        Assert.AreEqual(0, (await client.GetFromJsonAsync<SubscriptionDetails[]>(AccountPath))!.Length);

        var invalid = await client.PostAsJsonAsync(SubscribePath, new SubscribeRequest("other-family-plan"));
        Assert.AreEqual(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.AreEqual(0, maxio.CustomerCreates);
        Assert.AreEqual(0, maxio.SubscriptionCreates);
    }

    [TestMethod]
    public async Task ConcurrentRequestsSendOneCustomerAndOneSubscription()
    {
        using var maxio = new StubMaxio { PauseWrites = true };
        using var app = CreateApp(maxio);
        using var client = app.CreateClient(Https);
        await SignInAsync(client);

        var first = SubscribeAsync(client);
        try
        {
            await maxio.CustomerWriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.AreEqual(HttpStatusCode.Conflict, (await SubscribeAsync(client)).StatusCode);
            maxio.FinishCustomerWrite.TrySetResult();

            await maxio.SubscriptionWriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.AreEqual(HttpStatusCode.Conflict, (await SubscribeAsync(client)).StatusCode);
            maxio.FinishSubscriptionWrite.TrySetResult();

            var created = await first;
            Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
            var repeated = await SubscribeAsync(client);
            Assert.AreEqual(HttpStatusCode.OK, repeated.StatusCode);
            var details = (await created.Content.ReadFromJsonAsync<SubscriptionDetails>())!;
            Assert.AreEqual(details, await repeated.Content.ReadFromJsonAsync<SubscriptionDetails>());
            Assert.AreEqual(details, (await client.GetFromJsonAsync<SubscriptionDetails[]>(AccountPath))!.Single());
            Assert.AreEqual("active", details.State);
            Assert.AreEqual(2900L, details.PriceInCents);
            Assert.AreEqual("USD", details.Currency);
            Assert.IsNotNull(details.NextBillingDate);
            Assert.AreEqual(1, maxio.CustomerCreates);
            Assert.AreEqual(1, maxio.SubscriptionCreates);

            using var other = app.CreateClient(Https);
            await SignInAsync(other, "admin@microsoft.com");
            Assert.AreEqual(0, (await other.GetFromJsonAsync<SubscriptionDetails[]>(AccountPath))!.Length);
        }
        finally
        {
            maxio.FinishCustomerWrite.TrySetResult();
            maxio.FinishSubscriptionWrite.TrySetResult();
        }
    }

    [TestMethod]
    public async Task LostWriteResponsesAreReconciledByReference()
    {
        using var maxio = new StubMaxio { DropResponses = true };
        using var app = CreateApp(maxio);
        using var client = app.CreateClient(Https);
        await SignInAsync(client);

        var result = await SubscribeAsync(client);

        Assert.AreEqual(HttpStatusCode.OK, result.StatusCode);
        var details = await result.Content.ReadFromJsonAsync<SubscriptionDetails>();
        Assert.AreEqual(PlanHandle, details!.PlanHandle);
        Assert.AreEqual(details, (await client.GetFromJsonAsync<SubscriptionDetails[]>(AccountPath))!.Single());
        Assert.AreEqual(1, maxio.CustomerCreates);
        Assert.AreEqual(1, maxio.SubscriptionCreates);
    }

    [TestMethod]
    public async Task PendingWriteIsNeverResentWhileTheProviderLookupIsEmpty()
    {
        using var maxio = new StubMaxio { DropResponses = true, HideSubscriptionLookup = true };
        using var app = CreateApp(maxio);
        using var client = app.CreateClient(Https);
        await SignInAsync(client);

        Assert.AreEqual(HttpStatusCode.Conflict, (await SubscribeAsync(client)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Conflict, (await SubscribeAsync(client)).StatusCode);
        maxio.HideSubscriptionLookup = false;
        Assert.AreEqual(HttpStatusCode.OK, (await SubscribeAsync(client)).StatusCode);
        Assert.AreEqual(1, maxio.CustomerCreates);
        Assert.AreEqual(1, maxio.SubscriptionCreates);
    }

    private static Task<HttpResponseMessage> SubscribeAsync(HttpClient client) =>
        client.PostAsJsonAsync(SubscribePath, new SubscribeRequest(PlanHandle));

    private static async Task SignInAsync(HttpClient client, string username = "demouser@microsoft.com")
    {
        using var response = await client.PostAsJsonAsync("/api/authenticate",
            new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var login = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.IsTrue(login.GetProperty("result").GetBoolean());
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.GetProperty("token").GetString());
    }

    private static WebApplicationFactory<Program> CreateApp(StubMaxio handler) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder
            .UseEnvironment("Development")
            .ConfigureTestServices(services =>
            {
                var testDatabase = Guid.NewGuid().ToString("N");
                services.RemoveAll<DbContextOptions<CatalogContext>>();
                services.RemoveAll<DbContextOptions<AppIdentityDbContext>>();
                services.AddDbContext<CatalogContext>(options => options.UseInMemoryDatabase("Catalog-" + testDatabase));
                services.AddDbContext<AppIdentityDbContext>(options => options.UseInMemoryDatabase("Identity-" + testDatabase));
                services.RemoveAll<MaxioSettings>();
                services.RemoveAll<MaxioAdvancedBillingClient>();
                services.AddSingleton(new MaxioSettings { Subdomain = "test-site", ProductFamilyHandle = "test-family" });
                services.AddSingleton(_ =>
                {
                    var options = new MaxioAdvancedBillingClientOptions
                    {
                        BasicAuth = new BasicAuthCredentials { Username = "stub-key", Password = "x" },
                        Environment = ServerEnvironment.Us
                    };
                    options.Server.Production.Us.BaseUrl = "https://test.invalid/billing";
                    return new MaxioAdvancedBillingClient(new HttpClient(handler, disposeHandler: false), options);
                });
            }));

    private sealed class StubMaxio : HttpMessageHandler
    {
        private readonly ConcurrentDictionary<string, object> _customers = new();
        private readonly ConcurrentDictionary<string, object> _subscriptions = new();
        private int _customerCreates;
        private int _subscriptionCreates;

        public bool PauseWrites { get; init; }
        public bool DropResponses { get; init; }
        public bool HideSubscriptionLookup { get; set; }
        public int CustomerCreates => _customerCreates;
        public int SubscriptionCreates => _subscriptionCreates;
        public TaskCompletionSource CustomerWriteStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource FinishCustomerWrite { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SubscriptionWriteStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource FinishSubscriptionWrite { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.AreEqual("test.invalid", request.RequestUri!.Host);
            var path = Uri.UnescapeDataString(request.RequestUri.AbsolutePath);
            var reference = Uri.UnescapeDataString(request.RequestUri.Query).Replace("?reference=", "");
            return (request.Method.Method, path) switch
            {
                ("GET", "/billing/product_families/handle:test-family/products.json") =>
                    Json(new[] { new { product = new
                    {
                        handle = PlanHandle, name = "Monthly", price_in_cents = 2900, interval = 1,
                        interval_unit = "month", require_credit_card = false
                    } } }),
                ("GET", "/billing/customers/lookup.json") => Lookup(_customers, reference),
                ("GET", "/billing/subscriptions/lookup.json") when HideSubscriptionLookup => Json(new { }, HttpStatusCode.NotFound),
                ("GET", "/billing/subscriptions/lookup.json") => Lookup(_subscriptions, reference),
                ("GET", "/billing/customers/17/subscriptions.json") => Json(_subscriptions.Values.ToArray()),
                ("POST", "/billing/customers.json") => await CreateCustomerAsync(request.Content!, cancellationToken),
                ("POST", "/billing/subscriptions.json") => await CreateSubscriptionAsync(request.Content!, cancellationToken),
                _ => throw new AssertFailedException($"Unexpected provider request {request.Method} {path}")
            };
        }

        private async Task<HttpResponseMessage> CreateCustomerAsync(HttpContent content, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _customerCreates);
            CustomerWriteStarted.TrySetResult();
            if (PauseWrites)
            {
                await FinishCustomerWrite.Task.WaitAsync(cancellationToken);
            }
            var body = (await content.ReadFromJsonAsync<JsonElement>(cancellationToken: cancellationToken)).GetProperty("customer");
            var reference = body.GetProperty("reference").GetString()!;
            var customer = new { customer = new { id = 17, reference } };
            Assert.IsTrue(_customers.TryAdd(reference, customer));
            return WriteResponse(customer);
        }

        private async Task<HttpResponseMessage> CreateSubscriptionAsync(HttpContent content, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _subscriptionCreates);
            SubscriptionWriteStarted.TrySetResult();
            if (PauseWrites)
            {
                await FinishSubscriptionWrite.Task.WaitAsync(cancellationToken);
            }
            var body = (await content.ReadFromJsonAsync<JsonElement>(cancellationToken: cancellationToken)).GetProperty("subscription");
            var reference = body.GetProperty("reference").GetString()!;
            Assert.AreEqual(PlanHandle, body.GetProperty("product_handle").GetString());
            Assert.AreEqual(17, body.GetProperty("customer_id").GetInt32());
            Assert.AreEqual("remittance", body.GetProperty("payment_collection_method").GetString());
            Assert.IsFalse(body.TryGetProperty("payment_profile_attributes", out _));
            var subscription = new { subscription = new
            {
                id = 31, reference, state = "active", currency = "USD", product_price_in_cents = 2900,
                next_assessment_at = "2030-02-01T00:00:00Z", customer = new { id = 17 },
                product = new { handle = PlanHandle, name = "Monthly" }
            } };
            Assert.IsTrue(_subscriptions.TryAdd(reference, subscription));
            return WriteResponse(subscription);
        }

        private HttpResponseMessage WriteResponse(object record)
        {
            if (DropResponses)
            {
                throw new HttpRequestException("The connection closed after the test provider accepted the write.");
            }

            return Json(record, HttpStatusCode.Created);
        }

        private static HttpResponseMessage Lookup(ConcurrentDictionary<string, object> records, string reference) =>
            records.TryGetValue(reference, out var record) ? Json(record) : Json(new { }, HttpStatusCode.NotFound);

        private static HttpResponseMessage Json(object body, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = JsonContent.Create(body) };
    }
}
