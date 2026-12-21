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
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.PublicApi.SubscriptionBilling;
using Microsoft.eShopWeb.PublicApi.SubscriptionBilling.Maxio;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionBilling;

[TestClass]
public class SubscriptionFlowTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [TestMethod]
    public async Task PlansEndpointRequiresJwt()
    {
        using var factory = CreateFactory(new FakeMaxioClient());
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost/") });

        var response = await client.GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscribeIsIdempotentAndAppearsInMySubscriptions()
    {
        var fake = new FakeMaxioClient();
        using var factory = CreateFactory(fake);
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost/") });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", ApiTokenHelper.GetNormalUserToken());

        var plansBody = await client.GetStringAsync("api/subscription-plans");
        var plans = JsonSerializer.Deserialize<ListSubscriptionPlansResponse>(plansBody, JsonOptions)!;
        Assert.IsTrue(plans.SubscriptionPlans.Any(plan => plan.Handle == "eshop-pro"));

        var first = await PostSubscribe(client, "eshop-pro");
        var second = await PostSubscribe(client, "eshop-pro");
        Assert.AreEqual(HttpStatusCode.OK, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);

        var firstSubscription = ReadSubscription(await first.Content.ReadAsStringAsync());
        var secondSubscription = ReadSubscription(await second.Content.ReadAsStringAsync());
        Assert.AreEqual(firstSubscription.Id, secondSubscription.Id);
        Assert.AreEqual("active", firstSubscription.State);
        Assert.AreEqual("eshop-pro", firstSubscription.PlanHandle);
        Assert.AreEqual(29900, firstSubscription.PriceInCents);
        Assert.IsNotNull(firstSubscription.NextBillingDate);

        // A double-click must not enroll the shopper twice.
        Assert.AreEqual(1, fake.CustomerCreates);
        Assert.AreEqual(1, fake.SubscriptionCreates);

        var mineBody = await client.GetStringAsync("api/my-subscriptions");
        var mine = JsonSerializer.Deserialize<ListMySubscriptionsResponse>(mineBody, JsonOptions)!;
        Assert.AreEqual(1, mine.Subscriptions.Count);
        Assert.AreEqual(firstSubscription.Id, mine.Subscriptions[0].Id);
    }

    [TestMethod]
    public async Task UnknownPlanIsRejectedBeforeAnyMaxioMutation()
    {
        var fake = new FakeMaxioClient();
        using var factory = CreateFactory(fake);
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost/") });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", ApiTokenHelper.GetNormalUserToken());

        var response = await PostSubscribe(client, "not-a-plan");

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.AreEqual(0, fake.CustomerCreates);
        Assert.AreEqual(0, fake.SubscriptionCreates);
    }

    private static Task<HttpResponseMessage> PostSubscribe(HttpClient client, string planHandle) =>
        client.PostAsync("api/subscriptions", new StringContent(
            $"{{\"planHandle\":\"{planHandle}\"}}", Encoding.UTF8, "application/json"));

    private static SubscriptionDto ReadSubscription(string body) =>
        JsonSerializer.Deserialize<CreateSubscriptionResponse>(body, JsonOptions)!.Subscription!;

    private static WebApplicationFactory<Program> CreateFactory(FakeMaxioClient fake) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IMaxioClient>();
                services.AddSingleton<IMaxioClient>(fake);
            }));

    private sealed class FakeMaxioClient : IMaxioClient
    {
        private readonly List<MaxioSubscription> _subscriptions = new();
        private MaxioCustomer? _customer;

        public int CustomerCreates { get; private set; }
        public int SubscriptionCreates { get; private set; }

        public Task<IReadOnlyList<MaxioProduct>> ListProductsInFamilyAsync(string familyHandle, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<MaxioProduct>>(new List<MaxioProduct>
            {
                new() { Id = 1, Handle = "eshop-pro", Name = "Pro Plan", PriceInCents = 29900, Interval = 1, IntervalUnit = "month" },
                new() { Id = 2, Handle = "basic-plan", Name = "Basic Plan", PriceInCents = 2900, Interval = 1, IntervalUnit = "month" }
            });

        public Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken) =>
            Task.FromResult(_customer is not null && _customer.Reference == reference ? _customer : null);

        public Task<MaxioCustomer> CreateCustomerAsync(MaxioCreateCustomer customer, CancellationToken cancellationToken)
        {
            CustomerCreates++;
            _customer = new MaxioCustomer
            {
                Id = 42,
                Reference = customer.Reference,
                Email = customer.Email,
                FirstName = customer.FirstName,
                LastName = customer.LastName
            };
            return Task.FromResult(_customer);
        }

        public Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken) =>
            Task.FromResult(_subscriptions.FirstOrDefault(subscription => subscription.Reference == reference));

        public Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<MaxioSubscription>>(
                _subscriptions.Where(subscription => subscription.Customer?.Id == customerId).ToList());

        public Task<MaxioSubscription> CreateSubscriptionAsync(MaxioCreateSubscription subscription, CancellationToken cancellationToken)
        {
            SubscriptionCreates++;
            var created = new MaxioSubscription
            {
                Id = 100 + _subscriptions.Count,
                State = "active",
                Reference = subscription.Reference,
                ProductPriceInCents = 29900,
                CurrentPeriodEndsAt = "2027-01-21T00:00:00+00:00",
                NextAssessmentAt = "2027-01-21T00:00:00+00:00",
                Product = new MaxioProduct
                {
                    Id = 1,
                    Handle = subscription.ProductHandle,
                    Name = "Pro Plan",
                    PriceInCents = 29900
                },
                Customer = _customer
            };
            _subscriptions.Add(created);
            return Task.FromResult(created);
        }
    }
}
