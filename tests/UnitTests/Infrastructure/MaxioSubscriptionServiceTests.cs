using System.Net;
using System.Text.RegularExpressions;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionBilling;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.Infrastructure.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure;

/// <summary>
/// Unit tests for <see cref="MaxioSubscriptionService"/> through the SDK's HttpClient seam —
/// no network. Covers the plan's contract: page loop, claim-before-write duplicate refusal,
/// state guard, unknown-outcome settlement by reference re-read, and caller-safe error mapping.
/// </summary>
public class MaxioSubscriptionServiceTests
{
    private const string User = "demouser@microsoft.com";

    private const string ProductsJson =
        """
        [
          { "product": { "id": 1, "handle": "eshop-pro", "name": "Pro Plan", "description": "Pro", "price_in_cents": 29900, "interval": 1, "interval_unit": "month", "taxable": false } },
          { "product": { "id": 2, "handle": "basic-plan", "name": "Basic Plan", "price_in_cents": 2900, "interval": 1, "interval_unit": "month", "taxable": false } }
        ]
        """;

    private const string CreatedCustomerJson =
        """
        { "customer": { "id": 10, "reference": "demouser@microsoft.com", "email": "demouser@microsoft.com", "first_name": "Demouser", "last_name": "Demouser" } }
        """;

    private const string EmptySubscriptionsJson = "[]";

    private static string SubscriptionJson(int id, string state, string reference, string handle = "eshop-pro") =>
        $$"""
        { "subscription": { "id": {{id}}, "state": "{{state}}", "reference": "{{reference}}", "product_price_in_cents": 29900, "current_period_ends_at": "2027-01-23T00:00:00+00:00", "activated_at": "2026-12-23T00:00:00+00:00", "currency": "USD", "product": { "handle": "{{handle}}", "name": "Pro Plan" } } }
        """;

    // ------------------------------------------------------------------

    [Fact]
    public async Task ListSubscriptionPlans_ReturnsMappedPlans()
    {
        var (service, _, _) = CreateService(_ => MaxioStubHandler.Json(HttpStatusCode.OK, ProductsJson));

        var plans = await service.ListSubscriptionPlansAsync();

        Assert.Equal(2, plans.Count);
        Assert.Equal("eshop-pro", plans[0].Handle);
        Assert.Equal("Pro Plan", plans[0].Name);
        Assert.Equal(29900, plans[0].PriceInCents);
        Assert.Equal("month", plans[0].IntervalUnit);
        Assert.Equal("basic-plan", plans[1].Handle);
    }

    [Fact]
    public async Task Subscribe_CreatesCustomerAndSubscription_AndRecordsClaim()
    {
        var (service, db, stub) = CreateService(DefaultResponder);

        var result = await service.SubscribeAsync(User, "eshop-pro");

        Assert.True(result.Created);
        Assert.Equal(20, result.Subscription.SubscriptionId);
        Assert.Equal("active", result.Subscription.State);
        Assert.Equal(new DateTimeOffset(2027, 1, 23, 0, 0, 0, TimeSpan.Zero), result.Subscription.NextBillingDate);

        // The customer was created with the username as reference and the email fallback.
        var createCustomerBody = stub.BodyOf(HttpMethod.Post, "/customers.json");
        Assert.Contains("\"reference\":\"demouser@microsoft.com\"", createCustomerBody);
        Assert.Contains("\"email\":\"demouser@microsoft.com\"", createCustomerBody);

        // The subscription carried the customer id, the plan handle and the claim reference.
        var createSubscriptionBody = stub.LastBody;
        Assert.Contains("\"customer_id\":10", createSubscriptionBody);
        Assert.Contains("\"product_handle\":\"eshop-pro\"", createSubscriptionBody);

        // The claim row records the created subscription.
        var claim = await db.MaxioSubscriptionClaims.SingleAsync();
        Assert.Equal(20, claim.MaxioSubscriptionId);
        Assert.Equal("eshop-pro", claim.ProductHandle);
        Assert.Equal(User, claim.ExternalUserId);
    }

