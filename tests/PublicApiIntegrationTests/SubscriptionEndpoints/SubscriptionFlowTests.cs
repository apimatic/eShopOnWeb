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
using MaxioAdvancedBilling;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionFlowTests
{
    [TestMethod]
    public async Task DuplicateRequestsCreateOneCustomerAndOneSubscription()
    {
        var maxio = new MaxioStub { HoldCreates = true };
        using var app = CreateApp(maxio);
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        using var anonymous = await client.GetAsync("api/subscription-plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, anonymous.StatusCode);

        await SignInAsync(client, "demouser@microsoft.com");
        var plans = await client.GetFromJsonAsync<SubscriptionPlanDto[]>("api/subscription-plans");
        var plan = plans!.Single();
        Assert.AreEqual("sample-plan", plan.Handle);
        Assert.AreEqual(1234L, plan.PriceInCents);

        using var invalid = await client.PostAsJsonAsync("api/subscriptions", new SubscribeRequest("another-plan"));
        Assert.AreEqual(HttpStatusCode.NotFound, invalid.StatusCode);
        Assert.AreEqual(0, maxio.CustomerCreates);

        Task<HttpResponseMessage> enrollment = client.PostAsJsonAsync("api/subscriptions", new SubscribeRequest("sample-plan"));
        try
        {
            await maxio.CustomerStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            using var duplicateCustomer = await client.PostAsJsonAsync("api/subscriptions", new SubscribeRequest("sample-plan"));
            Assert.AreEqual(HttpStatusCode.Conflict, duplicateCustomer.StatusCode);
            maxio.FinishCustomer.TrySetResult();

            await maxio.SubscriptionStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            using var duplicateSubscription = await client.PostAsJsonAsync("api/subscriptions", new SubscribeRequest("sample-plan"));
            Assert.AreEqual(HttpStatusCode.Conflict, duplicateSubscription.StatusCode);
        }
        finally
        {
            maxio.FinishCustomer.TrySetResult();
            maxio.FinishSubscription.TrySetResult();
        }

        using var created = await enrollment;
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
        var subscription = await created.Content.ReadFromJsonAsync<SubscriptionDto>();
        Assert.AreEqual("active", subscription!.State);
        Assert.IsNotNull(subscription.NextBillingAt);

        using var replay = await client.PostAsJsonAsync("api/subscriptions", new SubscribeRequest("sample-plan"));
        Assert.AreEqual(HttpStatusCode.OK, replay.StatusCode);
        Assert.AreEqual(subscription.Id, (await replay.Content.ReadFromJsonAsync<SubscriptionDto>())!.Id);
        Assert.AreEqual(1, maxio.CustomerCreates);
        Assert.AreEqual(1, maxio.SubscriptionCreates);
        var mine = await client.GetFromJsonAsync<SubscriptionDto[]>("api/my-subscriptions");
        Assert.AreEqual(subscription, mine!.Single());

        using var otherUser = app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        await SignInAsync(otherUser, "admin@microsoft.com");
        var others = await otherUser.GetFromJsonAsync<SubscriptionDto[]>("api/my-subscriptions");
        Assert.AreEqual(0, others!.Length);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AmbiguousWriteWaitsForReconciliationWithoutResending(bool loseConnection)
    {
        var maxio = new MaxioStub
        {
            LoseCustomerResponse = true,
            LoseSubscriptionResponse = true,
            LoseSubscriptionConnection = loseConnection
        };
        using var app = CreateApp(maxio);
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        await SignInAsync(client, "demouser@microsoft.com");

        using var pending = await client.PostAsJsonAsync("api/subscriptions", new SubscribeRequest("sample-plan"));
        Assert.AreEqual(HttpStatusCode.Conflict, pending.StatusCode);
        Assert.AreEqual(1, maxio.CustomerCreates);
        using var duplicate = await client.PostAsJsonAsync("api/subscriptions", new SubscribeRequest("sample-plan"));
        Assert.AreEqual(HttpStatusCode.Conflict, duplicate.StatusCode);
        Assert.AreEqual(1, maxio.SubscriptionCreates);

        maxio.HideSubscription = false;
        using var settled = await client.PostAsJsonAsync("api/subscriptions", new SubscribeRequest("sample-plan"));
        Assert.AreEqual(HttpStatusCode.OK, settled.StatusCode);
        Assert.AreEqual(1, maxio.SubscriptionCreates);
    }

    private static WebApplicationFactory<Program> CreateApp(MaxioStub maxio)
    {
        var database = $"SubscriptionFlow-{Guid.NewGuid():N}";
        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder
            .UseEnvironment("Testing")
            .UseSetting("UseOnlyInMemoryDatabase", "true")
            .UseSetting("Maxio:ApiKey", "test-only-placeholder")
            .UseSetting("Maxio:Subdomain", "unused")
            .UseSetting("Maxio:BaseUrl", "https://billing.example.invalid/gateway")
            .UseSetting("Maxio:ProductFamilyHandle", "sample-family")
            .UseSetting("Authentication:SigningKey", "integration-test-only-billing-signing-key")
            .ConfigureServices(services =>
            {
                services.AddScoped(_ => new DbContextOptionsBuilder<AppIdentityDbContext>()
                    .UseInMemoryDatabase(database).Options);
                services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => maxio);
            }));
    }

    private static async Task SignInAsync(HttpClient client, string username)
    {
        using var response = await client.PostAsJsonAsync("api/authenticate",
            new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        response.EnsureSuccessStatusCode();
        var auth = await response.Content.ReadFromJsonAsync<AuthenticateResponse>();
        Assert.IsTrue(auth!.Result);
        Assert.IsFalse(string.IsNullOrEmpty(auth.Token));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.Token);
    }

    private sealed class MaxioStub : HttpMessageHandler
    {
        private string? _customerReference;
        private string? _subscriptionReference;
        private int _customerCreates;
        private int _subscriptionCreates;

        public bool HoldCreates { get; init; }
        public bool LoseCustomerResponse { get; init; }
        public bool LoseSubscriptionResponse { get; init; }
        public bool LoseSubscriptionConnection { get; init; }
        public volatile bool HideSubscription;
        public int CustomerCreates => Volatile.Read(ref _customerCreates);
        public int SubscriptionCreates => Volatile.Read(ref _subscriptionCreates);
        public TaskCompletionSource CustomerStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource FinishCustomer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SubscriptionStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource FinishSubscription { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            Assert.AreEqual("billing.example.invalid", uri.Host);
            Assert.AreEqual("Basic", request.Headers.Authorization!.Scheme);
            return uri.AbsolutePath switch
            {
                "/gateway/site.json" => Json(request, """{"site":{"currency":"USD","test":true}}"""),
                "/gateway/product_families.json" => Json(request, """[{"product_family":{"id":111,"handle":"sample-family"}}]"""),
                "/gateway/product_families/111/products.json" => Json(request, """[{"product":{"handle":"sample-plan","name":"Sample","price_in_cents":1234,"interval":1,"interval_unit":"month"}}]"""),
                "/gateway/customers/lookup.json" => LookupCustomer(request),
                "/gateway/customers.json" => await CreateCustomerAsync(request, cancellationToken),
                "/gateway/subscriptions/lookup.json" => LookupSubscription(request),
                "/gateway/subscriptions.json" => await CreateSubscriptionAsync(request, cancellationToken),
                "/gateway/customers/222/subscriptions.json" => Json(request, _subscriptionReference is null ? "[]" : $"[{SubscriptionJson()}]"),
                _ => throw new InvalidOperationException($"Unexpected provider route {uri.AbsolutePath}.")
            };
        }

        private HttpResponseMessage LookupCustomer(HttpRequestMessage request) =>
            MatchesReference(request, _customerReference)
                ? Json(request, CustomerJson())
                : Json(request, "{}", HttpStatusCode.NotFound);

        private HttpResponseMessage LookupSubscription(HttpRequestMessage request) =>
            !HideSubscription && MatchesReference(request, _subscriptionReference)
                ? Json(request, SubscriptionJson())
                : Json(request, "{}", HttpStatusCode.NotFound);

        private async Task<HttpResponseMessage> CreateCustomerAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _customerCreates);
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var customer = json.RootElement.GetProperty("customer");
            Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
            CustomerStarted.TrySetResult();
            if (HoldCreates)
            {
                await FinishCustomer.Task.WaitAsync(cancellationToken);
            }

            _customerReference = customer.GetProperty("reference").GetString();
            if (LoseCustomerResponse)
            {
                throw new HttpRequestException("The provider committed the customer before the connection closed.");
            }

            return Json(request, CustomerJson(), HttpStatusCode.Created);
        }

        private async Task<HttpResponseMessage> CreateSubscriptionAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _subscriptionCreates);
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var subscription = json.RootElement.GetProperty("subscription");
            Assert.AreEqual("sample-plan", subscription.GetProperty("product_handle").GetString());
            Assert.AreEqual(222, subscription.GetProperty("customer_id").GetInt32());
            Assert.AreEqual("remittance", subscription.GetProperty("payment_collection_method").GetString());
            Assert.IsFalse(subscription.TryGetProperty("payment_profile_id", out _));
            SubscriptionStarted.TrySetResult();
            if (HoldCreates)
            {
                await FinishSubscription.Task.WaitAsync(cancellationToken);
            }

            HideSubscription = LoseSubscriptionResponse;
            _subscriptionReference = subscription.GetProperty("reference").GetString();
            if (LoseSubscriptionConnection)
            {
                throw new HttpRequestException("The provider committed the subscription before the connection closed.");
            }

            return LoseSubscriptionResponse
                ? Json(request, "{}", HttpStatusCode.ServiceUnavailable)
                : Json(request, SubscriptionJson(), HttpStatusCode.Created);
        }

        private static bool MatchesReference(HttpRequestMessage request, string? reference) =>
            reference is not null && request.RequestUri!.Query == "?reference=" + reference;

        private string CustomerJson() => $$$"""{"customer":{"id":222,"reference":"{{{_customerReference}}}"}}""";

        private string SubscriptionJson() =>
            $$$"""{"subscription":{"id":333,"customer":{"id":222},"reference":"{{{_subscriptionReference}}}","product":{"handle":"sample-plan","name":"Sample"},"product_price_in_cents":1234,"currency":"USD","state":"active","next_assessment_at":"2030-01-01T00:00:00Z"}}""";

        private static HttpResponseMessage Json(HttpRequestMessage request, string json, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status)
            {
                RequestMessage = request,
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
    }
}
