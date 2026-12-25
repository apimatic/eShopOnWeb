using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionBillingTest
{
    [TestMethod]
    public async Task ConcurrentSubmitClaimsBeforeWriteAndAccountUsesProviderState()
    {
        using var provider = new MaxioStub { PauseEnrollment = true };
        using var app = CreateApp(provider);
        using var shopper = await SignInAsync(app, "demouser@microsoft.com");
        using var stranger = await SignInAsync(app, "admin@microsoft.com");
        using var anonymous = app.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        using var unauthorized = await anonymous.GetAsync("/api/subscription-plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, unauthorized.StatusCode);

        var offers = await shopper.GetFromJsonAsync<SubscriptionPlansResponse>("/api/subscription-plans");
        Assert.IsFalse(offers!.IsTruncated);
        Assert.AreEqual(1, offers.Plans.Count);
        Assert.AreEqual(29900L, offers.Plans[0].PriceInCents);
        using var notOffered = await SubscribeAsync(shopper, "not-offered");
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, notOffered.StatusCode);
        Assert.AreEqual(0, provider.CustomerWrites);

        var first = SubscribeAsync(shopper);
        try
        {
            await provider.EnrollmentReached.Task.WaitAsync(TimeSpan.FromSeconds(5));
            using var second = await SubscribeAsync(shopper);
            Assert.AreEqual(HttpStatusCode.Accepted, second.StatusCode);
            Assert.AreEqual(1, provider.SubscriptionWrites);
        }
        finally { provider.ReleaseEnrollment.TrySetResult(); }

        using var created = await first;
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
        using var replay = await SubscribeAsync(shopper);
        Assert.AreEqual(HttpStatusCode.OK, replay.StatusCode);
        var account = await shopper.GetFromJsonAsync<MySubscriptionsResponse>("/api/my-subscriptions");
        Assert.AreEqual(1, account!.Subscriptions.Count);
        Assert.AreEqual(27900L, account.Subscriptions[0].PriceInCents, "Use subscription pricing, not catalog pricing.");
        Assert.AreEqual("active", account.Subscriptions[0].State);
        Assert.AreEqual(DateTimeOffset.Parse("2030-03-01T12:00:00Z"), account.Subscriptions[0].NextBillingDate);
        Assert.AreEqual(0, (await stranger.GetFromJsonAsync<MySubscriptionsResponse>("/api/my-subscriptions"))!.Subscriptions.Count);
        Assert.AreEqual(1, provider.CustomerWrites);
        Assert.AreEqual(1, provider.SubscriptionWrites);
    }

    [TestMethod]
    public async Task LostCustomerAndSubscriptionResponsesReconcileWithoutResending()
    {
        using var provider = new MaxioStub { DropCustomerResponse = true, DropEnrollmentResponse = true };
        using var app = CreateApp(provider);
        using var client = await SignInAsync(app, "demouser@microsoft.com");
        using var result = await SubscribeAsync(client);
        Assert.AreEqual(HttpStatusCode.OK, result.StatusCode, await result.Content.ReadAsStringAsync());
        Assert.AreEqual(42, (await result.Content.ReadFromJsonAsync<SubscribeResponse>())!.Subscription!.Id);
        Assert.AreEqual(1, provider.CustomerWrites);
        Assert.AreEqual(1, provider.SubscriptionWrites);
    }

    [TestMethod]
    public async Task AmbiguousServiceUnavailableAndLookupMissKeepClaimUntilProviderConfirms()
    {
        using var provider = new MaxioStub { EnrollmentUnavailable = true };
        using var app = CreateApp(provider);
        using var client = await SignInAsync(app, "demouser@microsoft.com");
        using var initial = await SubscribeAsync(client);
        Assert.AreEqual(HttpStatusCode.Accepted, initial.StatusCode);
        var account = await client.GetFromJsonAsync<MySubscriptionsResponse>("/api/my-subscriptions");
        CollectionAssert.AreEqual(new[] { "offered" }, (System.Collections.ICollection)account!.PendingPlanHandles);
        using var repeat = await SubscribeAsync(client);
        Assert.AreEqual(HttpStatusCode.Accepted, repeat.StatusCode);
        Assert.AreEqual(1, provider.SubscriptionWrites);
        provider.PublishEnrollment();
        using var resolved = await SubscribeAsync(client);
        Assert.AreEqual(HttpStatusCode.OK, resolved.StatusCode);
        Assert.AreEqual(1, provider.SubscriptionWrites);
    }

    private static Task<HttpResponseMessage> SubscribeAsync(HttpClient client, string plan = "offered") =>
        client.PostAsJsonAsync("/api/subscriptions", new SubscribeRequest(plan));

    private static WebApplicationFactory<Program> CreateApp(MaxioStub stub) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            var name = Guid.NewGuid().ToString();
            services.RemoveAll<DbContextOptions<CatalogContext>>();
            services.AddDbContext<CatalogContext>(options => options.UseInMemoryDatabase(name));
            services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => stub);
        }));

    private static async Task<HttpClient> SignInAsync(WebApplicationFactory<Program> app, string user)
    {
        var client = app.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        using var response = await client.PostAsJsonAsync("/api/authenticate", new { username = user, password = "Pass@word1" });
        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", json.GetProperty("token").GetString());
        return client;
    }

    private sealed class MaxioStub : HttpMessageHandler
    {
        private string? _customerReference;
        private string? _sentEnrollmentReference;
        private volatile string? _visibleEnrollmentReference;
        public int CustomerWrites;
        public int SubscriptionWrites;
        public bool PauseEnrollment { get; init; }
        public bool DropCustomerResponse { get; init; }
        public bool DropEnrollmentResponse { get; init; }
        public bool EnrollmentUnavailable { get; init; }
        public TaskCompletionSource EnrollmentReached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseEnrollment { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void PublishEnrollment() => _visibleEnrollmentReference = _sentEnrollmentReference;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri!;
            Assert.AreEqual("maxio.invalid", url.Host);
            Assert.AreEqual("Basic", request.Headers.Authorization?.Scheme);
            Assert.IsTrue(url.AbsolutePath.StartsWith("/mock/", StringComparison.Ordinal));
            var path = Uri.UnescapeDataString(url.AbsolutePath["/mock/".Length..]);
            if (request.Method == HttpMethod.Post)
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                if (path == "customers.json")
                {
                    Interlocked.Increment(ref CustomerWrites);
                    _customerReference = body.RootElement.GetProperty("customer").GetProperty("reference").GetString();
                    if (DropCustomerResponse)
                        throw new HttpRequestException("test transport dropped after customer write");
                    return Json(Customer());
                }
                Assert.AreEqual("subscriptions.json", path);
                Interlocked.Increment(ref SubscriptionWrites);
                var enrollment = body.RootElement.GetProperty("subscription");
                Assert.AreEqual("offered", enrollment.GetProperty("product_handle").GetString());
                Assert.AreEqual(7, enrollment.GetProperty("customer_id").GetInt32());
                Assert.AreEqual("remittance", enrollment.GetProperty("payment_collection_method").GetString());
                Assert.IsFalse(enrollment.TryGetProperty("payment_profile_attributes", out _));
                _sentEnrollmentReference = enrollment.GetProperty("reference").GetString();
                EnrollmentReached.TrySetResult();
                if (PauseEnrollment)
                    await ReleaseEnrollment.Task.WaitAsync(ct);
                if (EnrollmentUnavailable)
                    return Json("{}", HttpStatusCode.ServiceUnavailable);
                PublishEnrollment();
                if (DropEnrollmentResponse)
                    throw new HttpRequestException("test transport dropped after subscription write");
                return Json(Enrollment());
            }

            return path switch
            {
                "site.json" => Json("""{"site":{"subdomain":"sdk-test","test":true,"currency":"USD","relationship_invoicing_enabled":true}}"""),
                "product_families/handle:test-family/products.json" => Json("""[{"product":{"handle":"offered","name":"Offered","price_in_cents":29900,"interval":1,"interval_unit":"month","require_credit_card":false}}]"""),
                "customers/lookup.json" => Matches(url, _customerReference) ? Json(Customer()) : Missing(),
                "subscriptions/lookup.json" => Matches(url, _visibleEnrollmentReference) ? Json(Enrollment()) : Missing(),
                "customers/7/subscriptions.json" => Json(_visibleEnrollmentReference is null ? "[]" : $"[{Enrollment()}]"),
                _ => throw new AssertFailedException($"Unexpected SDK route {path}")
            };
        }

        private string Customer() => $$$"""{"customer":{"id":7,"reference":"{{{_customerReference}}}"}}""";
        private string Enrollment() => $$$"""
            {"subscription":{"id":42,"reference":"{{{_visibleEnrollmentReference}}}","customer":{"id":7},
            "product":{"handle":"offered","name":"Offered","interval":1,"interval_unit":"month"},
            "product_price_in_cents":27900,"currency":"USD","state":"active","current_period_ends_at":"2030-03-01T12:00:00Z"}}
            """;
        private static bool Matches(Uri url, string? reference) => reference is not null &&
            Uri.UnescapeDataString(url.Query) == $"?reference={reference}";
        private static HttpResponseMessage Missing() => Json("{}", HttpStatusCode.NotFound);
        private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) => new(status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
    }
}
