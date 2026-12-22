using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscribeEndpointTest : SubscriptionTestBase
{
    /// <summary>
    /// The happy-path stub: family lists two plans, the customer does not exist yet (404 on the
    /// reference lookup), create succeeds, and the subscription create echoes back the reference
    /// the app sent.
    /// </summary>
    private void UseHappyPathStub(bool subscriptionLookupFound = true)
    {
        Stub.Responder = (request, body) =>
        {
            if (MaxioRoutes.IsFamilyProducts(request))
            {
                return MaxioStubHandler.Json(HttpStatusCode.OK, MaxioFixtures.TwoPlans);
            }

            if (MaxioRoutes.IsCustomerLookup(request))
            {
                return MaxioStubHandler.Empty(HttpStatusCode.NotFound);
            }

            if (MaxioRoutes.IsCustomerCreate(request))
            {
                return MaxioStubHandler.Json(HttpStatusCode.Created, MaxioFixtures.Customer(42, Username));
            }

            if (MaxioRoutes.IsSubscriptionCreate(request))
            {
                var reference = JsonDocument.Parse(body!)
                    .RootElement.GetProperty("subscription").GetProperty("reference").GetString()!;
                return MaxioStubHandler.Json(HttpStatusCode.Created,
                    MaxioFixtures.Subscription(99, reference, "eshop-pro", "Pro Plan", 29900));
            }

            if (MaxioRoutes.IsSubscriptionLookup(request))
            {
                return subscriptionLookupFound
                    ? MaxioStubHandler.Json(HttpStatusCode.OK,
                        MaxioFixtures.Subscription(99, "recorded-reference", "eshop-pro", "Pro Plan", 29900))
                    : MaxioStubHandler.Empty(HttpStatusCode.NotFound);
            }

            throw new System.InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        };
    }

    private Task<HttpResponseMessage> SubscribeAsync(string json = "{}") =>
        Host.Client.SendAsync(Host.Post("api/subscriptions", json, Token));

    [TestMethod]
    public async Task SubscribeEnsuresCustomerAndCreatesSubscriptionOnDefaultPlan()
    {
        UseHappyPathStub();

        var response = await SubscribeAsync();

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using (var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync()))
        {
            var subscription = doc.RootElement.GetProperty("subscription");
            Assert.AreEqual(99, subscription.GetProperty("id").GetInt32());
            Assert.AreEqual("active", subscription.GetProperty("state").GetString());
            Assert.AreEqual("eshop-pro", subscription.GetProperty("productHandle").GetString());
            Assert.AreEqual(29900, subscription.GetProperty("productPriceInCents").GetInt64());
        }

        Assert.AreEqual(1, Stub.CountCalls(MaxioRoutes.IsCustomerLookup));
        Assert.AreEqual(1, Stub.CountCalls(MaxioRoutes.IsCustomerCreate));
        Assert.AreEqual(1, Stub.CountCalls(MaxioRoutes.IsSubscriptionCreate));
    }

    [TestMethod]
    public async Task SubscribeSendsInvoiceCollectionAndOurReference()
    {
        UseHappyPathStub();

        var response = await SubscribeAsync();

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);

        var createBodies = Stub.Requests
            .Zip(Stub.Bodies, (request, body) => (request, body))
            .Where(x => MaxioRoutes.IsSubscriptionCreate(x.request))
            .Select(x => x.body)
            .ToList();
        Assert.AreEqual(1, createBodies.Count);

        var sent = JsonDocument.Parse(createBodies[0]!).RootElement.GetProperty("subscription");
        Assert.AreEqual("eshop-pro", sent.GetProperty("product_handle").GetString());
        Assert.AreEqual(42, sent.GetProperty("customer_id").GetInt32());
        Assert.AreEqual("invoice", sent.GetProperty("payment_collection_method").GetString());
        Assert.IsFalse(string.IsNullOrWhiteSpace(sent.GetProperty("reference").GetString()));

        var customerBody = Stub.Requests
            .Zip(Stub.Bodies, (request, body) => (request, body))
            .First(x => MaxioRoutes.IsCustomerCreate(x.request)).body;
        var customer = JsonDocument.Parse(customerBody!).RootElement.GetProperty("customer");
        Assert.AreEqual(Username, customer.GetProperty("reference").GetString());
        Assert.AreEqual(Username, customer.GetProperty("email").GetString());
    }

    [TestMethod]
    public async Task SubscribeWithExplicitHandleSubscribesToThatPlan()
    {
        UseHappyPathStub();

        var response = await SubscribeAsync("""{"productHandle":"basic-plan"}""");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);

        var body = Stub.Requests
            .Zip(Stub.Bodies, (request, b) => (request, b))
            .First(x => MaxioRoutes.IsSubscriptionCreate(x.request)).b;
        StringAssert.Contains(body!, "\"product_handle\":\"basic-plan\"");
    }

    [TestMethod]
    public async Task SubscribeUnknownPlanIsRejectedWithoutAnyWrite()
    {
        Stub.Responder = (request, _) =>
            MaxioRoutes.IsFamilyProducts(request)
                ? MaxioStubHandler.Json(HttpStatusCode.OK, MaxioFixtures.TwoPlans)
                : throw new System.InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");

        var response = await SubscribeAsync("""{"productHandle":"no-such-plan"}""");

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        using (var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync()))
        {
            var errors = string.Join("; ", doc.RootElement.GetProperty("errors").EnumerateArray()
                .Select(e => e.GetString()));
            StringAssert.Contains(errors, "not offered");
        }

        Assert.AreEqual(0, Stub.CountCalls(MaxioRoutes.IsCustomerCreate));
        Assert.AreEqual(0, Stub.CountCalls(MaxioRoutes.IsSubscriptionCreate));
    }

    [TestMethod]
    public async Task SubscribeTwiceIsIdempotentAndNeverWritesTwice()
    {
        UseHappyPathStub();

        var first = await SubscribeAsync();
        var second = await SubscribeAsync();

        Assert.AreEqual(HttpStatusCode.OK, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);

        var firstId = ReadSubscriptionId(first);
        var secondId = ReadSubscriptionId(second);
        Assert.AreEqual(99, firstId);
        Assert.AreEqual(firstId, secondId, "The repeat call must return the same subscription.");

        // The claim refuses the second caller before any provider write: exactly one create
        // each, and the reconcile path re-read the subscription by our reference.
        Assert.AreEqual(1, Stub.CountCalls(MaxioRoutes.IsCustomerCreate));
        Assert.AreEqual(1, Stub.CountCalls(MaxioRoutes.IsSubscriptionCreate));
        Assert.IsTrue(Stub.CountCalls(MaxioRoutes.IsSubscriptionLookup) >= 1);
    }

    [TestMethod]
    public async Task ConnectionFailureOnSubscriptionCreateSettlesWhenWriteLanded()
    {
        // The connection drops after the provider may have acted: the settle re-read finds the
        // subscription under the reference we sent, so the caller gets the recorded result.
        Stub.Responder = (request, body) =>
        {
            if (MaxioRoutes.IsFamilyProducts(request))
            {
                return MaxioStubHandler.Json(HttpStatusCode.OK, MaxioFixtures.TwoPlans);
            }

            if (MaxioRoutes.IsCustomerLookup(request))
            {
                return MaxioStubHandler.Empty(HttpStatusCode.NotFound);
            }

            if (MaxioRoutes.IsCustomerCreate(request))
            {
                return MaxioStubHandler.Json(HttpStatusCode.Created, MaxioFixtures.Customer(42, Username));
            }

            if (MaxioRoutes.IsSubscriptionCreate(request))
            {
                throw new HttpRequestException("connection reset");
            }

            if (MaxioRoutes.IsSubscriptionLookup(request))
            {
                return MaxioStubHandler.Json(HttpStatusCode.OK,
                    MaxioFixtures.Subscription(99, "landed", "eshop-pro", "Pro Plan", 29900));
            }

            throw new System.InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        };

        var response = await SubscribeAsync();

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(99, ReadSubscriptionId(response));
        Assert.AreEqual(1, Stub.CountCalls(MaxioRoutes.IsSubscriptionCreate), "POST is never resent.");
        Assert.AreEqual(1, Stub.CountCalls(MaxioRoutes.IsSubscriptionLookup));
    }

    [TestMethod]
    public async Task ConnectionFailureOnSubscriptionCreateReleasesClaimWhenWriteDidNotLand()
    {
        var createAttempts = 0;

        Stub.Responder = (request, body) =>
        {
            if (MaxioRoutes.IsFamilyProducts(request))
            {
                return MaxioStubHandler.Json(HttpStatusCode.OK, MaxioFixtures.TwoPlans);
            }

            if (MaxioRoutes.IsCustomerLookup(request))
            {
                return MaxioStubHandler.Empty(HttpStatusCode.NotFound);
            }

            if (MaxioRoutes.IsCustomerCreate(request))
            {
                return MaxioStubHandler.Json(HttpStatusCode.Created, MaxioFixtures.Customer(42, Username));
            }

            if (MaxioRoutes.IsSubscriptionCreate(request))
            {
                createAttempts++;
                throw new HttpRequestException("connection reset");
            }

            if (MaxioRoutes.IsSubscriptionLookup(request))
            {
                // The provider confirms the write never landed.
                return MaxioStubHandler.Empty(HttpStatusCode.NotFound);
            }

            throw new System.InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        };

        var failed = await SubscribeAsync();
        Assert.AreEqual(HttpStatusCode.BadGateway, failed.StatusCode,
            "A confirmed-non-landing write is a definite failure, not a pending one.");

        // The claim was released: a later attempt reaches the provider again and succeeds.
        Stub.Responder = (request, body) =>
        {
            if (MaxioRoutes.IsFamilyProducts(request))
            {
                return MaxioStubHandler.Json(HttpStatusCode.OK, MaxioFixtures.TwoPlans);
            }

            if (MaxioRoutes.IsCustomerLookup(request))
            {
                return MaxioStubHandler.Empty(HttpStatusCode.NotFound);
            }

            if (MaxioRoutes.IsCustomerCreate(request))
            {
                return MaxioStubHandler.Json(HttpStatusCode.Created, MaxioFixtures.Customer(42, Username));
            }

            if (MaxioRoutes.IsSubscriptionCreate(request))
            {
                createAttempts++;
                var reference = JsonDocument.Parse(body!)
                    .RootElement.GetProperty("subscription").GetProperty("reference").GetString()!;
                return MaxioStubHandler.Json(HttpStatusCode.Created,
                    MaxioFixtures.Subscription(99, reference, "eshop-pro", "Pro Plan", 29900));
            }

            throw new System.InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        };

        var retry = await SubscribeAsync();

        Assert.AreEqual(HttpStatusCode.OK, retry.StatusCode);
        Assert.AreEqual(99, ReadSubscriptionId(retry));
        Assert.AreEqual(2, createAttempts, "The released claim let the retry reach the provider.");
    }

    [TestMethod]
    public async Task UnsettleableOutcomeKeepsTheClaimPendingAndReports503()
    {
        // The write failed AND the settle read cannot answer: the outcome stays unknown, the
        // claim is kept (not released), and the caller is told to retry — never a bare failure.
        Stub.Responder = (request, _) =>
        {
            if (MaxioRoutes.IsFamilyProducts(request))
            {
                return MaxioStubHandler.Json(HttpStatusCode.OK, MaxioFixtures.TwoPlans);
            }

            if (MaxioRoutes.IsCustomerLookup(request))
            {
                return MaxioStubHandler.Empty(HttpStatusCode.NotFound);
            }

            if (MaxioRoutes.IsCustomerCreate(request))
            {
                return MaxioStubHandler.Json(HttpStatusCode.Created, MaxioFixtures.Customer(42, Username));
            }

            if (MaxioRoutes.IsSubscriptionCreate(request))
            {
                throw new HttpRequestException("connection reset");
            }

            if (MaxioRoutes.IsSubscriptionLookup(request))
            {
                return MaxioStubHandler.Empty(HttpStatusCode.BadRequest);
            }

            throw new System.InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        };

        var first = await SubscribeAsync();
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, first.StatusCode);
        using (var doc = JsonDocument.Parse(await first.Content.ReadAsStringAsync()))
        {
            StringAssert.Contains(string.Join("; ", doc.RootElement.GetProperty("errors").EnumerateArray()
                .Select(e => e.GetString())), "maxio_outcome_pending");
        }

        // The pending claim refuses a second write; the caller stays on 503 until the outcome settles.
        var second = await SubscribeAsync();
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, second.StatusCode);
        Assert.AreEqual(1, Stub.CountCalls(MaxioRoutes.IsSubscriptionCreate));
    }

    [TestMethod]
    public async Task ConnectionFailureOnCustomerCreateSettlesWhenWriteLanded()
    {
        // The customer create's connection drops after the provider may have acted: the settle
        // re-read by the username reference finds the customer, and the flow continues.
        var customerLookupCalls = 0;
        var customerCreateAttempts = 0;

        Stub.Responder = (request, _) =>
        {
            if (MaxioRoutes.IsFamilyProducts(request))
            {
                return MaxioStubHandler.Json(HttpStatusCode.OK, MaxioFixtures.TwoPlans);
            }

            if (MaxioRoutes.IsCustomerLookup(request))
            {
                customerLookupCalls++;
                return customerLookupCalls == 1
                    ? MaxioStubHandler.Empty(HttpStatusCode.NotFound)   // absent → create
                    : MaxioStubHandler.Json(HttpStatusCode.OK, MaxioFixtures.Customer(42, Username)); // settle finds it
            }

            if (MaxioRoutes.IsCustomerCreate(request))
            {
                customerCreateAttempts++;
                throw new HttpRequestException("connection reset");
            }

            if (MaxioRoutes.IsSubscriptionCreate(request))
            {
                return MaxioStubHandler.Json(HttpStatusCode.Created,
                    MaxioFixtures.Subscription(99, "ref", "eshop-pro", "Pro Plan", 29900));
            }

            throw new System.InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        };

        var response = await SubscribeAsync();

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(99, ReadSubscriptionId(response));
        Assert.AreEqual(1, customerCreateAttempts, "POST is never resent.");
        Assert.AreEqual(2, customerLookupCalls, "The outcome was settled by re-reading the reference.");
    }

    [TestMethod]
    public async Task ConnectionFailureOnCustomerCreateReleasesClaimWhenWriteDidNotLand()
    {
        var customerCreateAttempts = 0;

        Stub.Responder = (request, _) =>
        {
            if (MaxioRoutes.IsFamilyProducts(request))
            {
                return MaxioStubHandler.Json(HttpStatusCode.OK, MaxioFixtures.TwoPlans);
            }

            if (MaxioRoutes.IsCustomerLookup(request))
            {
                // Every lookup (initial and settle) says: no such customer.
                return MaxioStubHandler.Empty(HttpStatusCode.NotFound);
            }

            if (MaxioRoutes.IsCustomerCreate(request))
            {
                customerCreateAttempts++;
                throw new HttpRequestException("connection reset");
            }

            if (MaxioRoutes.IsSubscriptionCreate(request))
            {
                return MaxioStubHandler.Json(HttpStatusCode.Created,
                    MaxioFixtures.Subscription(99, "ref", "eshop-pro", "Pro Plan", 29900));
            }

            throw new System.InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        };

        var failed = await SubscribeAsync();
        Assert.AreEqual(HttpStatusCode.BadGateway, failed.StatusCode,
            "A confirmed-non-landing customer create is a definite failure.");

        // The claim was released: a later attempt runs the whole flow again.
        UseHappyPathStub();
        var retry = await SubscribeAsync();

        Assert.AreEqual(HttpStatusCode.OK, retry.StatusCode);
        Assert.AreEqual(99, ReadSubscriptionId(retry));
        Assert.AreEqual(1, customerCreateAttempts);
        Assert.AreEqual(2, Stub.CountCalls(MaxioRoutes.IsCustomerCreate),
            "The released claim let the retry run the customer create again.");
    }

    [TestMethod]
    public async Task ReturnsUnauthorizedWithoutToken()
    {
        Stub.Responder = (request, _) =>
            throw new System.InvalidOperationException("No Maxio call should happen without a token.");

        var response = await Host.Client.SendAsync(Host.Post("api/subscriptions", "{}"));

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.AreEqual(0, Stub.Requests.Count);
    }

    private static int ReadSubscriptionId(HttpResponseMessage response)
    {
        using var doc = JsonDocument.Parse(response.Content.ReadAsStringAsync().Result);
        return doc.RootElement.GetProperty("subscription").GetProperty("id").GetInt32();
    }
}