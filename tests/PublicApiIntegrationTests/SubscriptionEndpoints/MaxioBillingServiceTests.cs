using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// Uses the SDK's HttpClient seam: no Maxio traffic leaves the test process.
/// </summary>
[TestClass]
public class MaxioBillingServiceTests
{
    private const string User = "shopper@example.com";
    private const string Plan = "pro-plan";

    private int _subscriptionLookups;

    private const string ProductsJson = """
        [{"product":{"id":1,"handle":"pro-plan","name":"Pro","price_in_cents":29900,
          "interval":1,"interval_unit":"month","require_credit_card":false,"taxable":false,
          "expiration_interval_unit":"never","default_product_price_point_id":111}}]
        """;

    private const string PricePointsJson = """
        {"price_points":[{"id":111,"handle":"pro-default","price_in_cents":29900,
          "interval":1,"interval_unit":"month","type":"default"}]}
        """;

    private const string CustomerJson = """{"customer":{"id":42,"reference":"shopper@example.com"}}""";
    private const string SubscriptionJson = """
        {"subscription":{"id":7,"reference":"eshop-subscription:shopper@example.com:pro-plan",
          "state":"active","product_price_in_cents":29900,"current_period_ends_at":"2027-01-01T00:00:00Z",
          "product":{"handle":"pro-plan","name":"Pro"},"customer":{"id":42}}}
        """;

    [TestMethod]
    public async Task Plans_come_from_configured_family_and_only_offered_handles_resolve()
    {
        var handler = new StubHandler((request, _, __) => ResponseFor(request));
        var (service, plans, _, _) = Build(handler);

        var catalog = await plans.ListAsync(CancellationToken.None);
        Assert.AreEqual(1, catalog.Plans.Count);
        Assert.AreEqual(Plan, catalog.Plans[0].Handle);
        Assert.AreEqual(29900, catalog.Plans[0].PriceInCents);

        var offered = await plans.ResolveAsync(Plan, CancellationToken.None);
        var notOffered = await plans.ResolveAsync("some-other-plan", CancellationToken.None);
        Assert.IsNotNull(offered);
        Assert.IsNull(notOffered);
    }

    [TestMethod]
    public async Task Repeated_subscribe_reuses_the_claim_without_a_second_Maxio_write()
    {
        var handler = new StubHandler((request, _, __) => ResponseFor(request));
        var (service, _, claims, _) = Build(handler);
        await SeedCustomerClaimAsync(claims);

        var first = await service.SubscribeAsync(User, Plan, CancellationToken.None);
        var second = await service.SubscribeAsync(User, Plan, CancellationToken.None);

        Assert.AreEqual(7, first.Id);
        Assert.AreEqual(first.Id, second.Id);
        Assert.AreEqual(1, handler.Requests.Count(r => r.Method == "POST" && r.Path.EndsWith("/subscriptions.json")));
    }

    [TestMethod]
    public async Task Lost_connection_after_create_is_settled_by_re_reading_the_reference()
    {
        var handler = new StubHandler((request, _, count) =>
        {
            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/subscriptions.json"))
            {
                throw new HttpRequestException("connection reset after the request was sent");
            }
            return ResponseFor(request);
        });
        var (service, _, claims, _) = Build(handler);
        await SeedCustomerClaimAsync(claims);

        var result = await service.SubscribeAsync(User, Plan, CancellationToken.None);

        Assert.AreEqual(7, result.Id);
        Assert.AreEqual("active", result.State);
        Assert.AreEqual(1, handler.Requests.Count(r => r.Method == "POST" && r.Path.EndsWith("/subscriptions.json")));
        Assert.AreEqual(2, handler.Requests.Count(r => r.Path.Contains("/subscriptions/lookup.json") &&
            !r.Path.EndsWith("/subscriptions.json")));
    }

