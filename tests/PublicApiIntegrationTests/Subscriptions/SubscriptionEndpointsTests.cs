using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.Subscriptions;

[TestClass]
public class SubscriptionEndpointsTests
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);

    [TestMethod]
    public async Task SubscriptionEndpointsRejectAnonymousRequests()
    {
        using var factory = new SubscriptionApiFactory();
        using var client = factory.NewClient();
        using var plans = await client.GetAsync("/api/subscription-plans");
        using var subscribe = await client.PostAsJsonAsync("/api/subscriptions", new { productHandle = FakeMaxioClient.Basic.Handle });
        using var mine = await client.GetAsync("/api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.Unauthorized, plans.StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, subscribe.StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, mine.StatusCode);
        Assert.AreEqual(0, factory.Maxio.Customers.Count);
        Assert.AreEqual(0, factory.Maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task AuthenticatedUserCanListPlansAndSubscribe()
    {
        using var factory = new SubscriptionApiFactory();
        using var client = factory.NewClient(ApiTokenHelper.GetNormalUserToken());

        using var plans = await client.GetAsync("/api/subscription-plans");
        using var plansJson = await ReadSuccessJson(plans);
        Assert.IsTrue(ContainsProduct(plansJson.RootElement, FakeMaxioClient.Basic.Handle!, FakeMaxioClient.Basic.Name!));
        Assert.IsTrue(ContainsProduct(plansJson.RootElement, FakeMaxioClient.Premium.Handle!, FakeMaxioClient.Premium.Name!));

        using var subscribe = await client.PostAsJsonAsync("/api/subscriptions", new { productHandle = FakeMaxioClient.Basic.Handle });
        using var subscribeJson = await ReadSuccessJson(subscribe);
        Assert.IsTrue(ContainsProduct(subscribeJson.RootElement, FakeMaxioClient.Basic.Handle!, FakeMaxioClient.Basic.Name!));
        Assert.AreEqual(1, factory.Maxio.Customers.Count);
        Assert.AreEqual(1, factory.Maxio.Subscriptions.Count);
        Assert.AreEqual(FakeMaxioClient.Basic.Handle, factory.Maxio.Subscriptions.Single().Product?.Handle);
        Assert.AreEqual(factory.Maxio.Customers.Single().Id, factory.Maxio.Subscriptions.Single().Customer?.Id);

        using var mine = await client.GetAsync("/api/my-subscriptions");
        using var mineJson = await ReadSuccessJson(mine);
        Assert.IsTrue(ContainsProduct(mineJson.RootElement, FakeMaxioClient.Basic.Handle!, FakeMaxioClient.Basic.Name!));
    }

    [TestMethod]
    public async Task RepeatedSubscribeDoesNotCreateAnotherCustomerOrSubscription()
    {
        using var factory = new SubscriptionApiFactory();
        using var client = factory.NewClient(ApiTokenHelper.GetNormalUserToken());

        using var first = await client.PostAsJsonAsync("/api/subscriptions", new { productHandle = FakeMaxioClient.Basic.Handle });
        using var firstJson = await ReadSuccessJson(first);
        using var second = await client.PostAsJsonAsync("/api/subscriptions", new { productHandle = FakeMaxioClient.Basic.Handle });
        using var secondJson = await ReadSuccessJson(second);

        Assert.AreEqual(1, factory.Maxio.Customers.Count);
        Assert.AreEqual(1, factory.Maxio.Subscriptions.Count);
        using var mine = await client.GetAsync("/api/my-subscriptions");
        using var mineJson = await ReadSuccessJson(mine);
        Assert.IsTrue(ContainsProduct(mineJson.RootElement, FakeMaxioClient.Basic.Handle!, FakeMaxioClient.Basic.Name!));
    }

    [TestMethod]
    public async Task LostCreateResponseReconcilesTheAcceptedSubscriptionWithoutCreatingAgain()
    {
        using var factory = new SubscriptionApiFactory();
        factory.Maxio.SubscriptionResponseLoss = CreateResponseLoss.Accepted;
        using var client = factory.NewClient(ApiTokenHelper.GetNormalUserToken());

        using var first = await client.PostAsJsonAsync("/api/subscriptions", new { productHandle = FakeMaxioClient.Basic.Handle });
        Assert.AreEqual(HttpStatusCode.BadGateway, first.StatusCode);
        Assert.AreEqual(1, factory.Maxio.SubscriptionCreateAttempts);
        Assert.AreEqual(1, factory.Maxio.Subscriptions.Count);
        var acceptedId = factory.Maxio.Subscriptions.Single().Id;

        using var second = await client.PostAsJsonAsync("/api/subscriptions", new { productHandle = FakeMaxioClient.Basic.Handle });
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        var reconciled = await second.Content.ReadFromJsonAsync<SubscriptionView>();
        Assert.IsNotNull(reconciled);
        Assert.AreEqual(acceptedId, reconciled.Id);
        Assert.AreEqual(FakeMaxioClient.Basic.Handle, reconciled.ProductHandle);
        Assert.AreEqual(1, factory.Maxio.SubscriptionCreateAttempts);
        Assert.AreEqual(1, factory.Maxio.Customers.Count);
        Assert.AreEqual(1, factory.Maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task LostCreateResponseWithoutDiscoverableSubscriptionRemainsPendingWithoutCreatingAgain()
    {
        using var factory = new SubscriptionApiFactory();
        factory.Maxio.SubscriptionResponseLoss = CreateResponseLoss.NotDiscoverable;
        using var client = factory.NewClient(ApiTokenHelper.GetNormalUserToken());

        using var first = await client.PostAsJsonAsync("/api/subscriptions", new { productHandle = FakeMaxioClient.Basic.Handle });
        Assert.AreEqual(HttpStatusCode.BadGateway, first.StatusCode);
        Assert.AreEqual(1, factory.Maxio.SubscriptionCreateAttempts);
        Assert.AreEqual(0, factory.Maxio.Subscriptions.Count);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var retry = await client.PostAsJsonAsync("/api/subscriptions", new { productHandle = FakeMaxioClient.Basic.Handle });
            Assert.AreEqual(HttpStatusCode.Accepted, retry.StatusCode);
            using var json = await ReadSuccessJson(retry);
            Assert.AreEqual("pending", json.RootElement.GetProperty("status").GetString());
            Assert.AreEqual(1, factory.Maxio.SubscriptionCreateAttempts);
        }
        Assert.AreEqual(1, factory.Maxio.Customers.Count);
        Assert.AreEqual(0, factory.Maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task ConcurrentSubscribeDoesNotCreateAnotherCustomerOrSubscription()
    {
        using var factory = new SubscriptionApiFactory();
        factory.Maxio.PauseCustomerCreation = true;
        using var client = factory.NewClient(ApiTokenHelper.GetNormalUserToken());

        var first = client.PostAsJsonAsync("/api/subscriptions", new { productHandle = FakeMaxioClient.Basic.Handle });
        Task<HttpResponseMessage>? second = null;
        try
        {
            // Hold the first create while the second request enters the server pipeline.
            await factory.Maxio.CustomerCreateEntered.WaitAsync(RequestTimeout);
            second = client.PostAsJsonAsync("/api/subscriptions", new { productHandle = FakeMaxioClient.Basic.Handle });
            await factory.SecondSubscribeRequestEntered.WaitAsync(RequestTimeout);
            // Give the second request an opportunity to reach a service-level lock or fake call.
            await Task.Delay(200);
        }
        finally
        {
            factory.Maxio.ReleaseCustomerCreation();
        }

        var responses = await Task.WhenAll(first, second!).WaitAsync(RequestTimeout);
        using var firstResponse = responses[0];
        using var secondResponse = responses[1];
        using var firstJson = await ReadSuccessJson(firstResponse);
        using var secondJson = await ReadSuccessJson(secondResponse);
        Assert.AreEqual(1, factory.Maxio.Customers.Count);
        Assert.AreEqual(1, factory.Maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task SubscriptionsAreIsolatedBetweenUsers()
    {
        using var factory = new SubscriptionApiFactory();
        using var normal = factory.NewClient(ApiTokenHelper.GetNormalUserToken());
        using var admin = factory.NewClient(ApiTokenHelper.GetAdminUserToken());

        using var first = await normal.PostAsJsonAsync("/api/subscriptions", new { productHandle = FakeMaxioClient.Basic.Handle });
        using var firstJson = await ReadSuccessJson(first);
        using var otherBefore = await admin.GetAsync("/api/my-subscriptions");
        using var otherBeforeJson = await ReadSuccessJson(otherBefore);
        Assert.IsFalse(ContainsProduct(otherBeforeJson.RootElement, FakeMaxioClient.Basic.Handle!, FakeMaxioClient.Basic.Name!));

        using var second = await admin.PostAsJsonAsync("/api/subscriptions", new { productHandle = FakeMaxioClient.Premium.Handle });
        using var secondJson = await ReadSuccessJson(second);
        Assert.AreEqual(2, factory.Maxio.Customers.Count);
        Assert.AreEqual(2, factory.Maxio.Subscriptions.Count);
        Assert.AreNotEqual(factory.Maxio.Subscriptions[0].Customer?.Id, factory.Maxio.Subscriptions[1].Customer?.Id);

        using (var scope = factory.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var normalUser = await users.FindByNameAsync("demouser@microsoft.com");
            var adminUser = await users.FindByNameAsync("admin@microsoft.com");
            Assert.IsNotNull(normalUser);
            Assert.IsNotNull(adminUser);
            var enrollments = await scope.ServiceProvider.GetRequiredService<CatalogContext>()
                .SubscriptionEnrollments.ToListAsync();
            Assert.AreEqual(normalUser.Id, enrollments.Single(e => e.ProductHandle == FakeMaxioClient.Basic.Handle).UserId);
            Assert.AreEqual(adminUser.Id, enrollments.Single(e => e.ProductHandle == FakeMaxioClient.Premium.Handle).UserId);
        }

        using var normalMine = await normal.GetAsync("/api/my-subscriptions");
        using var normalJson = await ReadSuccessJson(normalMine);
        using var adminMine = await admin.GetAsync("/api/my-subscriptions");
        using var adminJson = await ReadSuccessJson(adminMine);
        Assert.IsTrue(ContainsProduct(normalJson.RootElement, FakeMaxioClient.Basic.Handle!, FakeMaxioClient.Basic.Name!));
        Assert.IsFalse(ContainsProduct(normalJson.RootElement, FakeMaxioClient.Premium.Handle!, FakeMaxioClient.Premium.Name!));
        Assert.IsTrue(ContainsProduct(adminJson.RootElement, FakeMaxioClient.Premium.Handle!, FakeMaxioClient.Premium.Name!));
        Assert.IsFalse(ContainsProduct(adminJson.RootElement, FakeMaxioClient.Basic.Handle!, FakeMaxioClient.Basic.Name!));
    }

    private static async Task<JsonDocument> ReadSuccessJson(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.IsTrue(response.IsSuccessStatusCode, $"Expected success, got {(int)response.StatusCode}: {body}");
        Assert.IsTrue(response.Content.Headers.ContentType?.MediaType?.Contains("json", StringComparison.OrdinalIgnoreCase) == true,
            $"Expected JSON, got {response.Content.Headers.ContentType}");
        return JsonDocument.Parse(body);
    }

    // Find a product's handle or name without assuming the response's envelope or field names.
    private static bool ContainsProduct(JsonElement json, string handle, string name) => json.ValueKind switch
    {
        JsonValueKind.String => string.Equals(json.GetString(), handle, StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(json.GetString(), name, StringComparison.OrdinalIgnoreCase),
        JsonValueKind.Array => json.EnumerateArray().Any(value => ContainsProduct(value, handle, name)),
        JsonValueKind.Object => json.EnumerateObject().Any(property => ContainsProduct(property.Value, handle, name)),
        _ => false
    };
}