    [Fact]
    public async Task Subscribe_ExistingCustomerAndLiveSubscription_ReturnsItWithoutAnyCreate()
    {
        var (service, _, stub) = CreateService(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path.Contains("/customers/lookup.json"))
            {
                return MaxioStubHandler.Json(HttpStatusCode.OK, CreatedCustomerJson);
            }

            if (request.Method == HttpMethod.Get && Regex.IsMatch(path, @"/customers/\d+/subscriptions\.json"))
            {
                return MaxioStubHandler.Json(HttpStatusCode.OK,
                    "[" + SubscriptionJson(20, "active", "existing-ref") + "]");
            }

            return MaxioStubHandler.Json(HttpStatusCode.OK, ProductsJson);
        });

        var result = await service.SubscribeAsync(User, "eshop-pro");

        Assert.False(result.Created);
        Assert.Equal(20, result.Subscription.SubscriptionId);
        Assert.Empty(stub.RequestsTo(HttpMethod.Post, "/customers.json"));
        Assert.Empty(stub.RequestsTo(HttpMethod.Post, "/subscriptions.json"));
    }

    [Fact]
    public async Task Subscribe_PlanNotOffered_Throws400_BeforeAnyProviderWrite()
    {
        var (service, _, stub) = CreateService(_ => MaxioStubHandler.Json(HttpStatusCode.OK, "[]"));

        var ex = await Assert.ThrowsAsync<MaxioSubscriptionException>(
            () => service.SubscribeAsync(User, "eshop-pro"));

        Assert.Equal(400, ex.StatusCode);
        Assert.Empty(stub.RequestsTo(HttpMethod.Post, "/customers.json"));
        Assert.Empty(stub.RequestsTo(HttpMethod.Post, "/subscriptions.json"));
    }

    [Fact]
    public async Task Subscribe_ConnectionFailureOnCreate_SettlesByReferenceLookup()
    {
        var (service, db, _) = CreateService(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Post && path.EndsWith("/subscriptions.json"))
            {
                // The connection dies after the provider may have acted.
                throw new HttpRequestException("connection reset");
            }

            if (request.Method == HttpMethod.Get && path.Contains("/subscriptions/lookup.json"))
            {
                // The re-read by the claim reference finds the subscription the provider created.
                return MaxioStubHandler.Json(HttpStatusCode.OK, SubscriptionJson(20, "active", "settled-ref"));
            }

            return DefaultResponder(request);
        });

        var result = await service.SubscribeAsync(User, "eshop-pro");

        Assert.True(result.Created);
        Assert.Equal(20, result.Subscription.SubscriptionId);
        Assert.Equal(20, (await db.MaxioSubscriptionClaims.SingleAsync()).MaxioSubscriptionId);
    }

    [Fact]
    public async Task Subscribe_CustomerConnectionFailure_SettlesByReferenceLookup()
    {
        var lookups = 0;
        var (service, db, _) = CreateService(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Post && path.EndsWith("/customers.json"))
            {
                // The connection dies after the provider may have acted.
                throw new HttpRequestException("connection reset");
            }

            if (request.Method == HttpMethod.Get && path.Contains("/customers/lookup.json"))
            {
                // First lookup (the pre-create state check): no customer yet. Every later
                // lookup (the settlement re-read): the customer the provider created.
                if (++lookups == 1)
                {
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                }

                return MaxioStubHandler.Json(HttpStatusCode.OK, CreatedCustomerJson);
            }

            return DefaultResponder(request);
        });

        var result = await service.SubscribeAsync(User, "eshop-pro");

        Assert.True(result.Created);
        Assert.Equal(20, result.Subscription.SubscriptionId);

        // The customer claim row holds the customer id the re-read found.
        Assert.Equal(10, (await db.MaxioCustomerClaims.SingleAsync()).MaxioCustomerId);
    }

    [Fact]
    public async Task Subscribe_ConcurrentClaimHeld_Throws409()
    {
        var storeName = Guid.NewGuid().ToString();
        var serviceDb = NewContext(storeName);

        // A second caller (a separate context over the same store, like a second request)
        // already holds the claim for this user + plan, with no subscription id yet — the
        // first request is in progress. The provider's primary key refuses the service's insert.
        var otherCaller = NewContext(storeName);
        otherCaller.MaxioSubscriptionClaims.Add(new MaxioSubscriptionClaim
        {
            ExternalUserId = User,
            ProductHandle = "eshop-pro",
            Reference = Guid.NewGuid().ToString(),
            ClaimedUtc = DateTimeOffset.UtcNow
        });
        await otherCaller.SaveChangesAsync();

        var (service, _, _) = CreateService(DefaultResponder, serviceDb);

        var ex = await Assert.ThrowsAsync<MaxioSubscriptionException>(
            () => service.SubscribeAsync(User, "eshop-pro"));

        Assert.Equal(409, ex.StatusCode);
    }

    [Fact]
    public async Task Subscribe_StaleClaimWithDeadSubscription_ReleasesClaimAndEnrolls()
    {
        var storeName = Guid.NewGuid().ToString();
        var serviceDb = NewContext(storeName);

        // A second caller completed a subscription earlier (separate context, same store);
        // its claim row is now stale because the subscription was canceled.
        var firstCaller = NewContext(storeName);
        firstCaller.MaxioSubscriptionClaims.Add(new MaxioSubscriptionClaim
        {
            ExternalUserId = User,
            ProductHandle = "eshop-pro",
            Reference = "stale-ref",
            MaxioSubscriptionId = 99,
            ClaimedUtc = DateTimeOffset.UtcNow
        });
        await firstCaller.SaveChangesAsync();

        var (service, db, stub) = CreateService(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path.Contains("/subscriptions/lookup.json"))
            {
                // The previous subscription behind the stale claim is gone (canceled).
                return MaxioStubHandler.Json(HttpStatusCode.OK, SubscriptionJson(99, "canceled", "stale-ref"));
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/subscriptions.json"))
            {
                return MaxioStubHandler.Json(HttpStatusCode.OK, SubscriptionJson(21, "active", "new-ref"));
            }

            return DefaultResponder(request);
        }, serviceDb);

        var result = await service.SubscribeAsync(User, "eshop-pro");

        Assert.True(result.Created);
        Assert.Equal(21, result.Subscription.SubscriptionId);
        Assert.Single(stub.RequestsTo(HttpMethod.Post, "/subscriptions.json"));
        Assert.Equal(21, (await db.MaxioSubscriptionClaims.SingleAsync()).MaxioSubscriptionId);
    }

    [Fact]
    public async Task ListMySubscriptions_NoCustomer_ReturnsEmptyList()
    {
        var (service, _, _) = CreateService(_ => MaxioStubHandler.Json(HttpStatusCode.NotFound, "{ \"errors\": [\"not found\"] }"));

        var subscriptions = await service.ListMySubscriptionsAsync(User);

        Assert.Empty(subscriptions);
    }

    [Fact]
    public async Task ListMySubscriptions_WithCustomer_ReturnsMappedSubscriptions()
    {
        var (service, _, _) = CreateService(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path.Contains("/customers/lookup.json"))
            {
                return MaxioStubHandler.Json(HttpStatusCode.OK, CreatedCustomerJson);
            }

            if (request.Method == HttpMethod.Get && Regex.IsMatch(path, @"/customers/\d+/subscriptions\.json"))
            {
                return MaxioStubHandler.Json(HttpStatusCode.OK,
                    "[" + SubscriptionJson(20, "active", "ref-20") + "," + SubscriptionJson(21, "canceled", "ref-21", "basic-plan") + "]");
            }

            return MaxioStubHandler.Json(HttpStatusCode.OK, ProductsJson);
        });

        var subscriptions = await service.ListMySubscriptionsAsync(User);

        Assert.Equal(2, subscriptions.Count);
        Assert.Equal(20, subscriptions[0].SubscriptionId);
        Assert.Equal("active", subscriptions[0].State);
        Assert.Equal("eshop-pro", subscriptions[0].ProductHandle);
        Assert.Equal(29900, subscriptions[0].ProductPriceInCents);
        Assert.Equal("canceled", subscriptions[1].State);
    }

    // ------------------------------------------------------------------
    // Harness
    // ------------------------------------------------------------------

    private static CatalogContext NewContext(string databaseName) =>
        new(new DbContextOptionsBuilder<CatalogContext>()
            .UseInMemoryDatabase(databaseName)
            .Options);

    private static (MaxioSubscriptionService Service, CatalogContext Db, MaxioStubHandler Stub) CreateService(
        Func<HttpRequestMessage, HttpResponseMessage> responder,
        CatalogContext? db = null)
    {
        var stub = new MaxioStubHandler(responder);
        var client = new MaxioAdvancedBillingClient(
            new HttpClient(stub),
            new MaxioAdvancedBillingClientOptions
            {
                // Every operation under test requires the credential, even against a stub —
                // an unset one throws AuthSchemeException before the stub sees a request.
                BasicAuth = new BasicAuthCredentials { Username = "test-api-key", Password = "x" },
                Timeout = TimeSpan.FromSeconds(5)
            });

        db ??= NewContext(Guid.NewGuid().ToString());

        // A real UserManager over a stubbed store: FindByNameAsync resolves to null, which the
        // service falls back from (username carries the email in these tests).
        var userManager = new UserManager<ApplicationUser>(
            Substitute.For<IUserStore<ApplicationUser>>(),
            Options.Create(new IdentityOptions()),
            new PasswordHasher<ApplicationUser>(),
            Array.Empty<IUserValidator<ApplicationUser>>(),
            Array.Empty<IPasswordValidator<ApplicationUser>>(),
            new UpperInvariantLookupNormalizer(),
            new IdentityErrorDescriber(),
            new ServiceCollection().BuildServiceProvider(),
            NullLogger<UserManager<ApplicationUser>>.Instance);

        var service = new MaxioSubscriptionService(
            client,
            db,
            userManager,
            Substitute.For<IAppLogger<MaxioSubscriptionService>>(),
            Options.Create(new MaxioSettings
            {
                ApiKey = "test-api-key",
                Subdomain = "test-site",
                ProductFamilyHandle = "test-family"
            }));

        return (service, db, stub);
    }

    /// <summary>
    /// The full happy-path Maxio exchange: two plans, no customer yet, create it, no existing
    /// subscriptions, create the subscription.
    /// </summary>
    private static HttpResponseMessage DefaultResponder(HttpRequestMessage request)
    {
        var path = request.RequestUri!.AbsolutePath;

        if (request.Method == HttpMethod.Post && path.EndsWith("/customers.json"))
        {
            return MaxioStubHandler.Json(HttpStatusCode.OK, CreatedCustomerJson);
        }

        if (request.Method == HttpMethod.Post && path.EndsWith("/subscriptions.json"))
        {
            return MaxioStubHandler.Json(HttpStatusCode.OK, SubscriptionJson(20, "active", "created-ref"));
        }

        if (request.Method == HttpMethod.Get && Regex.IsMatch(path, @"/customers/\d+/subscriptions\.json"))
        {
            return MaxioStubHandler.Json(HttpStatusCode.OK, EmptySubscriptionsJson);
        }

        if (request.Method == HttpMethod.Get && path.Contains("/products.json"))
        {
            return MaxioStubHandler.Json(HttpStatusCode.OK, ProductsJson);
        }

        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }
}