    [TestMethod]
    public async Task Customer_creation_connection_loss_is_settled_by_re_reading_the_reference()
    {
        var lookups = 0;
        var handler = new StubHandler((request, _, __) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.Contains("/customers/lookup.json"))
                return ++lookups == 1 ? Json(HttpStatusCode.NotFound, "{}") : Json(HttpStatusCode.OK, CustomerJson);
            if (request.Method == HttpMethod.Post && path.EndsWith("/customers.json"))
                throw new HttpRequestException("connection reset after the request was sent");
            return ResponseFor(request);
        });
        var (_, _, claims, customers) = Build(handler);

        var customerId = await customers.EnsureCustomerAsync(User, CancellationToken.None);

        Assert.AreEqual(42, customerId);
        Assert.AreEqual(1, handler.Requests.Count(r => r.Method == "POST" && r.Path.EndsWith("/customers.json")));
        Assert.AreEqual(2, lookups);
        var claim = await claims.GetAsync(MaxioCustomerService.ClaimKey(User), CancellationToken.None);
        Assert.AreEqual(BillingClaim.StateCompleted, claim!.State);
    }

    [TestMethod]
    public async Task Unknown_plan_is_rejected_before_any_write_reaches_Maxio()
    {
        var handler = new StubHandler((request, _, __) => ResponseFor(request));
        var (service, _, _, _) = Build(handler);

        await Assert.ThrowsExceptionAsync<BillingRequestException>(() =>
            service.SubscribeAsync(User, "not-offered", CancellationToken.None));
        Assert.AreEqual(0, handler.Requests.Count(r => r.Method == "POST"));
    }

    private HttpResponseMessage ResponseFor(HttpRequestMessage request)
    {
        var path = request.RequestUri!.AbsolutePath;
        if (path.Contains("/product_families/")) return Json(HttpStatusCode.OK, ProductsJson);
        if (path.Contains("/price_points.json")) return Json(HttpStatusCode.OK, PricePointsJson);
        if (path.Contains("/customers/lookup.json")) return Json(HttpStatusCode.OK, CustomerJson);
        if (path.Contains("/subscriptions/lookup.json"))
            return ++_subscriptionLookups == 1 ? Json(HttpStatusCode.NotFound, "{}") : Json(HttpStatusCode.OK, SubscriptionJson);
        if (request.Method == HttpMethod.Post && path.EndsWith("/subscriptions.json"))
            return Json(HttpStatusCode.Created, SubscriptionJson);
        if (path.Contains("/subscriptions.json")) return Json(HttpStatusCode.OK, "[" + SubscriptionJson + "]");
        return Json(HttpStatusCode.NotFound, "{}");
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) => new(status)
    {
        Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json")
    };

    private static async Task SeedCustomerClaimAsync(BillingClaimStore claims)
    {
        var claim = new BillingClaim(MaxioCustomerService.ClaimKey(User), "customer", User, User);
        Assert.IsTrue(await claims.TryAcquireAsync(claim, CancellationToken.None));
        claim.CompleteCustomer(42);
        await claims.SaveAsync(claim, CancellationToken.None);
    }

    private static (SubscriptionService Service, MaxioPlanCatalog Plans, BillingClaimStore Claims, MaxioCustomerService Customers) Build(StubHandler handler)
    {
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test-key", Password = "x" },
            Timeout = TimeSpan.FromSeconds(5),
            Retry = RetryOptions.Disabled(),
            Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance, LogRequestBody = false }
        };
        var client = new MaxioAdvancedBillingClient(new HttpClient(handler), options);

        var context = new CatalogContext(new DbContextOptionsBuilder<CatalogContext>()
            .UseInMemoryDatabase("billing-tests-" + Guid.NewGuid())
            .Options);
        var claims = new BillingClaimStore(new EfRepository<BillingClaim>(context));
        var maxioOptions = new MaxioOptions
        {
            ApiKey = "test-key", Subdomain = "test-site", ProductFamilyHandle = "test-family"
        };
        var catalog = new MaxioPlanCatalog(client, Options.Create(maxioOptions), NullLogger<MaxioPlanCatalog>.Instance);
        var userManager = new UserManager<ApplicationUser>(
            new StubUserStore(),
            Options.Create(new IdentityOptions()),
            passwordHasher: null,
            userValidators: null,
            passwordValidators: null,
            keyNormalizer: new UpperInvariantLookupNormalizer(),
            errors: new IdentityErrorDescriber(),
            services: null,
            logger: NullLogger<UserManager<ApplicationUser>>.Instance);
        var customers = new MaxioCustomerService(client, claims, userManager, NullLogger<MaxioCustomerService>.Instance);
        var service = new SubscriptionService(client, catalog, customers, claims, NullLogger<SubscriptionService>.Instance);
        return (service, catalog, claims, customers);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, string?, int, HttpResponseMessage> responder)
        : HttpMessageHandler
    {
        public List<(string Method, string Path)> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            // Buffer the body inside the handler; the SDK disposes request content after each attempt.
            var body = request.Content?.ReadAsStringAsync().GetAwaiter().GetResult();
            Requests.Add((request.Method.Method, request.RequestUri!.AbsolutePath));
            var response = responder(request, body, Requests.Count);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }

    /// <summary>Minimal user store: only FindByNameAsync is exercised by these tests.</summary>
    private sealed class StubUserStore : IUserStore<ApplicationUser>
    {
        public void Dispose() { }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public Task<IdentityResult> CreateAsync(ApplicationUser user, CancellationToken cancellationToken) =>
            Task.FromResult(IdentityResult.Success);

        public Task<IdentityResult> DeleteAsync(ApplicationUser user, CancellationToken cancellationToken) =>
            Task.FromResult(IdentityResult.Success);

        public Task<ApplicationUser?> FindByIdAsync(string userId, CancellationToken cancellationToken) =>
            Task.FromResult<ApplicationUser?>(null);

        public Task<ApplicationUser?> FindByNameAsync(string normalizedUserName, CancellationToken cancellationToken) =>
            Task.FromResult<ApplicationUser?>(new ApplicationUser { UserName = User, Email = User });

        public Task<string?> GetNormalizedUserNameAsync(ApplicationUser user, CancellationToken cancellationToken) =>
            Task.FromResult(user.UserName);

        public Task<string> GetUserIdAsync(ApplicationUser user, CancellationToken cancellationToken) =>
            Task.FromResult(user.Id);

        public Task<string?> GetUserNameAsync(ApplicationUser user, CancellationToken cancellationToken) =>
            Task.FromResult(user.UserName);

        public Task SetNormalizedUserNameAsync(ApplicationUser user, string? normalizedName, CancellationToken cancellationToken)
        {
            user.NormalizedUserName = normalizedName;
            return Task.CompletedTask;
        }

        public Task SetUserNameAsync(ApplicationUser user, string? userName, CancellationToken cancellationToken)
        {
            user.UserName = userName;
            return Task.CompletedTask;
        }

        public Task<IdentityResult> UpdateAsync(ApplicationUser user, CancellationToken cancellationToken) =>
            Task.FromResult(IdentityResult.Success);
    }
}
