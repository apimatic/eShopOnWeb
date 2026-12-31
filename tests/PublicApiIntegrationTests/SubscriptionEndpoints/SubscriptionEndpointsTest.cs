using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private readonly FakeBilling _billing = new();

    /// <summary>A host that never talks to Maxio.</summary>
    private HttpClient NewClient(string? token = null)
    {
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddSingleton<IBillingGateway>(_billing)));
        // HTTPS from the start: a redirect from HTTP would drop the Authorization header.
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost")
        });
        if (token is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        return client;
    }

    /// <summary>Signs in through the API, as a shopper's client would.</summary>
    private static async Task<string> SignInAsync(HttpClient client)
    {
        var response = await client.PostAsync("api/authenticate",
            Json("""{"username":"demouser@microsoft.com","password":"Pass@word1"}"""));
        response.EnsureSuccessStatusCode();

        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return body.RootElement.GetProperty("token").GetString()!;
    }

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    [TestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("GET", "api/my-subscriptions")]
    [DataRow("POST", "api/subscriptions")]
    public async Task RequiresAToken(string method, string path)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (method == "POST") request.Content = Json("""{"planHandle":"pro"}""");

        var response = await NewClient().SendAsync(request);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscribesOnceAndShowsItInTheAccount()
    {
        var client = NewClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await SignInAsync(client));

        var first = await client.PostAsync("api/subscriptions", Json("""{"planHandle":"pro"}"""));
        var second = await client.PostAsync("api/subscriptions", Json("""{"planHandle":"pro"}"""));

        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        var created = (await first.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>()!;
        var repeated = (await second.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>()!;
        Assert.IsFalse(created.AlreadySubscribed);
        Assert.IsTrue(repeated.AlreadySubscribed);
        Assert.AreEqual(299.00m, created.Subscription.Price);
        Assert.AreEqual("active", created.Subscription.State);
        Assert.IsNotNull(created.Subscription.NextBillingAt);

        var mine = (await client.GetStringAsync("api/my-subscriptions")).FromJson<ListMySubscriptionsResponse>()!;
        Assert.AreEqual(created.Subscription.Id, mine.Subscriptions.Single().Id);
        Assert.AreEqual("eshoponweb:demouser@microsoft.com", _billing.CustomerReference);
    }

    [TestMethod]
    [DataRow("""{}""", HttpStatusCode.BadRequest)]
    [DataRow("""{"planHandle":" "}""", HttpStatusCode.BadRequest)]
    [DataRow("""{"planHandle":"unknown"}""", HttpStatusCode.NotFound)]
    public async Task RejectsABadPlan(string body, HttpStatusCode expected)
    {
        var client = NewClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await SignInAsync(client));

        var response = await client.PostAsync("api/subscriptions", Json(body));

        Assert.AreEqual(expected, response.StatusCode);
    }

    private class FakeBilling : IBillingGateway
    {
        private readonly List<CustomerSubscription> _subscriptions = new();

        public string? CustomerReference { get; private set; }

        public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<SubscriptionPlan>>(
                new[] { new SubscriptionPlan("pro", "Pro", null, 29900, 1, "month", false) });

        public Task<BillingCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
            => Task.FromResult(CustomerReference == reference ? new BillingCustomer(1, reference) : null);

        public Task<BillingCustomer> CreateCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken = default)
        {
            CustomerReference = subscriber.Reference;
            return Task.FromResult(new BillingCustomer(1, subscriber.Reference));
        }

        public Task<IReadOnlyList<CustomerSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<CustomerSubscription>>(_subscriptions.ToList());

        public Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string reference, CancellationToken cancellationToken = default)
        {
            var subscription = new CustomerSubscription(10, reference, "active", planHandle, "Pro", 29900, "USD", 1, "month",
                DateTimeOffset.UtcNow.AddMonths(1), DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null, false, "remittance");
            _subscriptions.Add(subscription);
            return Task.FromResult(subscription);
        }
    }
}
