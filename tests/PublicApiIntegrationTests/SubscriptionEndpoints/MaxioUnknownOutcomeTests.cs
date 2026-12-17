using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Configuration;
using Microsoft.eShopWeb.PublicApi.Services;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class MaxioUnknownOutcomeTests
{
    [TestMethod]
    public async Task CreateCustomer_TransportFailure_ReconcilesExistingCustomer()
    {
        var lookupCalls = 0;
        var handler = new StubHandler((request, _) =>
        {
            if (request.Method == HttpMethod.Get &&
                request.RequestUri!.AbsolutePath.EndsWith("/customers/lookup.json"))
            {
                lookupCalls++;
                if (lookupCalls == 1)
                {
                    return JsonResponse(HttpStatusCode.NotFound, "{}");
                }

                return JsonResponse(
                    HttpStatusCode.OK,
                    """{"customer":{"id":555,"reference":"eshop:user:user-1"}}""");
            }

            if (request.Method == HttpMethod.Post &&
                request.RequestUri!.AbsolutePath.EndsWith("/customers.json"))
            {
                throw new HttpRequestException("connection reset");
            }

            throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        });

        await using var db = CreateCatalogContext();
        var service = new MaxioCustomerService(
            CreateClient(handler),
            db,
            NullLogger<MaxioCustomerService>.Instance);

        var result = await service.EnsureCustomerAsync(
            new MaxioUserProfile("user-1", "demouser@microsoft.com", "demouser@microsoft.com"),
            CancellationToken.None);

        Assert.AreEqual(555, result.CustomerId);
        var claim = await db.MaxioCustomerClaims.SingleAsync();
        Assert.AreEqual(MaxioClaimStates.Completed, claim.State);
        Assert.AreEqual(555, claim.MaxioCustomerId);
        Assert.AreEqual(1, handler.Requests.Count(r => r.StartsWith("POST /customers.json", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task CreateSubscription_TransportFailure_ReconcilesExistingSubscription_AndIsIdempotent()
    {
        var handler = BuildSubscriptionHandler();
        await using var db = CreateCatalogContext();
        await using var identityContext = CreateIdentityContext();
        var userManager = CreateUserManager(identityContext);
        await SeedUserAsync(userManager);

        var client = CreateClient(handler);
        var customerService = new MaxioCustomerService(
            client,
            db,
            NullLogger<MaxioCustomerService>.Instance);
        var subscriptionService = new MaxioSubscriptionService(
            client,
            db,
            customerService,
            new MaxioUserResolver(userManager),
            Options.Create(new MaxioOptions { ProductFamilyHandle = "test-family" }),
            NullLogger<MaxioSubscriptionService>.Instance);
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.Name, "demouser@microsoft.com")],
            "Test"));

        var first = await subscriptionService.SubscribeAsync(principal, "eshop-pro", CancellationToken.None);

        Assert.IsFalse(first.IsExisting);
        Assert.AreEqual(888, first.Subscription.SubscriptionId);
        Assert.AreEqual("eshop-pro", first.Subscription.PlanHandle);
        Assert.AreEqual("Pro Plan", first.Subscription.PlanName);
        Assert.AreEqual(299m, first.Subscription.Price);
        Assert.AreEqual("active", first.Subscription.State);
        Assert.IsNotNull(first.Subscription.NextBillingDate);

        var claim = await db.MaxioSubscriptionClaims
            .AsNoTracking()
            .SingleAsync(c => c.MaxioSubscriptionId == 888);
        Assert.AreEqual(MaxioClaimStates.Completed, claim.State);

        var subscriptionPostsBeforeSecondCall = handler.Requests.Count(r =>
            r.StartsWith("POST /subscriptions.json", StringComparison.Ordinal));
        var second = await subscriptionService.SubscribeAsync(principal, "eshop-pro", CancellationToken.None);

        Assert.IsTrue(second.IsExisting);
        Assert.AreEqual(888, second.Subscription.SubscriptionId);
        Assert.AreEqual(
            subscriptionPostsBeforeSecondCall,
            handler.Requests.Count(r => r.StartsWith("POST /subscriptions.json", StringComparison.Ordinal)));
    }

    private static StubHandler BuildSubscriptionHandler()
    {
        var customerLookupCalls = 0;
        return new StubHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get &&
                path.Contains("/product_families/", StringComparison.Ordinal) &&
                path.EndsWith("/products.json", StringComparison.Ordinal))
            {
                return JsonResponse(
                    HttpStatusCode.OK,
                    """
                    [
                      {
                        "product": {
                          "id": 1,
                          "handle": "eshop-pro",
                          "name": "Pro Plan",
                          "price_in_cents": 29900,
                          "interval": 1,
                          "interval_unit": "month",
                          "require_credit_card": false
                        }
                      }
                    ]
                    """);
            }

            if (request.Method == HttpMethod.Get &&
                path.EndsWith("/customers/lookup.json", StringComparison.Ordinal))
            {
                customerLookupCalls++;
                if (customerLookupCalls == 1)
                {
                    return JsonResponse(HttpStatusCode.NotFound, "{}");
                }

                return JsonResponse(
                    HttpStatusCode.OK,
                    """{"customer":{"id":777,"reference":"eshop:user:test"}}""");
            }

            if (request.Method == HttpMethod.Post &&
                path.EndsWith("/customers.json", StringComparison.Ordinal))
            {
                return JsonResponse(
                    HttpStatusCode.OK,
                    """{"customer":{"id":777,"reference":"eshop:user:test","email":"demouser@microsoft.com"}}""");
            }

            if (request.Method == HttpMethod.Post &&
                path.EndsWith("/subscriptions.json", StringComparison.Ordinal))
            {
                throw new HttpRequestException("connection reset");
            }

            if (request.Method == HttpMethod.Get &&
                path.EndsWith("/subscriptions/lookup.json", StringComparison.Ordinal))
            {
                return JsonResponse(
                    HttpStatusCode.OK,
                    """
                    {
                      "subscription": {
                        "id": 888,
                        "reference": "eshop:sub:test:eshop-pro",
                        "state": "active",
                        "product_price_in_cents": 29900,
                        "next_assessment_at": "2027-01-17T00:00:00Z",
                        "current_period_ends_at": "2027-01-17T00:00:00Z",
                        "customer": { "id": 777 },
                        "product": { "id": 1, "handle": "eshop-pro", "name": "Pro Plan" }
                      }
                    }
                    """);
            }

            throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        });
    }

    private static CatalogContext CreateCatalogContext()
    {
        var options = new DbContextOptionsBuilder<CatalogContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new CatalogContext(options);
    }

    private static AppIdentityDbContext CreateIdentityContext()
    {
        var options = new DbContextOptionsBuilder<AppIdentityDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new AppIdentityDbContext(options);
    }

    private static UserManager<ApplicationUser> CreateUserManager(AppIdentityDbContext identityContext)
    {
        var store = new UserStore<ApplicationUser>(identityContext);
        return new UserManager<ApplicationUser>(
            store,
            Options.Create(new IdentityOptions()),
            new PasswordHasher<ApplicationUser>(),
            Array.Empty<IUserValidator<ApplicationUser>>(),
            Array.Empty<IPasswordValidator<ApplicationUser>>(),
            new UpperInvariantLookupNormalizer(),
            new IdentityErrorDescriber(),
            null!,
            NullLogger<UserManager<ApplicationUser>>.Instance);
    }

    private static async Task SeedUserAsync(UserManager<ApplicationUser> userManager)
    {
        var user = new ApplicationUser
        {
            Id = "test-user-id",
            UserName = "demouser@microsoft.com",
            NormalizedUserName = "DEMOUSER@MICROSOFT.COM",
            Email = "demouser@microsoft.com",
            NormalizedEmail = "DEMOUSER@MICROSOFT.COM"
        };
        var result = await userManager.CreateAsync(user);
        Assert.IsTrue(result.Succeeded, string.Join("; ", result.Errors.Select(e => e.Description)));
    }

    private static MaxioAdvancedBillingClient CreateClient(StubHandler handler)
    {
        var httpClient = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var options = new MaxioAdvancedBillingClientOptions
        {
            Environment = ServerEnvironment.Us,
            BasicAuth = new BasicAuthCredentials { Username = "test-key", Password = "x" },
            Retry = RetryOptions.Disabled(),
            Timeout = TimeSpan.FromSeconds(5)
        };
        return new MaxioAdvancedBillingClient(httpClient, options);
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode statusCode, string json)
    {
        return new HttpResponseMessage(statusCode)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, string?, HttpResponseMessage> _responder;

        public StubHandler(Func<HttpRequestMessage, string?, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        public List<string> Requests { get; } = new();

        public List<string?> Bodies { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add($"{request.Method} {request.RequestUri!.AbsolutePath}");
            Bodies.Add(body);
            var response = _responder(request, body);
            response.RequestMessage = request;
            return response;
        }
    }
}
