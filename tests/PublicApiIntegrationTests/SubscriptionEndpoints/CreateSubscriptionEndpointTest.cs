using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.eShopWeb.ApplicationCore.Entities.Billing;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class CreateSubscriptionEndpointTest : SubscriptionEndpointTestBase
{
    private const string PlanHandle = "eshop-pro";

    private static string CustomerReference(string user) => "eshopweb:" + user;
    private static string SubscriptionReference(string user) => "eshopweb:" + user + ":eshop-pro";

    /// <summary>
    /// Routes the stub by (method, path): plans, customer lookup (404 = new customer),
    /// customer create, subscription create, subscription lookup.
    /// </summary>
    private void RouteStandardStub(string user,
        Func<HttpRequestMessage, string?, HttpResponseMessage?>? subscriptionsResponder = null,
        Func<HttpRequestMessage, string?, HttpResponseMessage?>? subscriptionLookupResponder = null)
    {
        Factory.Stub.Responder = (request, body) =>
        {
            var path = request.RequestUri!.AbsolutePath;

            if (request.Method == HttpMethod.Post && path.EndsWith("/customers.json"))
            {
                return MaxioStubHandler.Json(HttpStatusCode.Created, MaxioPayloads.Customer(555, CustomerReference(user), user));
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/subscriptions.json"))
            {
                return subscriptionsResponder?.Invoke(request, body)
                       ?? MaxioStubHandler.Json(HttpStatusCode.Created, MaxioPayloads.Subscription(999, "active", SubscriptionReference(user)));
            }

            if (request.Method == HttpMethod.Get && path.Contains("/customers/lookup.json"))
            {
                return null; // 404 — no customer exists yet
            }

            if (request.Method == HttpMethod.Get && path.Contains("/subscriptions/lookup.json"))
            {
                return subscriptionLookupResponder?.Invoke(request, body)
                       ?? MaxioStubHandler.Json(HttpStatusCode.OK, MaxioPayloads.Subscription(999, "active", SubscriptionReference(user)));
            }

            if (request.Method == HttpMethod.Get && path.EndsWith("/products.json"))
            {
                return MaxioStubHandler.Json(HttpStatusCode.OK, MaxioPayloads.Products(
                    (7126957, "Pro Plan", "eshop-pro", 29900),
                    (7126958, "Basic Plan", "basic-plan", 2900)));
            }

            return null;
        };
    }

    [TestMethod]
    public async Task SubscribesNewUserEnsuringCustomerAndSubscription()
    {
        var user = UniqueUser();
        Authenticate(user);
        RouteStandardStub(user);

        var response = await Client.PostAsJsonAsync("api/subscriptions", new { planHandle = PlanHandle });

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var model = await DeserializeAsync<CreateSubscriptionResponse>(response);
        Assert.AreEqual(999, model.Subscription.SubscriptionId);
        Assert.AreEqual("active", model.Subscription.State);
        Assert.AreEqual(PlanHandle, model.Subscription.PlanHandle);
        Assert.AreEqual("Pro Plan", model.Subscription.PlanName);
        Assert.AreEqual(29900, model.Subscription.PriceInCents);
        Assert.AreEqual(299.00m, model.Subscription.Price);
        Assert.AreEqual("USD", model.Subscription.Currency);
        Assert.IsNotNull(model.Subscription.NextBillingDate);

        // The customer create carries the deterministic reference and the user's identity.
        var customerBody = Factory.Stub.LastBody(HttpMethod.Post, "/customers.json");
        Assert.IsNotNull(customerBody);
        StringAssert.Contains(customerBody!, $"\"reference\":\"{CustomerReference(user)}\"");
        StringAssert.Contains(customerBody!, $"\"email\":\"{user}\"");

        // The subscription create carries ONLY the provider-issued customer id and the
        // validated plan handle — plus the app's reconciliation reference.
        var subscriptionBody = Factory.Stub.LastBody(HttpMethod.Post, "/subscriptions.json");
        Assert.IsNotNull(subscriptionBody);
        StringAssert.Contains(subscriptionBody!, "\"customer_id\":555");
        StringAssert.Contains(subscriptionBody!, $"\"product_handle\":\"{PlanHandle}\"");
        StringAssert.Contains(subscriptionBody!, $"\"reference\":\"{SubscriptionReference(user)}\"");

        Assert.AreEqual(1, Factory.Stub.CountRequests(HttpMethod.Post, "/customers.json"));
        Assert.AreEqual(1, Factory.Stub.CountRequests(HttpMethod.Post, "/subscriptions.json"));
    }

    [TestMethod]
    public async Task DoubleClickNeverCreatesASecondCustomerOrSubscription()
    {
        var user = UniqueUser();
        Authenticate(user);
        RouteStandardStub(user);

        var first = await Client.PostAsJsonAsync("api/subscriptions", new { planHandle = PlanHandle });
        var second = await Client.PostAsJsonAsync("api/subscriptions", new { planHandle = PlanHandle });

        first.EnsureSuccessStatusCode();
        Assert.AreEqual(HttpStatusCode.Created, second.StatusCode);

        var firstModel = await DeserializeAsync<CreateSubscriptionResponse>(first);
        var secondModel = await DeserializeAsync<CreateSubscriptionResponse>(second);
        Assert.AreEqual(firstModel.Subscription.SubscriptionId, secondModel.Subscription.SubscriptionId);

        // Exactly one customer and one subscription ever reached the provider.
        Assert.AreEqual(1, Factory.Stub.CountRequests(HttpMethod.Post, "/customers.json"));
        Assert.AreEqual(1, Factory.Stub.CountRequests(HttpMethod.Post, "/subscriptions.json"));
    }

    [TestMethod]
    public async Task UnknownPlanHandleIsRejectedWithoutProviderWrites()
    {
        var user = UniqueUser();
        Authenticate(user);
        RouteStandardStub(user);

        var response = await Client.PostAsJsonAsync("api/subscriptions", new { planHandle = "not-a-plan" });

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.AreEqual(0, Factory.Stub.CountRequests(HttpMethod.Post, "/customers.json"));
        Assert.AreEqual(0, Factory.Stub.CountRequests(HttpMethod.Post, "/subscriptions.json"));
    }

    [TestMethod]
    public async Task ProviderRejection422SurfacesErrorsAndReleasesTheClaimForRetry()
    {
        var user = UniqueUser();
        Authenticate(user);

        // Phase 1: the provider definitively refuses the subscription.
        RouteStandardStub(user, subscriptionsResponder: (_, _) =>
            MaxioStubHandler.Json(HttpStatusCode.UnprocessableEntity, MaxioPayloads.ErrorList("Payment method is required for this product.")));

        var rejected = await Client.PostAsJsonAsync("api/subscriptions", new { planHandle = PlanHandle });

        Assert.AreEqual((HttpStatusCode)422, rejected.StatusCode);
        var errorBody = await rejected.Content.ReadAsStringAsync();
        StringAssert.Contains(errorBody, "Payment method is required");

        // Phase 2: with the provider accepting, the retry succeeds — the claim was released,
        // and the customer created in phase 1 is reused (never created twice).
        RouteStandardStub(user);

        var retried = await Client.PostAsJsonAsync("api/subscriptions", new { planHandle = PlanHandle });

        Assert.AreEqual(HttpStatusCode.Created, retried.StatusCode);
        Assert.AreEqual(1, Factory.Stub.CountRequests(HttpMethod.Post, "/customers.json"));
        Assert.AreEqual(2, Factory.Stub.CountRequests(HttpMethod.Post, "/subscriptions.json"));
    }

    [TestMethod]
    public async Task AmbiguousCreateIsSettledByReReadingTheSubscriptionReference()
    {
        var user = UniqueUser();
        Authenticate(user);

        // The create call's connection drops after the provider may have acted — the write
        // landed, and the settlement re-read finds it.
        RouteStandardStub(user,
            subscriptionsResponder: (_, _) => throw new HttpRequestException("socket closed mid-response"),
            subscriptionLookupResponder: (_, _) => MaxioStubHandler.Json(HttpStatusCode.OK, MaxioPayloads.Subscription(999, "active", SubscriptionReference(user))));

        var response = await Client.PostAsJsonAsync("api/subscriptions", new { planHandle = PlanHandle });

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var model = await DeserializeAsync<CreateSubscriptionResponse>(response);
        Assert.AreEqual(999, model.Subscription.SubscriptionId);

        // Exactly one create attempt, settled by one lookup — never re-sent.
        Assert.AreEqual(1, Factory.Stub.CountRequests(HttpMethod.Post, "/subscriptions.json"));
        Assert.AreEqual(1, Factory.Stub.CountRequests(HttpMethod.Get, "/subscriptions/lookup.json"));
    }

    [TestMethod]
    public async Task AmbiguousCreateMissReleasesTheClaimSoARetryCanProceed()
    {
        var user = UniqueUser();
        Authenticate(user);

        // Phase 1: the create's connection drops and the settlement re-read confirms the write
        // did NOT land (declared 404 arm) — the claim is released and the failure reported.
        // NB: a miss must be an explicit 404 response; returning null would fall through to
        // the stub's default success payload via the ?? in RouteStandardStub.
        RouteStandardStub(user,
            subscriptionsResponder: (_, _) => throw new HttpRequestException("connection reset"),
            subscriptionLookupResponder: (_, _) => new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = new StringContent(string.Empty)
            });

        var failed = await Client.PostAsJsonAsync("api/subscriptions", new { planHandle = PlanHandle });

        Assert.AreEqual(HttpStatusCode.BadGateway, failed.StatusCode,
            $"PHASE1={failed.StatusCode} BODY={failed.Content.ReadAsStringAsync().GetAwaiter().GetResult()} CALLS=[{string.Join(" | ", Factory.Stub.CapturedRequests.Select(r => r.Method + " " + r.RequestUri!.AbsolutePath + r.RequestUri!.Query))}]");

        // Phase 2: the retry is not blocked by the released claim.
        RouteStandardStub(user);

        var retried = await Client.PostAsJsonAsync("api/subscriptions", new { planHandle = PlanHandle });

        Assert.AreEqual(HttpStatusCode.Created, retried.StatusCode);
        Assert.AreEqual(2, Factory.Stub.CountRequests(HttpMethod.Post, "/subscriptions.json"));
    }

    [TestMethod]
    public async Task AmbiguousCustomerCreateIsSettledByReReadingTheReference()
    {
        var user = UniqueUser();
        Authenticate(user);

        // The customer create's connection drops after the provider may have acted; the
        // settlement re-read by the deterministic reference finds the customer it created.
        RouteStandardStub(user, subscriptionLookupResponder: null);
        var createCallCount = 0;
        Factory.Stub.Responder = (request, body) =>
        {
            var path = request.RequestUri!.AbsolutePath;

            if (request.Method == HttpMethod.Post && path.EndsWith("/customers.json"))
            {
                createCallCount++;
                if (createCallCount == 1)
                {
                    throw new HttpRequestException("socket closed mid-response");
                }
                return MaxioStubHandler.Json(HttpStatusCode.Created, MaxioPayloads.Customer(555, CustomerReference(user), user));
            }

            if (request.Method == HttpMethod.Get && path.Contains("/customers/lookup.json"))
            {
                // The first lookup (pre-create, owned by the claim) misses; the settlement
                // re-read after the dropped connection finds the customer the create landed.
                return createCallCount == 0
                    ? null
                    : MaxioStubHandler.Json(HttpStatusCode.OK, MaxioPayloads.Customer(555, CustomerReference(user), user));
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/subscriptions.json"))
            {
                return MaxioStubHandler.Json(HttpStatusCode.Created, MaxioPayloads.Subscription(999, "active", SubscriptionReference(user)));
            }

            if (request.Method == HttpMethod.Get && path.EndsWith("/products.json"))
            {
                return MaxioStubHandler.Json(HttpStatusCode.OK, MaxioPayloads.Products((7126957, "Pro Plan", "eshop-pro", 29900)));
            }

            return null;
        };

        var response = await Client.PostAsJsonAsync("api/subscriptions", new { planHandle = PlanHandle });

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var model = await DeserializeAsync<CreateSubscriptionResponse>(response);
        Assert.AreEqual(999, model.Subscription.SubscriptionId);

        // Exactly one create attempt, settled by the re-read — the customer was never
        // created twice and the flow continued to the subscription.
        Assert.AreEqual(1, Factory.Stub.CountRequests(HttpMethod.Post, "/customers.json"));
        Assert.AreEqual(1, Factory.Stub.CountRequests(HttpMethod.Post, "/subscriptions.json"));
        Assert.IsTrue(Factory.Stub.CountRequests(HttpMethod.Get, "/customers/lookup.json") >= 2,
            "The settlement re-read should have looked the customer up by reference.");
    }

    [TestMethod]
    public async Task ConcurrentSubscribesCreateExactlyOneSubscription()
    {
        var user = UniqueUser();
        Authenticate(user);

        // Pre-seed the customer link so both requests race on the subscription claim only.
        SeedCustomerLink(user, 555);

        // The delay widens the window in which both requests are in flight at once.
        Factory.Stub.Delay = TimeSpan.FromMilliseconds(400);

        // A pending claim settles as "not created yet" → 409. The miss must be an explicit
        // 404 response — null would fall through to the default success payload.
        RouteStandardStub(user, subscriptionLookupResponder: (_, _) => new HttpResponseMessage(HttpStatusCode.NotFound)
        {
            Content = new StringContent(string.Empty)
        });

        var first = Client.PostAsJsonAsync("api/subscriptions", new { planHandle = PlanHandle });
        var second = Client.PostAsJsonAsync("api/subscriptions", new { planHandle = PlanHandle });

        var responses = await Task.WhenAll(first, second);
        var statuses = responses.Select(r => r.StatusCode).OrderBy(s => s).ToList();

        // One wins the claim and creates; the other is refused by the store's primary key
        // (confirmed here against the in-memory provider) and reports "in progress".
        CollectionAssert.AreEqual(
            new[] { HttpStatusCode.Created, HttpStatusCode.Conflict },
            statuses,
            $"STATUSES=[{string.Join(",", statuses)}] BODIES=[{string.Join(" | ", responses.Select(r => r.Content.ReadAsStringAsync().GetAwaiter().GetResult()))}] CALLS=[{string.Join(" | ", Factory.Stub.CapturedRequests.Select(r => r.Method + " " + r.RequestUri!.AbsolutePath))}]");

        Assert.AreEqual(1, Factory.Stub.CountRequests(HttpMethod.Post, "/subscriptions.json"));
        Assert.AreEqual(0, Factory.Stub.CountRequests(HttpMethod.Post, "/customers.json"));
    }

    private void SeedCustomerLink(string user, int maxioCustomerId)
    {
        using var scope = Factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        context.MaxioCustomerLinks.Add(new MaxioCustomerLink
        {
            UserId = user,
            Reference = CustomerReference(user),
            MaxioCustomerId = maxioCustomerId,
            CreatedUtc = DateTime.UtcNow
        });
        context.SaveChanges();
    }
}