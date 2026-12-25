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
using MaxioAdvancedBilling;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
[DoNotParallelize]
public class SubscriptionIntegrationTests
{
    private const string SigningKey = "test-only-signing-key-at-least-32-bytes-long";
    private const string Plan = "basic";
    private const string Product = "{\"product\":{\"id\":1,\"handle\":\"basic\",\"name\":\"Basic\",\"price_in_cents\":1250,\"interval\":1,\"interval_unit\":\"month\",\"require_credit_card\":false,\"taxable\":false,\"initial_charge_in_cents\":null,\"trial_interval\":null,\"trial_price_in_cents\":null,\"expiration_interval\":null,\"expiration_interval_unit\":null}}";
    private static readonly object Signup = new { productHandle = Plan, firstName = "Test", lastName = "Shopper", acceptRemittance = true, expectedPriceInCents = 1250, expectedInterval = 1, expectedIntervalUnit = "month" };
    private static readonly ProviderStub SharedProvider = new((Func<Request, HttpResponseMessage>)(_ => throw new InvalidOperationException("Unexpected provider request")));
    private static WebApplicationFactory<Program> _factory = null!;

    [ClassInitialize]
    public static void StartHost(TestContext _)
    {
        _factory = CreateFactory(SharedProvider);
        using var client = CreateTestClient(_factory);
    }

    [ClassCleanup]
    public static void StopHost() => _factory.Dispose();

    [TestInitialize]
    public async Task ResetState()
    {
        while (SharedProvider.Requests.TryDequeue(out _)) { }
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        db.Claims.RemoveRange(db.Claims);
        await db.SaveChangesAsync();
    }

