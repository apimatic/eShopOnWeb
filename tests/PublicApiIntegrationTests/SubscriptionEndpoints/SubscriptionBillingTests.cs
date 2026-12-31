using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionBillingTests
{
    [DataTestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ConcurrentEnrollmentClaimsEachWriteBeforeSending(bool holdCustomer)
    {
        using var provider = new BillingHandler { HoldCustomerCreate = holdCustomer, HoldSubscriptionCreate = !holdCustomer };
        using var app = CreateApplication(provider);
        using var client = app.CreateClient(new() { BaseAddress = new Uri("https://localhost") });

        using var anonymous = await Subscribe(client);
        Assert.AreEqual(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        await SignIn(client);

        var plans = await client.GetFromJsonAsync<SubscriptionPlan[]>("/api/subscription-plans");
        Assert.AreEqual("test-plan", plans!.Single().Handle);
        using var invalid = await client.PostAsJsonAsync("/api/subscriptions", new SubscribeRequest("other-plan"));
        Assert.AreEqual(HttpStatusCode.NotFound, invalid.StatusCode);
        Assert.AreEqual(0, provider.CustomerWrites);

        var first = Subscribe(client);
        try
        {
            await provider.HeldWriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            using var second = await Subscribe(client);
            Assert.AreEqual(HttpStatusCode.ServiceUnavailable, second.StatusCode);
            Assert.AreEqual(1, provider.CustomerWrites);
            Assert.AreEqual(holdCustomer ? 0 : 1, provider.SubscriptionWrites);
        }
        finally
        {
            provider.FinishHeldWrite.TrySetResult();
        }

        using var created = await first;
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
        using var replay = await Subscribe(client);
        Assert.AreEqual(HttpStatusCode.OK, replay.StatusCode);
        var detail = await replay.Content.ReadFromJsonAsync<SubscriptionDetails>();
        Assert.AreEqual(57, detail!.Id);
        Assert.AreEqual(1, provider.CustomerWrites);
        Assert.AreEqual(1, provider.SubscriptionWrites);

        await SignIn(client, "admin@microsoft.com");
        var otherAccount = await client.GetFromJsonAsync<SubscriptionDetails[]>("/api/my-subscriptions");
        Assert.AreEqual(0, otherAccount!.Length);
    }

    [TestMethod]
    public async Task RecoversBothCommittedWritesAfterConnectionLoss()
    {
        using var provider = new BillingHandler { DropCustomerResponse = true, DropSubscriptionResponse = true };
        using var app = CreateApplication(provider);
        using var client = app.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        await SignIn(client);

        using var response = await Subscribe(client);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var detail = await response.Content.ReadFromJsonAsync<SubscriptionDetails>();
        Assert.AreEqual(57, detail!.Id);
        Assert.AreEqual(2900L, detail.PriceInCents);
        Assert.AreEqual("active", detail.State);
        Assert.IsNotNull(detail.NextBillingDate);
        Assert.AreEqual(1, provider.CustomerWrites);
        Assert.AreEqual(1, provider.SubscriptionWrites);

        var account = await client.GetFromJsonAsync<SubscriptionDetails[]>("/api/my-subscriptions");
        Assert.AreEqual(detail, account!.Single());
    }

    [TestMethod]
    public async Task DoesNotResendAnUnconfirmedSubscriptionWrite()
    {
        using var provider = new BillingHandler { DropSubscriptionResponse = true, CommitSubscription = false };
        using var app = CreateApplication(provider);
        using var client = app.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        await SignIn(client);

        using var first = await Subscribe(client);
        using var second = await Subscribe(client);

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, second.StatusCode);
        Assert.AreEqual(1, provider.SubscriptionWrites);
    }

    private static WebApplicationFactory<Program> CreateApplication(BillingHandler handler) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("Maxio:ApiKey", "stub-key");
            builder.UseSetting("Maxio:Subdomain", "stub-site");
            builder.UseSetting("Maxio:ProductFamilyHandle", "test-family");
            builder.UseSetting("Maxio:BaseUrl", "https://billing.test/gateway");
            builder.UseSetting("Jwt:SigningKey", "billing-tests-only-signing-key-for-local-test-server");
            builder.UseSetting("UseOnlyInMemoryDatabase", "true");
            builder.ConfigureTestServices(services =>
            {
                var databaseName = $"BillingTests-{Guid.NewGuid()}";
                services.RemoveAll<DbContextOptions<AppIdentityDbContext>>();
                services.AddScoped(_ => new DbContextOptionsBuilder<AppIdentityDbContext>()
                    .UseInMemoryDatabase(databaseName).Options);
                services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => handler);
            });
        });

    private static async Task SignIn(HttpClient client, string name = "demouser@microsoft.com")
    {
        client.DefaultRequestHeaders.Authorization = null;
        using var response = await client.PostAsJsonAsync("/api/authenticate", new
        {
            Username = name,
            Password = AuthorizationConstants.DEFAULT_PASSWORD
        });
        response.EnsureSuccessStatusCode();
        var authentication = await response.Content.ReadFromJsonAsync<AuthenticateResponse>();
        Assert.IsTrue(authentication!.Result);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", authentication.Token);
    }

    private static Task<HttpResponseMessage> Subscribe(HttpClient client) =>
        client.PostAsJsonAsync("/api/subscriptions", new SubscribeRequest("test-plan"));

    private sealed class BillingHandler : HttpMessageHandler
    {
        private int _customerWrites;
        private int _subscriptionWrites;
        private volatile string? _customerReference;
        private volatile string? _subscriptionReference;

        public int CustomerWrites => _customerWrites;
        public int SubscriptionWrites => _subscriptionWrites;
        public bool DropCustomerResponse { get; init; }
        public bool DropSubscriptionResponse { get; init; }
        public bool CommitSubscription { get; init; } = true;
        public bool HoldCustomerCreate { get; init; }
        public bool HoldSubscriptionCreate { get; init; }
        public TaskCompletionSource HeldWriteStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource FinishHeldWrite { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.AreEqual("billing.test", request.RequestUri!.Host);
            Assert.AreEqual("Basic", request.Headers.Authorization?.Scheme);
            var path = Uri.UnescapeDataString(request.RequestUri.AbsolutePath);
            var query = QueryHelpers.ParseQuery(request.RequestUri.Query);
            var reference = query.TryGetValue("reference", out var values) ? values.ToString() : null;
            switch (path)
            {
                case "/gateway/product_families/handle:test-family/products.json":
                    return Json("""[{"product":{"handle":"test-plan","name":"Test Plan","price_in_cents":2900,"interval":1,"interval_unit":"month","require_credit_card":false}}]""");
                case "/gateway/customers/lookup.json" when _customerReference is not null && reference == _customerReference:
                    return Json(CustomerJson);
                case "/gateway/subscriptions/lookup.json" when _subscriptionReference is not null && reference == _subscriptionReference:
                    return Json(SubscriptionJson);
                case "/gateway/customers/lookup.json":
                case "/gateway/subscriptions/lookup.json":
                    return Json("{}", HttpStatusCode.NotFound);
                case "/gateway/customers/34/subscriptions.json":
                    return Json(_subscriptionReference is null ? "[]" : $"[{SubscriptionJson}]");
                case "/gateway/customers.json" when request.Method == HttpMethod.Post:
                    Interlocked.Increment(ref _customerWrites);
                    if (HoldCustomerCreate)
                    {
                        HeldWriteStarted.TrySetResult();
                        await FinishHeldWrite.Task.WaitAsync(ct);
                    }

                    using (var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)))
                    {
                        _customerReference = body.RootElement.GetProperty("customer").GetProperty("reference").GetString();
                    }
                    return DropCustomerResponse ? throw new HttpRequestException("Simulated connection loss.") : Json(CustomerJson);
                case "/gateway/subscriptions.json" when request.Method == HttpMethod.Post:
                    Interlocked.Increment(ref _subscriptionWrites);
                    if (HoldSubscriptionCreate)
                    {
                        HeldWriteStarted.TrySetResult();
                        await FinishHeldWrite.Task.WaitAsync(ct);
                    }

                    using (var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)))
                    {
                        var subscription = body.RootElement.GetProperty("subscription");
                        Assert.AreEqual("test-plan", subscription.GetProperty("product_handle").GetString());
                        Assert.AreEqual(34, subscription.GetProperty("customer_id").GetInt32());
                        Assert.AreEqual("remittance", subscription.GetProperty("payment_collection_method").GetString());
                        if (CommitSubscription)
                        {
                            _subscriptionReference = subscription.GetProperty("reference").GetString();
                        }
                    }
                    return DropSubscriptionResponse ? throw new HttpRequestException("Simulated connection loss.") : Json(SubscriptionJson);
                default:
                    throw new InvalidOperationException($"Unexpected billing route {request.Method} {path}");
            }
        }

        private string CustomerJson => $$$"""{"customer":{"id":34,"reference":"{{{_customerReference}}}"}}""";

        private string SubscriptionJson => $$$"""
            {"subscription":{
                "id":57,"reference":"{{{_subscriptionReference}}}","customer":{"id":34},
                "product":{"handle":"test-plan","name":"Test Plan"},
                "product_price_in_cents":2900,"currency":"USD","state":"active",
                "next_assessment_at":"2027-01-31T00:00:00Z"
            }}
            """;

        private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }
}
