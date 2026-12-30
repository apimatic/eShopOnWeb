using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionTests
{
    private static WebApplicationFactory<Program> Host(BillingHandler handler) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(web => web.ConfigureServices(services =>
        {
            var database = System.Guid.NewGuid().ToString();
            services.RemoveAll<DbContextOptions<AppIdentityDbContext>>();
            services.AddDbContext<AppIdentityDbContext>(options => options.UseInMemoryDatabase(database));
            services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => handler);
        }));

    private static HttpClient Shopper(WebApplicationFactory<Program> host)
    {
        var client = host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new("https://localhost") });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        return client;
    }

    private static Task<HttpResponseMessage> Subscribe(HttpClient client) =>
        client.PostAsJsonAsync("/api/subscriptions", new { productHandle = "example" });

    [TestMethod]
    public async Task AllRoutesRequireBearerToken()
    {
        var handler = new BillingHandler();
        using var host = Host(handler);
        using var client = Shopper(host);
        client.DefaultRequestHeaders.Authorization = null;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Subscribe(client)).StatusCode);
        Assert.IsTrue(handler.Requests.IsEmpty);
    }

    [TestMethod]
    public async Task UsesOverrideRetriesReadsAndChecksEveryPageBeforeWriting()
    {
        var handler = new BillingHandler { FailFirstRead = true, ExtraPage = true };
        using var host = Host(handler);
        using var client = Shopper(host);
        var catalog = await client.GetFromJsonAsync<SubscriptionPlansResponse>("/api/subscription-plans");
        var plan = catalog!.Plans.Single();
        Assert.AreEqual("example", plan.ProductHandle);
        Assert.AreEqual(1234L, plan.PriceInCents);
        Assert.AreEqual(3, handler.Requests.Count);
        foreach (var body in new object[] { new { productHandle = "hidden" }, new { productHandle = " " },
            new { productHandle = "example", userId = "not-mine" } })
        {
            var response = await client.PostAsJsonAsync("/api/subscriptions", body);
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        }
        Assert.IsTrue(handler.Customers.IsEmpty);
        Assert.IsTrue(handler.Enrollments.IsEmpty);
    }

    [TestMethod]
    public async Task DoubleClickCreatesOneEnrollmentAndReadsCurrentStateForOnlyItsOwner()
    {
        var handler = new BillingHandler { PendingFirstRead = true };
        using var host = Host(handler);
        using var client = Shopper(host);
        var results = await Task.WhenAll(Subscribe(client), Subscribe(client), Subscribe(client));
        Assert.AreEqual(1, results.Count(r => r.StatusCode == HttpStatusCode.Created));
        foreach (var response in results)
        {
            response.EnsureSuccessStatusCode();
            var subscription = await response.Content.ReadFromJsonAsync<SubscriptionDetails>();
            Assert.AreEqual("active", subscription!.State);
            Assert.AreEqual(1111L, subscription.Plan.PriceInCents);
            Assert.AreEqual(2030, subscription.NextBillingDate!.Value.Year);
        }

        Assert.AreEqual(HttpStatusCode.OK, (await Subscribe(client)).StatusCode);
        var customer = handler.Customers.Single();
        Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
        var enrollment = handler.Enrollments.Single();
        Assert.AreEqual(42, enrollment.GetProperty("customer_id").GetInt32());
        Assert.AreEqual("example", enrollment.GetProperty("product_handle").GetString());
        Assert.AreEqual("remittance", enrollment.GetProperty("payment_collection_method").GetString());

        handler.State = "past_due";
        var mine = await client.GetFromJsonAsync<MySubscriptionsResponse>("/api/my-subscriptions");
        Assert.AreEqual("past_due", mine!.Subscriptions.Single().State);
        client.DefaultRequestHeaders.Authorization = new("Bearer", ApiTokenHelper.GetAdminUserToken());
        var other = await client.GetFromJsonAsync<MySubscriptionsResponse>("/api/my-subscriptions");
        Assert.AreEqual(0, other!.Subscriptions.Count);
    }

    [TestMethod]
    public async Task ReconcilesLostCustomerAndSubscriptionResponsesWithoutResending()
    {
        var handler = new BillingHandler { DropCustomerResponse = true, DropEnrollmentResponse = true };
        using var host = Host(handler);
        using var client = Shopper(host);
        var response = await Subscribe(client);
        response.EnsureSuccessStatusCode();
        Assert.AreEqual(81, (await response.Content.ReadFromJsonAsync<SubscriptionDetails>())!.Id);
        Assert.AreEqual(1, handler.Customers.Count);
        Assert.AreEqual(1, handler.Enrollments.Count);
    }

    [TestMethod]
    public async Task UnconfirmedWriteRemainsReserved()
    {
        var handler = new BillingHandler { LoseWrite = true };
        using var host = Host(handler);
        using var client = Shopper(host);
        Assert.AreEqual(HttpStatusCode.Conflict, (await Subscribe(client)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Conflict, (await Subscribe(client)).StatusCode);
        Assert.AreEqual(1, handler.Enrollments.Count);
    }

    [TestMethod]
    public async Task RejectionIsSanitizedAndReleasesTheClaim()
    {
        var handler = new BillingHandler { RejectEnrollment = true };
        using var host = Host(handler);
        using var client = Shopper(host);
        var response = await Subscribe(client);
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("private"));
        handler.RejectEnrollment = false;
        Assert.AreEqual(HttpStatusCode.Created, (await Subscribe(client)).StatusCode);
        Assert.AreEqual(1, handler.Customers.Count);
    }

    [TestMethod]
    public async Task MalformedCustomerIsNotAMiss()
    {
        var handler = new BillingHandler { MalformedLookup = true };
        using var host = Host(handler);
        using var client = Shopper(host);
        Assert.AreEqual(HttpStatusCode.BadGateway, (await Subscribe(client)).StatusCode);
        Assert.IsTrue(handler.Customers.IsEmpty);
        Assert.IsTrue(handler.Enrollments.IsEmpty);
    }
}
