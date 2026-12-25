using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointTests
{
    private const string Plans = "/api/subscription-plans";
    private const string MySubscriptions = "/api/my-subscriptions";
    private const string OwnerId = "test-billing-owner";
    private const string OwnerEmail = "owner@example.test";
    private const string OtherEmail = "other@example.test";
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(10);

    [TestMethod]
    public async Task RoutesRequireBearerAuthenticationEvenWithAnIdentityCookie()
    {
        using var factory = new BillingApiFactory();
        using var client = factory.CreateApiClient();
        await AssertAllRoutesUnauthorizedAsync(client);

        SetBearer(client, "not-a-jwt");
        await AssertAllRoutesUnauthorizedAsync(client);

        using var cookieClient = factory.CreateApiClient(handleCookies: true);
        await factory.SignInAsync(cookieClient, OwnerId, OwnerEmail, expectCookie: true);
        await AssertAllRoutesUnauthorizedAsync(cookieClient);
        Assert.AreEqual(0, factory.Maxio.Requests.Count);
    }

    [TestMethod]
    public async Task RoutesRejectAValidTokenWhenItsIdentityUserNoLongerExists()
    {
        using var factory = new BillingApiFactory();
        using var client = factory.CreateApiClient();
        SetBearer(client, await factory.SignInAsync(client, OwnerId, OwnerEmail));

        using (var scope = factory.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var user = await users.FindByIdAsync(OwnerId);
            Assert.IsNotNull(user);
            Assert.IsTrue((await users.DeleteAsync(user!)).Succeeded);
        }

        await AssertAllRoutesUnauthorizedAsync(client);
        Assert.AreEqual(0, factory.Maxio.Requests.Count);
    }

    [TestMethod]
    public async Task PlansUseConfiguredSiteAndFamilyAndOnlyReturnEligibleProducts()
    {
        using var factory = new BillingApiFactory();
        using var client = factory.CreateApiClient();
        SetBearer(client, await factory.SignInAsync(client, OwnerId, OwnerEmail));

        using var response = await client.GetAsync(Plans);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.IsTrue(response.Headers.CacheControl?.NoStore == true);
        var plans = await response.Content.ReadFromJsonAsync<SubscriptionPlan[]>();
        CollectionAssert.AreEqual(new[]
        {
            new SubscriptionPlan(MaxioStub.PlanHandle, MaxioStub.PlanName, MaxioStub.Price, MaxioStub.Currency, 1, "month")
        }, plans);
        CollectionAssert.AreEqual(new[]
        {
            (HttpMethod.Get, $"/override/product_families/handle:{BillingApiFactory.Family}/products.json"),
            (HttpMethod.Get, "/override/site.json")
        }, factory.Maxio.Requests.ToArray());

        using var outsideFamily = await EnrollAsync(client, "outside-family");
        Assert.AreEqual(HttpStatusCode.NotFound, outsideFamily.StatusCode);
        using var requiresCard = await EnrollAsync(client, "requires-card");
        Assert.AreEqual(HttpStatusCode.NotFound, requiresCard.StatusCode);
        Assert.IsFalse(factory.Maxio.Requests.Any(call => call.Method == HttpMethod.Post));
    }

    [TestMethod]
    public async Task FirstEnrollmentIsCreatedRepeatIsReadAndEachShopperOnlySeesTheirOwnSubscription()
    {
        using var factory = new BillingApiFactory();
        using var owner = factory.CreateApiClient();
        using var other = factory.CreateApiClient();
        SetBearer(owner, await factory.SignInAsync(owner, OwnerId, OwnerEmail));
        SetBearer(other, await factory.SignInAsync(other, "test-billing-other", OtherEmail));

        using var first = await EnrollAsync(owner);
        var created = await ReadDetailsAsync(first, HttpStatusCode.Created);
        Assert.AreEqual(new SubscriptionDetails(201, MaxioStub.PlanHandle, MaxioStub.PlanName, MaxioStub.Price,
            MaxioStub.Currency, "active", MaxioStub.PeriodEnd), created);

        using var repeat = await EnrollAsync(owner);
        Assert.AreEqual(created, await ReadDetailsAsync(repeat, HttpStatusCode.OK));
        CollectionAssert.AreEqual(new[] { created }, await ListAsync(owner));
        CollectionAssert.AreEqual(Array.Empty<SubscriptionDetails>(), await ListAsync(other));
        Assert.AreEqual(1, factory.Maxio.Requests.Count(call => call.Method == HttpMethod.Post && call.Path == "/override/customers.json"));
        Assert.AreEqual(1, factory.Maxio.SubscriptionPosts.Count);

        using var otherFirst = await EnrollAsync(other);
        var otherCreated = await ReadDetailsAsync(otherFirst, HttpStatusCode.Created);
        Assert.AreNotEqual(created.Id, otherCreated.Id);
        CollectionAssert.AreEqual(new[] { created }, await ListAsync(owner));
        CollectionAssert.AreEqual(new[] { otherCreated }, await ListAsync(other));

        var posts = factory.Maxio.SubscriptionPosts.ToArray();
        Assert.AreEqual(2, posts.Length);
        Assert.AreEqual(OwnerEmail, posts[0].Customer.Email);
        Assert.AreEqual(OtherEmail, posts[1].Customer.Email);
        Assert.AreNotEqual(posts[0].Customer.Reference, posts[1].Customer.Reference);
        Assert.AreNotEqual(posts[0].Reference, posts[1].Reference);
    }

    [TestMethod]
    public async Task ARepeatWhileTheFirstProviderPostIsInFlightDoesNotSendAnotherPost()
    {
        using var factory = new BillingApiFactory();
        using var client = factory.CreateApiClient();
        SetBearer(client, await factory.SignInAsync(client, OwnerId, OwnerEmail));

        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.Maxio.OnCreateSubscription = async (subscription, ct) =>
        {
            entered.TrySetResult(true);
            await release.Task.WaitAsync(ct);
            return factory.Maxio.Publish(subscription);
        };

        var first = EnrollAsync(client);
        try
        {
            var ready = await Task.WhenAny(entered.Task, first).WaitAsync(WaitLimit);
            Assert.AreSame(entered.Task, ready, "The first request did not reach the Maxio create call.");
            using var inFlightRepeat = await EnrollAsync(client).WaitAsync(WaitLimit);
            Assert.AreEqual(HttpStatusCode.Conflict, inFlightRepeat.StatusCode);
            Assert.AreEqual(1, factory.Maxio.SubscriptionPosts.Count);
        }
        finally
        {
            release.TrySetResult(true);
        }

        using var firstResponse = await first.WaitAsync(WaitLimit);
        var created = await ReadDetailsAsync(firstResponse, HttpStatusCode.Created);
        using var afterCompletion = await EnrollAsync(client);
        Assert.AreEqual(created, await ReadDetailsAsync(afterCompletion, HttpStatusCode.OK));
        Assert.AreEqual(1, factory.Maxio.SubscriptionPosts.Count);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AFailedProviderPostIsNotReplayedEvenBeforeItsSubscriptionBecomesVisible(bool returns422)
    {
        const string providerDetail = "fake private provider error detail";
        using var factory = new BillingApiFactory();
        using var client = factory.CreateApiClient();
        SetBearer(client, await factory.SignInAsync(client, OwnerId, OwnerEmail));
        factory.Maxio.OnCreateSubscription = (_, _) => returns422
            ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.UnprocessableEntity)
            {
                Content = JsonContent.Create(new { errors = new[] { providerDetail } })
            })
            : Task.FromException<HttpResponseMessage>(new HttpRequestException(providerDetail));

        using var failed = await EnrollAsync(client);
        Assert.AreEqual(returns422 ? HttpStatusCode.UnprocessableEntity : HttpStatusCode.Conflict, failed.StatusCode);
        Assert.IsFalse((await failed.Content.ReadAsStringAsync()).Contains(providerDetail, StringComparison.Ordinal));

        using var unresolved = await EnrollAsync(client);
        Assert.AreEqual(HttpStatusCode.Conflict, unresolved.StatusCode);
        var attempted = factory.Maxio.SubscriptionPosts.ToArray().Single();
        CollectionAssert.AreEqual(Array.Empty<SubscriptionDetails>(), await ListAsync(client));

        // The original POST eventually becomes visible at the provider; retry is now a read.
        using var published = factory.Maxio.Publish(attempted with { PeriodEnd = null });
        using var resolved = await EnrollAsync(client);
        var details = await ReadDetailsAsync(resolved, HttpStatusCode.OK);
        Assert.AreEqual(attempted.Id, details.Id);
        Assert.AreEqual(MaxioStub.NextAssessment, details.NextBillingDate);
        Assert.AreEqual(1, factory.Maxio.SubscriptionPosts.Count);
    }

    private static async Task AssertAllRoutesUnauthorizedAsync(HttpClient client)
    {
        using var plans = await client.GetAsync(Plans);
        Assert.AreEqual(HttpStatusCode.Unauthorized, plans.StatusCode, Plans);
        using var enroll = await EnrollAsync(client);
        Assert.AreEqual(HttpStatusCode.Unauthorized, enroll.StatusCode, "/api/subscriptions");
        using var list = await client.GetAsync(MySubscriptions);
        Assert.AreEqual(HttpStatusCode.Unauthorized, list.StatusCode, MySubscriptions);
    }

    private static Task<HttpResponseMessage> EnrollAsync(HttpClient client, string handle = MaxioStub.PlanHandle) =>
        client.PostAsJsonAsync("/api/subscriptions", new { planHandle = handle });

    private static void SetBearer(HttpClient client, string token) =>
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

    private static async Task<SubscriptionDetails> ReadDetailsAsync(HttpResponseMessage response, HttpStatusCode status)
    {
        Assert.AreEqual(status, response.StatusCode);
        Assert.IsTrue(response.Headers.CacheControl?.NoStore == true);
        var body = await response.Content.ReadFromJsonAsync<SubscriptionDetails>();
        Assert.IsNotNull(body);
        return body!;
    }

    private static async Task<SubscriptionDetails[]> ListAsync(HttpClient client)
    {
        using var response = await client.GetAsync(MySubscriptions);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.IsTrue(response.Headers.CacheControl?.NoStore == true);
        var body = await response.Content.ReadFromJsonAsync<SubscriptionDetails[]>();
        Assert.IsNotNull(body);
        return body!;
    }
}
