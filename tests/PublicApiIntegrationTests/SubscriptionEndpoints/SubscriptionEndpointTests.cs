using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointTests
{
    private const string PlansPath = "/api/subscription-plans";
    private const string SubscribePath = "/api/subscriptions";
    private const string MySubscriptionsPath = "/api/my-subscriptions";
    private const string Alice = "alice@example.test";
    private const string Bob = "bob@example.test";
    private static readonly TimeSpan SignalTimeout = TimeSpan.FromSeconds(10);

    private readonly SubscriptionApiFactory _app = new();

    [TestCleanup]
    public async Task DisposeApplication() => await _app.DisposeAsync();

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SubscriptionEndpointsRequireAValidJwt(bool sendInvalidToken)
    {
        using var client = CreateClient();
        if (sendInvalidToken)
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "not-a-jwt");

        using var plans = await client.GetAsync(PlansPath);
        using var subscribe = await SubscribeAsync(client);
        using var list = await client.GetAsync(MySubscriptionsPath);

        foreach (var response in new[] { plans, subscribe, list })
        {
            Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.IsTrue(response.Headers.WwwAuthenticate.Any(x => x.Scheme == "Bearer"));
        }
        Assert.AreEqual(0, _app.Maxio.Requests.Length);
    }

    [TestMethod]
    public async Task PlansUseConfiguredFamilyAndApiPrefixAndExcludeIneligiblePlans()
    {
        using var client = await AuthenticateAsync(Alice);
        using var response = await client.GetAsync(PlansPath);
        var plans = await ReadAsync<SubscriptionPlanDto[]>(response, HttpStatusCode.OK);

        Assert.AreEqual(1, plans.Length);
        var plan = plans.Single();
        Assert.AreEqual(FakeMaxioHandler.AvailablePlan, plan.PlanHandle);
        Assert.AreEqual("Monthly Membership", plan.Name);
        Assert.AreEqual(1299L, plan.PriceInCents);
        Assert.AreEqual("CAD", plan.Currency);
        Assert.AreEqual(1, plan.Interval);
        Assert.AreEqual("month", plan.IntervalUnit);
        CollectionAssert.AreEquivalent(new[] { (HttpMethod.Get, FakeMaxioHandler.ProductsRoute), (HttpMethod.Get, "site.json") },
            _app.Maxio.Requests);
    }

    [TestMethod]
    [DataRow(true, "remittance")]
    [DataRow(false, "invoice")]
    public async Task ConcurrentAndRepeatedSignupsCreateOnlyOnceAndReturnTheSameMaxioId(bool relationshipInvoicing, string expectedPaymentMethod)
    {
        _app.Maxio.RelationshipInvoicingEnabled = relationshipInvoicing;
        _app.Maxio.HoldSubscriptionWrite = true;
        using var client = await AuthenticateAsync(Alice);

        var first = SubscribeAsync(client);
        Task<HttpResponseMessage> concurrent;
        try
        {
            await _app.Maxio.SubscriptionWriteStarted.Task.WaitAsync(SignalTimeout);
            concurrent = SubscribeAsync(client);
            await _app.SecondSignupDispatched.WaitAsync(SignalTimeout);
            Assert.IsFalse(first.IsCompleted, "The first signup should still be waiting for Maxio when the second is dispatched.");
        }
        finally
        {
            _app.Maxio.ReleaseSubscriptionWrite.TrySetResult(true);
        }

        using var firstResponse = await first;
        using var concurrentResponse = await concurrent;
        var created = await ReadAsync<SubscriptionDto>(firstResponse, HttpStatusCode.Created);
        var duplicate = await ReadAsync<SubscriptionDto>(concurrentResponse, HttpStatusCode.OK);
        using var replay = await SubscribeAsync(client);
        var replayed = await ReadAsync<SubscriptionDto>(replay, HttpStatusCode.OK);

        Assert.AreEqual(FakeMaxioHandler.FirstSubscriptionId, created.Id);
        Assert.AreEqual(FakeMaxioHandler.AvailablePlan, created.PlanHandle);
        Assert.AreEqual(created.Id, duplicate.Id);
        Assert.AreEqual(created.Id, replayed.Id);
        AssertWrites(customers: 1, subscriptions: 1);
        CollectionAssert.AreEqual(new[] { expectedPaymentMethod }, _app.Maxio.PaymentMethods);
    }

    [TestMethod]
    public async Task ShoppersCanOnlySeeTheirOwnSubscriptionsAndMaySubscribeToTheSamePlanIndependently()
    {
        using var alice = await AuthenticateAsync(Alice);
        using var bob = await AuthenticateAsync(Bob);
        using var aliceResponse = await SubscribeAsync(alice);
        var aliceSignup = await ReadAsync<SubscriptionDto>(aliceResponse, HttpStatusCode.Created);
        Assert.AreEqual(0, (await ListMySubscriptionsAsync(bob)).Length);

        using var bobResponse = await SubscribeAsync(bob);
        var bobSignup = await ReadAsync<SubscriptionDto>(bobResponse, HttpStatusCode.Created);

        Assert.AreNotEqual(aliceSignup.Id, bobSignup.Id);
        CollectionAssert.AreEqual(new[] { aliceSignup.Id }, (await ListMySubscriptionsAsync(alice)).Select(x => x.Id).ToArray());
        CollectionAssert.AreEqual(new[] { bobSignup.Id }, (await ListMySubscriptionsAsync(bob)).Select(x => x.Id).ToArray());
        AssertWrites(customers: 2, subscriptions: 2);
    }

    [TestMethod]
    [DataRow("unknown-membership")]
    [DataRow(FakeMaxioHandler.ArchivedPlan)]
    [DataRow(FakeMaxioHandler.CardRequiredPlan)]
    public async Task UnavailablePlanDoesNotCreateCustomersOrSubscriptionsOrReserveTheSignup(string planHandle)
    {
        using var client = await AuthenticateAsync(Alice);
        using var first = await SubscribeAsync(client, planHandle);
        using var retry = await SubscribeAsync(client, planHandle);

        Assert.AreEqual(HttpStatusCode.NotFound, first.StatusCode);
        // A wrongly persisted reservation would make this return 409 instead of 404.
        Assert.AreEqual(HttpStatusCode.NotFound, retry.StatusCode);
        Assert.AreEqual(0, (await ListMySubscriptionsAsync(client)).Length);
        Assert.IsFalse(_app.Maxio.Requests.Any(x => x.Method == HttpMethod.Post));
    }

    [TestMethod]
    public async Task AmbiguousWriteIsNeverRetriedAndReconcilesOnceMaxioListsIt()
    {
        _app.Maxio.LoseSubscriptionWriteResponse = true;
        using var client = await AuthenticateAsync(Alice);
        using var ambiguous = await SubscribeAsync(client);
        Assert.AreEqual(HttpStatusCode.BadGateway, ambiguous.StatusCode);
        AssertWrites(customers: 1, subscriptions: 1);

        using var stillPending = await SubscribeAsync(client);
        Assert.AreEqual(HttpStatusCode.Conflict, stillPending.StatusCode);
        Assert.AreEqual(0, (await ListMySubscriptionsAsync(client)).Length);
        AssertWrites(customers: 1, subscriptions: 1);

        _app.Maxio.RevealSubscriptions();
        var listed = (await ListMySubscriptionsAsync(client)).Single();
        using var reconciledResponse = await SubscribeAsync(client);
        var reconciled = await ReadAsync<SubscriptionDto>(reconciledResponse, HttpStatusCode.OK);

        Assert.AreEqual(FakeMaxioHandler.FirstSubscriptionId, listed.Id);
        Assert.AreEqual(listed.Id, reconciled.Id);
        Assert.AreEqual(FakeMaxioHandler.AvailablePlan, reconciled.PlanHandle);
        AssertWrites(customers: 1, subscriptions: 1);
    }

    private HttpClient CreateClient() => _app.CreateClient(new WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri("https://localhost"),
        AllowAutoRedirect = false,
        HandleCookies = false, // The authenticate endpoint also sets an Identity cookie; exercise JWT only.
    });

    private async Task<HttpClient> AuthenticateAsync(string email)
    {
        var password = $"Test1!{Guid.NewGuid():N}";
        using (var scope = _app.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var result = await users.CreateAsync(new ApplicationUser { UserName = email, Email = email }, password);
            Assert.IsTrue(result.Succeeded, string.Join(", ", result.Errors.Select(x => x.Code)));
        }

        using var signInClient = CreateClient();
        using var response = await signInClient.PostAsJsonAsync("/api/authenticate", new { username = email, password });
        var auth = await ReadAsync<AuthenticateResponse>(response, HttpStatusCode.OK);
        Assert.IsTrue(auth.Result && !string.IsNullOrWhiteSpace(auth.Token), "Real authentication should issue a JWT.");

        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.Token);
        return client;
    }

    private static Task<HttpResponseMessage> SubscribeAsync(HttpClient client, string planHandle = FakeMaxioHandler.AvailablePlan) =>
        client.PostAsJsonAsync(SubscribePath, new { planHandle });

    private static async Task<SubscriptionDto[]> ListMySubscriptionsAsync(HttpClient client)
    {
        using var response = await client.GetAsync(MySubscriptionsPath);
        return await ReadAsync<SubscriptionDto[]>(response, HttpStatusCode.OK);
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, HttpStatusCode expectedStatus) where T : class
    {
        Assert.AreEqual(expectedStatus, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<T>() ?? throw new AssertFailedException("Expected a JSON response.");
    }

    private void AssertWrites(int customers, int subscriptions)
    {
        var writes = _app.Maxio.Requests.Where(x => x.Method == HttpMethod.Post).ToArray();
        Assert.AreEqual(customers, writes.Count(x => x.Route == "customers.json"), "Maxio customer writes");
        Assert.AreEqual(subscriptions, writes.Count(x => x.Route == "subscriptions.json"), "Maxio subscription writes");
    }
}