    [TestMethod]
    public async Task AllRoutesRequireJwtAndUnknownIdentityCannotCreate()
    {
        var provider = SharedProvider;
        provider.SetResponder((Func<Request, HttpResponseMessage>)(_ => throw new InvalidOperationException("Provider must not be called")));
        var factory = _factory;
        using var client = CreateTestClient(factory);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/api/subscriptions", Signup)).StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "not-a-token");
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/subscription-plans")).StatusCode);
        client.DefaultRequestHeaders.Authorization = null;
        const string deletedUser = "deleted@example.test";
        var original = new ApplicationUser { UserName = deletedUser, Email = deletedUser };
        using (var scope = factory.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            Assert.IsTrue((await users.CreateAsync(original, AuthorizationConstants.DEFAULT_PASSWORD)).Succeeded);
        }
        await SignIn(client, deletedUser);
        using (var scope = factory.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var user = await users.FindByNameAsync(deletedUser);
            Assert.IsNotNull(user);
            Assert.IsTrue((await users.DeleteAsync(user)).Succeeded);
        }
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/api/subscriptions", Signup)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/my-subscriptions")).StatusCode);
        var replacement = new ApplicationUser { UserName = deletedUser, Email = deletedUser };
        Assert.AreNotEqual(original.Id, replacement.Id);
        using (var scope = factory.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            Assert.IsTrue((await users.CreateAsync(replacement, AuthorizationConstants.DEFAULT_PASSWORD)).Succeeded);
        }
        // A token for the deleted identity must not acquire the replacement's account by username.
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/api/subscriptions", Signup)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/my-subscriptions")).StatusCode);
        Assert.AreEqual(0, provider.Requests.Count);
        using (var scope = factory.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var user = await users.FindByIdAsync(replacement.Id);
            Assert.IsNotNull(user);
            Assert.IsTrue((await users.DeleteAsync(user)).Succeeded);
        }
    }

    [TestMethod]
    public async Task PlansAreFilteredAndUnavailablePlanIsRejectedBeforeCustomerOrSubscriptionWrites()
    {
        const string archived = "{\"product\":{\"handle\":\"archived\",\"name\":\"Old\",\"price_in_cents\":100,\"interval\":1,\"interval_unit\":\"month\",\"require_credit_card\":false,\"taxable\":false,\"archived_at\":\"2025-01-01T00:00:00Z\"}}";
        const string noPrice = "{\"product\":{\"handle\":\"no-price\",\"name\":\"Unknown\",\"interval\":1,\"interval_unit\":\"month\",\"require_credit_card\":false,\"taxable\":false}}";
        var provider = SharedProvider;
        provider.SetResponder(_ => Json(HttpStatusCode.OK, $"[{Product},{archived},{noPrice}]"));
        var factory = _factory;
        using var client = await Authenticated(factory);
        var plans = await client.GetAsync("/api/subscription-plans");
        Assert.AreEqual(HttpStatusCode.OK, plans.StatusCode);
        using var body = JsonDocument.Parse(await plans.Content.ReadAsStringAsync());
        var items = body.RootElement.GetProperty("items");
        Assert.AreEqual(1, items.GetArrayLength());
        Assert.AreEqual(Plan, items[0].GetProperty("handle").GetString());
        Assert.AreEqual("remittance", items[0].GetProperty("paymentCollectionMethod").GetString());
        Assert.IsFalse(body.RootElement.GetProperty("isPartial").GetBoolean());
        foreach (var handle in new[] { "archived", "no-price", "not-offered" })
        {
            var response = await client.PostAsJsonAsync("/api/subscriptions", new { productHandle = handle, firstName = "A", lastName = "B", acceptRemittance = true, expectedPriceInCents = 1250, expectedInterval = 1, expectedIntervalUnit = "month" });
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        }
        Assert.IsTrue(provider.Requests.All(r => r.Method == HttpMethod.Get && r.Uri.AbsolutePath.Contains("/product_families/")));
        Assert.IsTrue(provider.Requests.All(r => r.Uri.Query.Contains("per_page=200")));
    }

    [TestMethod]
    public async Task ProductsWithUnsupportedChargesTrialsTaxesOrExpirationAreNotOfferedOrWritten()
    {
        var variants = new[]
        {
            ("setup fee", "\"initial_charge_in_cents\":null", "\"initial_charge_in_cents\":100"),
            ("free trial", "\"trial_interval\":null", "\"trial_interval\":1"),
            ("trial price", "\"trial_price_in_cents\":null", "\"trial_price_in_cents\":100"),
            ("taxable", "\"taxable\":false", "\"taxable\":true"),
            ("unknown tax", "\"taxable\":false", "\"taxable\":null"),
            ("missing tax", ",\"taxable\":false", ""),
            ("expiration interval", "\"expiration_interval\":null", "\"expiration_interval\":1"),
            ("expiry unit", "\"expiration_interval_unit\":null", "\"expiration_interval_unit\":\"month\""),
            ("unknown expiry unit", "\"expiration_interval_unit\":null", "\"expiration_interval_unit\":\"future-unit\""),
            ("unknown billing interval unit", "\"interval_unit\":\"month\"", "\"interval_unit\":\"future-unit\"")
        };
        var provider = SharedProvider;
        var candidate = "";
        provider.SetResponder(request =>
        {
            if (IsProducts(request)) return Json(HttpStatusCode.OK, $"[{Product},{candidate}]");
            throw new InvalidOperationException("Unexpected provider request");
        });
        using var client = await Authenticated(_factory);
        foreach (var (label, original, replacement) in variants)
        {
            Assert.IsTrue(Product.Contains(original), label);
            candidate = Product.Replace("\"handle\":\"basic\"", "\"handle\":\"unsafe\"").Replace(original, replacement);
            var plans = await client.GetAsync("/api/subscription-plans");
            Assert.AreEqual(HttpStatusCode.OK, plans.StatusCode, label);
            using var body = JsonDocument.Parse(await plans.Content.ReadAsStringAsync());
            var items = body.RootElement.GetProperty("items");
            Assert.AreEqual(1, items.GetArrayLength(), label);
            Assert.AreEqual(Plan, items[0].GetProperty("handle").GetString(), label);
            var attempt = await client.PostAsJsonAsync("/api/subscriptions", new
            {
                productHandle = "unsafe", firstName = "Test", lastName = "Shopper", acceptRemittance = true,
                expectedPriceInCents = 1250, expectedInterval = 1, expectedIntervalUnit = "month"
            });
            Assert.AreEqual(HttpStatusCode.BadRequest, attempt.StatusCode, label);
        }
        Assert.IsTrue(provider.Requests.All(IsProducts));
        Assert.IsTrue(provider.Requests.All(r => r.Method == HttpMethod.Get));
    }

    [TestMethod]
    public async Task ExplicitZeroChargesAndNeverExpiringProductsRemainOffered()
    {
        var zeroProduct = Product.Replace("\"initial_charge_in_cents\":null", "\"initial_charge_in_cents\":0")
            .Replace("\"trial_interval\":null", "\"trial_interval\":0")
            .Replace("\"trial_price_in_cents\":null", "\"trial_price_in_cents\":0")
            .Replace("\"expiration_interval\":null", "\"expiration_interval\":0")
            .Replace("\"expiration_interval_unit\":null", "\"expiration_interval_unit\":\"never\"");
        SharedProvider.SetResponder(_ => Json(HttpStatusCode.OK, $"[{zeroProduct}]"));
        using var client = await Authenticated(_factory);
        var response = await client.GetAsync("/api/subscription-plans");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.AreEqual(1, body.RootElement.GetProperty("items").GetArrayLength());
        Assert.AreEqual(Plan, body.RootElement.GetProperty("items")[0].GetProperty("handle").GetString());
    }

    [TestMethod]
    public async Task ChangedPlanTermsAreRejectedBeforeAnyCustomerOrSubscriptionWrite()
    {
        var provider = SharedProvider;
        provider.SetResponder(request =>
        {
            if (IsProducts(request)) return Json(HttpStatusCode.OK, $"[{Product}]");
            throw new InvalidOperationException("Unexpected provider request");
        });
        using var client = await Authenticated(_factory);
        foreach (var terms in new[]
        {
            new { price = 1249, interval = 1, unit = "month" },
            new { price = 1250, interval = 2, unit = "month" },
            new { price = 1250, interval = 1, unit = "day" }
        })
        {
            var response = await client.PostAsJsonAsync("/api/subscriptions", new
            {
                productHandle = Plan, firstName = "Test", lastName = "Shopper", acceptRemittance = true,
                expectedPriceInCents = terms.price, expectedInterval = terms.interval, expectedIntervalUnit = terms.unit
            });
            Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode);
        }
        Assert.AreEqual(3, provider.Requests.Count(IsProducts));
        Assert.IsTrue(provider.Requests.All(r => r.Method == HttpMethod.Get && IsProducts(r)));
    }

    [TestMethod]
    public async Task MissingDisplayedPlanTermsAreRejectedBeforeProviderTraffic()
    {
        var provider = SharedProvider;
        provider.SetResponder((Func<Request, HttpResponseMessage>)(_ => throw new InvalidOperationException("Provider must not be called")));
        using var client = await Authenticated(_factory);
        var missingPrice = new { productHandle = Plan, firstName = "Test", lastName = "Shopper", acceptRemittance = true, expectedInterval = 1, expectedIntervalUnit = "month" };
        var missingInterval = new { productHandle = Plan, firstName = "Test", lastName = "Shopper", acceptRemittance = true, expectedPriceInCents = 1250, expectedIntervalUnit = "month" };
        var missingUnit = new { productHandle = Plan, firstName = "Test", lastName = "Shopper", acceptRemittance = true, expectedPriceInCents = 1250, expectedInterval = 1 };
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/subscriptions", missingPrice)).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/subscriptions", missingInterval)).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/subscriptions", missingUnit)).StatusCode);
        Assert.AreEqual(0, provider.Requests.Count);
    }

    [TestMethod]
    public async Task PlanChangeDuringCustomerLookupIsRejectedBeforeSubscriptionWrite()
    {
        var provider = SharedProvider;
        var catalogReads = 0;
        provider.SetResponder(request =>
        {
            if (IsProducts(request))
            {
                catalogReads++;
                return Json(HttpStatusCode.OK, catalogReads == 1 ? $"[{Product}]" : $"[{Product.Replace("1250", "1500")}]");
            }
            if (IsCustomerLookup(request)) return Customer(Query(request.Uri, "reference"));
            throw new InvalidOperationException("Unexpected provider request");
        });
        using var client = await Authenticated(_factory);
        var response = await client.PostAsJsonAsync("/api/subscriptions", Signup);
        Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode);
        Assert.AreEqual(2, catalogReads);
        Assert.IsTrue(provider.Requests.All(r => r.Method == HttpMethod.Get));
        Assert.AreEqual(0, provider.Requests.Count(IsSubscriptionPost));
    }

    [TestMethod]
    public async Task NewlyUnsafeTermsDuringCustomerLookupPreventSubscriptionWrite()
    {
        var variants = new[]
        {
            ("setup fee", "\"initial_charge_in_cents\":null", "\"initial_charge_in_cents\":100"),
            ("free trial", "\"trial_interval\":null", "\"trial_interval\":1"),
            ("taxable", "\"taxable\":false", "\"taxable\":true"),
            ("expiration", "\"expiration_interval\":null", "\"expiration_interval\":1")
        };
        var provider = SharedProvider;
        var catalogReads = 0;
        var changed = "";
        provider.SetResponder(request =>
        {
            if (IsProducts(request)) return Json(HttpStatusCode.OK, ++catalogReads == 1 ? $"[{Product}]" : $"[{changed}]");
            if (IsCustomerLookup(request)) return Customer(Query(request.Uri, "reference"));
            throw new InvalidOperationException("Unexpected provider request");
        });
        using var client = await Authenticated(_factory);
        foreach (var (label, original, replacement) in variants)
        {
            Assert.IsTrue(Product.Contains(original), label);
            changed = Product.Replace(original, replacement);
            catalogReads = 0;
            var response = await client.PostAsJsonAsync("/api/subscriptions", Signup);
            Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode, label);
            Assert.AreEqual(2, catalogReads, label);
        }
        Assert.IsTrue(provider.Requests.All(r => r.Method == HttpMethod.Get));
        Assert.AreEqual(0, provider.Requests.Count(IsSubscriptionPost));
    }

    [TestMethod]
    public async Task SignupRequiresExplicitRemittanceConsentBeforeProviderTraffic()
    {
        var provider = SharedProvider;
        provider.SetResponder((Func<Request, HttpResponseMessage>)(_ => throw new InvalidOperationException("Provider must not be called")));
        using var client = await Authenticated(_factory);
        var missing = await client.PostAsJsonAsync("/api/subscriptions", new { productHandle = Plan, firstName = "Test", lastName = "Shopper", expectedPriceInCents = 1250, expectedInterval = 1, expectedIntervalUnit = "month" });
        var declined = await client.PostAsJsonAsync("/api/subscriptions", new { productHandle = Plan, firstName = "Test", lastName = "Shopper", acceptRemittance = false, expectedPriceInCents = 1250, expectedInterval = 1, expectedIntervalUnit = "month" });
        Assert.AreEqual(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, declined.StatusCode);
        Assert.AreEqual(0, provider.Requests.Count);
    }

    [TestMethod]
    public async Task IncompleteCatalogFailsClosedBeforeAnyWrite()
    {
        var fullPage = "[" + string.Join(",", Enumerable.Repeat(Product, 200)) + "]";
        var provider = SharedProvider;
        provider.SetResponder(_ => Json(HttpStatusCode.OK, fullPage));
        var factory = _factory;
        using var client = await Authenticated(factory);
        var response = await client.PostAsJsonAsync("/api/subscriptions", Signup);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.AreEqual(10, provider.Requests.Count);
        Assert.IsTrue(provider.Requests.All(r => r.Method == HttpMethod.Get && r.Uri.AbsolutePath.Contains("/product_families/")));
    }

    [TestMethod]
    public async Task PartialPlansExposeAContinuationThatResumesAtTheNextPage()
    {
        var fullPage = "[" + string.Join(",", Enumerable.Repeat(Product, 200)) + "]";
        var provider = SharedProvider;
        provider.SetResponder(request => Json(HttpStatusCode.OK, Query(request.Uri, "page") == "11" ? $"[{Product}]" : fullPage));
        using var client = await Authenticated(_factory);
        var first = await client.GetAsync("/api/subscription-plans");
        Assert.AreEqual(HttpStatusCode.OK, first.StatusCode);
        using var firstBody = JsonDocument.Parse(await first.Content.ReadAsStringAsync());
        Assert.IsTrue(firstBody.RootElement.GetProperty("isPartial").GetBoolean());
        Assert.AreEqual(11, firstBody.RootElement.GetProperty("nextPage").GetInt32());
        var next = await client.GetAsync("/api/subscription-plans?page=11");
        Assert.AreEqual(HttpStatusCode.OK, next.StatusCode);
        using var nextBody = JsonDocument.Parse(await next.Content.ReadAsStringAsync());
        Assert.IsFalse(nextBody.RootElement.GetProperty("isPartial").GetBoolean());
        Assert.AreEqual(1, nextBody.RootElement.GetProperty("items").GetArrayLength());
        Assert.AreEqual("11", Query(provider.Requests.Last().Uri, "page"));
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.GetAsync("/api/subscription-plans?page=0")).StatusCode);
    }

    [TestMethod]
    public async Task ConcurrentDoubleClickSendsExactlyOneSubscriptionCreate()
    {
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = SharedProvider;
        provider.SetResponder(async request =>
        {
            if (IsProducts(request)) return Json(HttpStatusCode.OK, $"[{Product}]");
            if (IsCustomerLookup(request)) return Customer(Query(request.Uri, "reference"));
            if (IsSubscriptionLookup(request)) return Json(HttpStatusCode.NotFound, "");
            if (IsSubscriptionPost(request))
            {
                entered.TrySetResult(true);
                await release.Task.WaitAsync(TimeSpan.FromSeconds(10));
                return SubscriptionFromPost(request);
            }
            throw new InvalidOperationException("Unexpected provider request");
        });
        var factory = _factory;
        using var client = await Authenticated(factory);
        var first = client.PostAsJsonAsync("/api/subscriptions", Signup);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var second = await client.PostAsJsonAsync("/api/subscriptions", Signup);
            Assert.AreEqual(HttpStatusCode.Accepted, second.StatusCode);
            using var pending = JsonDocument.Parse(await second.Content.ReadAsStringAsync());
            Assert.AreEqual("subscription", pending.RootElement.GetProperty("stage").GetString());
            Assert.AreEqual(1, provider.Requests.Count(IsSubscriptionPost));
        }
        finally { release.TrySetResult(true); }
        Assert.AreEqual(HttpStatusCode.Created, (await first).StatusCode);
        Assert.AreEqual(1, provider.Requests.Count(IsSubscriptionPost));
        var post = provider.Requests.Single(IsSubscriptionPost);
        using var json = JsonDocument.Parse(post.Body!);
        var subscription = json.RootElement.GetProperty("subscription");
        Assert.AreEqual(Plan, subscription.GetProperty("product_handle").GetString());
        Assert.AreEqual(41, subscription.GetProperty("customer_id").GetInt32());
        Assert.AreEqual("remittance", subscription.GetProperty("payment_collection_method").GetString());
        Assert.IsFalse(string.IsNullOrEmpty(subscription.GetProperty("reference").GetString()));
    }

    [TestMethod]
    public async Task ConcurrentFirstSignupSendsExactlyOneCustomerCreate()
    {
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var customerExists = false;
        var provider = SharedProvider;
        provider.SetResponder(async request =>
        {
            if (IsProducts(request)) return Json(HttpStatusCode.OK, $"[{Product}]");
            if (IsCustomerLookup(request)) return customerExists ? Customer(Query(request.Uri, "reference")) : Json(HttpStatusCode.NotFound, "{}");
            if (request.Method == HttpMethod.Post && request.Uri.AbsolutePath == "/customers.json")
            {
                entered.TrySetResult(true);
                await release.Task.WaitAsync(TimeSpan.FromSeconds(10));
                using var body = JsonDocument.Parse(request.Body!);
                var reference = body.RootElement.GetProperty("customer").GetProperty("reference").GetString()!;
                customerExists = true;
                return Customer(reference);
            }
            if (IsSubscriptionPost(request)) return SubscriptionFromPost(request);
            throw new InvalidOperationException("Unexpected provider request");
        });
        using var client = await Authenticated(_factory);
        var first = client.PostAsJsonAsync("/api/subscriptions", Signup);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var second = await client.PostAsJsonAsync("/api/subscriptions", Signup);
            Assert.AreEqual(HttpStatusCode.Accepted, second.StatusCode);
            using var pending = JsonDocument.Parse(await second.Content.ReadAsStringAsync());
            Assert.AreEqual("customer", pending.RootElement.GetProperty("stage").GetString());
            StringAssert.Contains(pending.RootElement.GetProperty("message").GetString()!, "retry this signup");
            Assert.AreEqual(1, provider.Requests.Count(r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath == "/customers.json"));
            Assert.AreEqual(0, provider.Requests.Count(IsSubscriptionPost));
        }
        finally { release.TrySetResult(true); }
        Assert.AreEqual(HttpStatusCode.Created, (await first).StatusCode);
        Assert.AreEqual(1, provider.Requests.Count(r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath == "/customers.json"));
        Assert.AreEqual(1, provider.Requests.Count(IsSubscriptionPost));
    }

    [TestMethod]
    public async Task MySubscriptionsUsesResolvedCustomerAndRejectsOtherCustomersResults()
    {
        var wrongCustomer = false;
        var provider = SharedProvider;
        provider.SetResponder(request =>
        {
            if (IsCustomerLookup(request)) return Customer(Query(request.Uri, "reference"));
            if (request.Method == HttpMethod.Get && request.Uri.AbsolutePath == "/subscriptions.json")
            {
                Assert.AreEqual("41", Query(request.Uri, "customer_id"));
                return Json(HttpStatusCode.OK, JsonSerializer.Serialize(new[]
                {
                    new { subscription = new { id = 88, reference = "sub-reference", customer = new { id = wrongCustomer ? 42 : 41 }, product = new { handle = Plan, name = "Basic" }, state = "active", payment_collection_method = "remittance", product_price_in_cents = 1250, currency = "USD", current_period_ends_at = "2026-01-01T00:00:00Z" } }
                }));
            }
            throw new InvalidOperationException("Unexpected provider request");
        });
        using var client = await Authenticated(_factory);
        var response = await client.GetAsync("/api/my-subscriptions");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var item = body.RootElement.GetProperty("items")[0];
        Assert.AreEqual(1250, item.GetProperty("priceInCents").GetInt32());
        Assert.AreEqual("USD", item.GetProperty("currency").GetString());
        Assert.AreEqual("active", item.GetProperty("state").GetString());
        Assert.AreEqual("remittance", item.GetProperty("paymentCollectionMethod").GetString());
        Assert.IsFalse(body.RootElement.GetProperty("isPartial").GetBoolean());
        wrongCustomer = true;
        Assert.AreEqual(HttpStatusCode.BadGateway, (await client.GetAsync("/api/my-subscriptions")).StatusCode);
        Assert.AreEqual(0, provider.Requests.Count(IsSubscriptionPost));
    }

    [TestMethod]
    public async Task LostSubscriptionCreateResponseIsReconciledByReferenceWithoutResending()
    {
        string? reference = null;
        var provider = SharedProvider;
        provider.SetResponder(request =>
        {
            if (IsProducts(request)) return Json(HttpStatusCode.OK, $"[{Product}]");
            if (IsCustomerLookup(request)) return Customer(Query(request.Uri, "reference"));
            if (IsSubscriptionPost(request))
            {
                using var body = JsonDocument.Parse(request.Body!);
                reference = body.RootElement.GetProperty("subscription").GetProperty("reference").GetString();
                throw new HttpRequestException("connection lost after send");
            }
            if (IsSubscriptionLookup(request))
            {
                Assert.AreEqual(reference, Query(request.Uri, "reference"));
                return Subscription(reference!);
            }
            throw new InvalidOperationException("Unexpected provider request");
        });
        var factory = _factory;
        using var client = await Authenticated(factory);
        var response = await client.PostAsJsonAsync("/api/subscriptions", Signup);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(1, provider.Requests.Count(IsSubscriptionPost));
        Assert.AreEqual(1, provider.Requests.Count(IsSubscriptionLookup));
        using var scope = factory.Services.CreateScope();
        var claim = await scope.ServiceProvider.GetRequiredService<CatalogContext>().Claims.SingleAsync(x => x.Kind == "subscription");
        Assert.AreEqual("Completed", claim.State);
        Assert.AreEqual(88, claim.ProviderId);
    }

    [TestMethod]
    public async Task LostSubscriptionResponseWithMissStaysPendingAndSweepSettlesWithoutResend()
    {
        string? reference = null;
        var available = false;
        var provider = SharedProvider;
        provider.SetResponder(request =>
        {
            if (IsProducts(request)) return Json(HttpStatusCode.OK, $"[{Product}]");
            if (IsCustomerLookup(request)) return Customer(Query(request.Uri, "reference"));
            if (IsSubscriptionPost(request))
            {
                using var body = JsonDocument.Parse(request.Body!);
                reference = body.RootElement.GetProperty("subscription").GetProperty("reference").GetString();
                throw new HttpRequestException("connection lost after send");
            }
            if (IsSubscriptionLookup(request)) return available ? Subscription(reference!) : Json(HttpStatusCode.NotFound, "");
            throw new InvalidOperationException("Unexpected provider request");
        });
        var factory = _factory;
        using var client = await Authenticated(factory);
        Assert.AreEqual(HttpStatusCode.Accepted, (await client.PostAsJsonAsync("/api/subscriptions", Signup)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Accepted, (await client.PostAsJsonAsync("/api/subscriptions", Signup)).StatusCode);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
            var claim = await db.Claims.SingleAsync(x => x.Kind == "subscription");
            Assert.AreEqual("Pending", claim.State);
            claim.CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-1);
            await db.SaveChangesAsync();
        }
        available = true;
        using (var scope = factory.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<SubscriptionService>().ReconcilePendingAsync(CancellationToken.None);
        using (var scope = factory.Services.CreateScope())
        {
            var claim = await scope.ServiceProvider.GetRequiredService<CatalogContext>().Claims.SingleAsync(x => x.Kind == "subscription");
            Assert.AreEqual("Completed", claim.State);
            Assert.AreEqual(88, claim.ProviderId);
        }
        Assert.AreEqual(1, provider.Requests.Count(IsSubscriptionPost));
    }

    [TestMethod]
    public async Task LostCustomerCreateResponseIsReconciledBeforeSubscriptionCreation()
    {
        var customerExists = false;
        string? customerReference = null;
        var provider = SharedProvider;
        provider.SetResponder(request =>
        {
            if (IsProducts(request)) return Json(HttpStatusCode.OK, $"[{Product}]");
            if (IsCustomerLookup(request)) return customerExists ? Customer(Query(request.Uri, "reference")) : Json(HttpStatusCode.NotFound, "{}");
            if (request.Method == HttpMethod.Post && request.Uri.AbsolutePath == "/customers.json")
            {
                using var body = JsonDocument.Parse(request.Body!);
                var customer = body.RootElement.GetProperty("customer");
                Assert.AreEqual("Test", customer.GetProperty("first_name").GetString());
                Assert.AreEqual("Shopper", customer.GetProperty("last_name").GetString());
                Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
                customerReference = customer.GetProperty("reference").GetString();
                customerExists = true;
                throw new HttpRequestException("connection lost after send");
            }
            if (IsSubscriptionPost(request)) return SubscriptionFromPost(request);
            throw new InvalidOperationException("Unexpected provider request");
        });
        var factory = _factory;
        using var client = await Authenticated(factory);
        Assert.AreEqual(HttpStatusCode.Created, (await client.PostAsJsonAsync("/api/subscriptions", Signup)).StatusCode);
        Assert.IsNotNull(customerReference);
        Assert.AreEqual(1, provider.Requests.Count(r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath == "/customers.json"));
        Assert.AreEqual(2, provider.Requests.Count(IsCustomerLookup));
        Assert.IsTrue(provider.Requests.Where(IsCustomerLookup).All(r => Query(r.Uri, "reference") == customerReference));
        using var scope = factory.Services.CreateScope();
        var claim = await scope.ServiceProvider.GetRequiredService<CatalogContext>().Claims.SingleAsync(x => x.Kind == "customer");
        Assert.AreEqual("Completed", claim.State);
        Assert.AreEqual(41, claim.ProviderId);
    }

    private static WebApplicationFactory<Program> CreateFactory(ProviderStub provider) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["UseOnlyInMemoryDatabase"] = "true",
                ["Maxio:ApiKey"] = "fake-api-key",
                ["Maxio:Subdomain"] = "fake-test",
                ["Maxio:ProductFamilyHandle"] = "test-family",
                ["Maxio:BaseUrl"] = "https://provider.invalid",
                ["Authentication:JwtSigningKey"] = SigningKey
            }));
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<DbContextOptions<CatalogContext>>();
                services.RemoveAll<CatalogContext>();
                services.RemoveAll<DbContextOptions<AppIdentityDbContext>>();
                services.RemoveAll<AppIdentityDbContext>();
                var dbName = Guid.NewGuid().ToString("N");
                services.AddDbContext<CatalogContext>(options => options.UseInMemoryDatabase("catalog-" + dbName));
                services.AddDbContext<AppIdentityDbContext>(options => options.UseInMemoryDatabase("identity-" + dbName));
                services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => provider);
            });
        });

    private static HttpClient CreateTestClient(WebApplicationFactory<Program> factory)
    {
        // Program reads configuration before WebApplicationFactory's callbacks run. Override only while
        // the host starts, restore the process environment, and never select a real provider hostname.
        var values = new Dictionary<string, string>
        {
            ["UseOnlyInMemoryDatabase"] = "true",
            ["Maxio__ApiKey"] = "fake-api-key",
            ["Maxio__Subdomain"] = "fake-test",
            ["Maxio__ProductFamilyHandle"] = "test-family",
            ["Maxio__BaseUrl"] = "https://provider.invalid",
            ["Authentication__JwtSigningKey"] = SigningKey
        };
        var previous = values.Keys.ToDictionary(key => key, Environment.GetEnvironmentVariable);
        try
        {
            foreach (var value in values) Environment.SetEnvironmentVariable(value.Key, value.Value);
            return factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        }
        finally
        {
            foreach (var value in previous) Environment.SetEnvironmentVariable(value.Key, value.Value);
        }
    }

    private static async Task<HttpClient> Authenticated(WebApplicationFactory<Program> factory)
    {
        var client = CreateTestClient(factory);
        await SignIn(client);
        return client;
    }

    private static async Task SignIn(HttpClient client, string username = "demouser@microsoft.com")
    {
        var response = await client.PostAsJsonAsync("/api/authenticate", new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.IsTrue(body.RootElement.GetProperty("result").GetBoolean());
        var token = body.RootElement.GetProperty("token").GetString();
        Assert.IsFalse(string.IsNullOrWhiteSpace(token));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    private static bool IsProducts(Request request) => request.Method == HttpMethod.Get && request.Uri.AbsolutePath.Contains("/product_families/");
    private static bool IsCustomerLookup(Request request) => request.Method == HttpMethod.Get && request.Uri.AbsolutePath == "/customers/lookup.json";
    private static bool IsSubscriptionLookup(Request request) => request.Method == HttpMethod.Get && request.Uri.AbsolutePath == "/subscriptions/lookup.json";
    private static bool IsSubscriptionPost(Request request) => request.Method == HttpMethod.Post && request.Uri.AbsolutePath == "/subscriptions.json";
    private static string Query(Uri uri, string key) => Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(uri.Query)[key].ToString();
    private static HttpResponseMessage Customer(string reference) => Json(HttpStatusCode.OK, JsonSerializer.Serialize(new { customer = new { id = 41, reference } }));
    private static HttpResponseMessage SubscriptionFromPost(Request request)
    {
        using var json = JsonDocument.Parse(request.Body!);
        return Subscription(json.RootElement.GetProperty("subscription").GetProperty("reference").GetString()!);
    }
    private static HttpResponseMessage Subscription(string reference) => Json(HttpStatusCode.OK, JsonSerializer.Serialize(new
    {
        subscription = new { id = 88, reference, customer = new { id = 41 }, product = new { handle = Plan, name = "Basic" }, state = "active", payment_collection_method = "remittance", product_price_in_cents = 1250, currency = "USD", current_period_ends_at = "2026-01-01T00:00:00Z" }
    }));
    private static HttpResponseMessage Json(HttpStatusCode status, string body) => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed record Request(HttpMethod Method, Uri Uri, string? Body);

    private sealed class ProviderStub : HttpMessageHandler
    {
        private Func<Request, Task<HttpResponseMessage>> _respond;
        public ConcurrentQueue<Request> Requests { get; } = new();
        public ProviderStub(Func<Request, HttpResponseMessage> respond) : this(request => Task.FromResult(respond(request))) { }
        public ProviderStub(Func<Request, Task<HttpResponseMessage>> respond) => _respond = respond;
        public void SetResponder(Func<Request, HttpResponseMessage> respond) => _respond = request => Task.FromResult(respond(request));
        public void SetResponder(Func<Request, Task<HttpResponseMessage>> respond) => _respond = respond;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            // Never allow a fallback to the network, and snapshot content before the SDK disposes it.
            if (request.RequestUri?.Host != "provider.invalid") throw new InvalidOperationException("Unexpected provider host");
            Assert.AreEqual("Basic", request.Headers.Authorization?.Scheme);
            Assert.AreEqual(Convert.ToBase64String(Encoding.UTF8.GetBytes("fake-api-key:x")), request.Headers.Authorization?.Parameter);
            var capture = new Request(request.Method, request.RequestUri, request.Content == null ? null : await request.Content.ReadAsStringAsync(cancellationToken));
            Requests.Enqueue(capture);
            var response = await _respond(capture);
            response.RequestMessage = request;
            return response;
        }
    }
}
