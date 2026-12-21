using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class CreateSubscriptionEndpointTest
{
    [TestMethod]
    public async Task SubscribesToSpecifiedPlan()
    {
        var (factory, fake) = SubscriptionTestHost.CreateHost();
        using (factory)
        {
            var client = SubscriptionTestHost.CreateAuthenticatedClient(factory);

            var response = await PostAsync(client, new { productHandle = "eshop-pro" });

            Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
            var model = (await response.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>();

            Assert.IsNotNull(model?.Subscription);
            Assert.AreEqual("eshop-pro", model.Subscription.PlanHandle);
            Assert.AreEqual("active", model.Subscription.State);
            Assert.AreEqual(29900, model.Subscription.PlanPriceInCents);
            Assert.AreEqual(299.0m, model.Subscription.PlanPrice);
            Assert.IsNotNull(model.Subscription.NextBillingAt);
            Assert.AreEqual(1, fake.CustomerCount);
            Assert.AreEqual(1, fake.SubscriptionCount);
            Assert.IsTrue(model.Subscription.Reference!.EndsWith("-eshop-pro"),
                $"Reference '{model.Subscription.Reference}' should end with '-eshop-pro'.");
        }
    }

    [TestMethod]
    public async Task RepeatedSubscribeIsIdempotentAndNeverDuplicatesCustomerOrSubscription()
    {
        var (factory, fake) = SubscriptionTestHost.CreateHost();
        using (factory)
        {
            var client = SubscriptionTestHost.CreateAuthenticatedClient(factory);

            var first = await PostAsync(client, new { productHandle = "eshop-pro" });
            var second = await PostAsync(client, new { productHandle = "eshop-pro" });

            Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
            Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);

            var firstModel = (await first.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>();
            var secondModel = (await second.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>();

            Assert.AreEqual(firstModel!.Subscription.Id, secondModel!.Subscription.Id);
            Assert.AreEqual(1, fake.CustomerCount);
            Assert.AreEqual(1, fake.SubscriptionCount);
            Assert.AreEqual(1, fake.CreateSubscriptionCallCount);
        }
    }

    [TestMethod]
    public async Task ConcurrentDoublePostCreatesASingleSubscription()
    {
        var (factory, fake) = SubscriptionTestHost.CreateHost();
        using (factory)
        {
            var client1 = SubscriptionTestHost.CreateAuthenticatedClient(factory);
            var client2 = SubscriptionTestHost.CreateAuthenticatedClient(factory);

            var tasks = new[]
            {
                PostAsync(client1, new { productHandle = "eshop-pro" }),
                PostAsync(client2, new { productHandle = "eshop-pro" })
            };
            var responses = await Task.WhenAll(tasks);

            foreach (var response in responses)
            {
                Assert.IsTrue(
                    response.StatusCode == HttpStatusCode.Created || response.StatusCode == HttpStatusCode.OK,
                    $"Unexpected status code {(int)response.StatusCode}");
            }

            Assert.AreEqual(1, fake.CustomerCount);
            Assert.AreEqual(1, fake.SubscriptionCount);
        }
    }

    [TestMethod]
    public async Task SubscribingToAlternatePlanAddsASecondSubscription()
    {
        var (factory, fake) = SubscriptionTestHost.CreateHost();
        using (factory)
        {
            var client = SubscriptionTestHost.CreateAuthenticatedClient(factory);

            var pro = await PostAsync(client, new { productHandle = "eshop-pro" });
            var basic = await PostAsync(client, new { productHandle = "basic-plan" });

            Assert.AreEqual(HttpStatusCode.Created, pro.StatusCode);
            Assert.AreEqual(HttpStatusCode.Created, basic.StatusCode);
            Assert.AreEqual(1, fake.CustomerCount);
            Assert.AreEqual(2, fake.SubscriptionCount);
        }
    }

    [TestMethod]
    public async Task DefaultsToConfiguredPlanWhenHandleOmitted()
    {
        var (factory, _) = SubscriptionTestHost.CreateHost(configureOptions: options => options.DefaultProductHandle = "basic-plan");
        using (factory)
        {
            var client = SubscriptionTestHost.CreateAuthenticatedClient(factory);

            var response = await PostAsync(client, new { });

            Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
            var model = (await response.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>();
            Assert.AreEqual("basic-plan", model!.Subscription.PlanHandle);
        }
    }

    [TestMethod]
    public async Task DefaultsToOnlyPlanWhenFamilyHasASinglePlan()
    {
        var (factory, _) = SubscriptionTestHost.CreateHost(plans: new[] { SubscriptionTestHost.BasicPlan });
        using (factory)
        {
            var client = SubscriptionTestHost.CreateAuthenticatedClient(factory);

            var response = await PostAsync(client, new { });

            Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
            var model = (await response.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>();
            Assert.AreEqual("basic-plan", model!.Subscription.PlanHandle);
        }
    }

    [TestMethod]
    public async Task ReturnsBadRequestForUnknownPlan()
    {
        var (factory, _) = SubscriptionTestHost.CreateHost();
        using (factory)
        {
            var client = SubscriptionTestHost.CreateAuthenticatedClient(factory);

            var response = await PostAsync(client, new { productHandle = "does-not-exist" });

            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        }
    }

    [TestMethod]
    public async Task ReturnsBadRequestWhenPlanIsAmbiguousAndNotSpecified()
    {
        var (factory, _) = SubscriptionTestHost.CreateHost();
        using (factory)
        {
            var client = SubscriptionTestHost.CreateAuthenticatedClient(factory);

            var response = await PostAsync(client, new { });

            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        }
    }

    [TestMethod]
    public async Task ReturnsUnauthorizedWithoutToken()
    {
        var (factory, _) = SubscriptionTestHost.CreateHost();
        using (factory)
        {
            var client = factory.CreateClient();

            var response = await client.PostAsync("/api/subscriptions",
                new StringContent("{}", Encoding.UTF8, "application/json"));

            Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        }
    }

    private static Task<HttpResponseMessage> PostAsync(HttpClient client, object request)
        => client.PostAsync("/api/subscriptions", new StringContent(request.ToJson(), Encoding.UTF8, "application/json"));
}