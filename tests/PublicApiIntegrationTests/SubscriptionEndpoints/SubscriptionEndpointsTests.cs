using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTests
{
    private const string PlansJson = """
        [
          {
            "product": {
              "id": 7126957,
              "handle": "eshop-pro",
              "name": "Pro Plan",
              "description": "Pro subscription",
              "price_in_cents": 29900,
              "interval": 1,
              "interval_unit": "month",
              "product_price_point_id": 9001,
              "product_price_point_handle": "pro-default",
              "default_product_price_point_id": 9001
            }
          },
          {
            "product": {
              "id": 7126958,
              "handle": "basic-plan",
              "name": "Basic Plan",
              "description": "Basic subscription",
              "price_in_cents": 2900,
              "interval": 1,
              "interval_unit": "month",
              "product_price_point_id": 9002,
              "product_price_point_handle": "basic-default",
              "default_product_price_point_id": 9002
            }
          }
        ]
        """;

    private const string SubscriptionJson = """
        {
          "subscription": {
            "id": 555,
            "state": "active",
            "product_price_in_cents": 29900,
            "next_assessment_at": "2026-02-01T00:00:00Z",
            "current_period_ends_at": "2026-02-01T00:00:00Z",
            "reference": "eshop-reference",
            "product_price_point_id": 9001,
            "product": {
              "id": 7126957,
              "handle": "eshop-pro",
              "name": "Pro Plan",
              "price_in_cents": 29900
            }
          }
        }
        """;

    [TestMethod]
    public async Task ListsPlansForAuthenticatedUser()
    {
        var handler = new StubHttpMessageHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath.Contains("/product_families/") && request.RequestUri.AbsolutePath.EndsWith("/products.json"))
            {
                return MaxioTestHost.Json(HttpStatusCode.OK, PlansJson);
            }

            throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        });

        using var factory = MaxioTestHost.Create(handler);
        var client = factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());

        var response = await client.GetAsync("/api/subscription-plans");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var model = (await response.Content.ReadAsStringAsync()).FromJson<ListSubscriptionPlansResponse>();
        Assert.IsNotNull(model);
        Assert.AreEqual(2, model.Plans.Count);
        Assert.AreEqual("eshop-pro", model.Plans[0].Handle);
        Assert.AreEqual(29900, model.Plans[0].PriceInCents);
        Assert.AreEqual(299m, model.Plans[0].Price);
        Assert.AreEqual("month", model.Plans[0].IntervalUnit);
        Assert.AreEqual("basic-plan", model.Plans[1].Handle);
        Assert.IsFalse(model.IsTruncated);
    }

    [TestMethod]
    public async Task SubscriptionEndpointsRequireAuthentication()
    {
        var handler = new StubHttpMessageHandler(_ => throw new InvalidOperationException("Should not be called"));
        using var factory = MaxioTestHost.Create(handler);
        var client = factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/my-subscriptions")).StatusCode);
        var content = new StringContent("""{"planHandle":"eshop-pro"}""", Encoding.UTF8, "application/json");
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsync("/api/subscriptions", content)).StatusCode);
    }

    [TestMethod]
    public async Task SubscribesAndReturnsConfirmation()
    {
        var handler = new StubHttpMessageHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.Contains("/product_families/") && path.EndsWith("/products.json"))
            {
                return MaxioTestHost.Json(HttpStatusCode.OK, PlansJson);
            }

            if (request.Method == HttpMethod.Get && path.EndsWith("/customers/lookup.json"))
            {
                return MaxioTestHost.NotFound();
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/customers.json"))
            {
                return MaxioTestHost.Json(HttpStatusCode.Created, """
                    {
                      "customer": {
                        "id": 101,
                        "reference": "demouser@microsoft.com",
                        "email": "demouser@microsoft.com",
                        "first_name": "demouser",
                        "last_name": "Customer"
                      }
                    }
                    """);
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/subscriptions.json"))
            {
                return MaxioTestHost.Json(HttpStatusCode.Created, SubscriptionJson);
            }

            throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        });

        using var factory = MaxioTestHost.Create(handler);
        var client = factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());

        var content = new StringContent("""{"planHandle":"eshop-pro"}""", Encoding.UTF8, "application/json");
        var response = await client.PostAsync("/api/subscriptions", content);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);

        var model = (await response.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>();
        Assert.IsNotNull(model);
        Assert.AreEqual(555, model.Subscription.SubscriptionId);
        Assert.AreEqual(101, model.Subscription.CustomerId);
        Assert.AreEqual("eshop-pro", model.Subscription.PlanHandle);
        Assert.AreEqual(29900, model.Subscription.PriceInCents);
        Assert.AreEqual("active", model.Subscription.State);
        Assert.IsNotNull(model.Subscription.NextBillingDate);

        var customerPosts = handler.Requests.Count(r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath.EndsWith("/customers.json"));
        var subscriptionPosts = handler.Requests.Count(r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath.EndsWith("/subscriptions.json"));
        Assert.AreEqual(1, customerPosts);
        Assert.AreEqual(1, subscriptionPosts);

        var customerBody = handler.Bodies[handler.Requests.FindIndex(r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath.EndsWith("/customers.json"))];
        Assert.IsNotNull(customerBody);
        using (var customerDoc = JsonDocument.Parse(customerBody))
        {
            var customer = customerDoc.RootElement.GetProperty("customer");
            Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("reference").GetString());
            Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
            Assert.AreEqual("demouser", customer.GetProperty("first_name").GetString());
        }

        var subscriptionBody = handler.Bodies[handler.Requests.FindIndex(r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath.EndsWith("/subscriptions.json"))];
        Assert.IsNotNull(subscriptionBody);
        using (var subscriptionDoc = JsonDocument.Parse(subscriptionBody))
        {
            var subscription = subscriptionDoc.RootElement.GetProperty("subscription");
            Assert.AreEqual("eshop-pro", subscription.GetProperty("product_handle").GetString());
            Assert.AreEqual(101, subscription.GetProperty("customer_id").GetInt32());
            Assert.AreEqual("remittance", subscription.GetProperty("payment_collection_method").GetString());
            Assert.IsTrue(subscription.GetProperty("reference").GetString()!.StartsWith("eshop-"));
        }
    }

    [TestMethod]
    public async Task RepeatSubscribeReturnsExistingWithoutDuplicateProviderWrites()
    {
        var handler = new StubHttpMessageHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.Contains("/product_families/") && path.EndsWith("/products.json"))
            {
                return MaxioTestHost.Json(HttpStatusCode.OK, PlansJson);
            }

            if (request.Method == HttpMethod.Get && path.EndsWith("/customers/lookup.json"))
            {
                return MaxioTestHost.NotFound();
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/customers.json"))
            {
                return MaxioTestHost.Json(HttpStatusCode.Created, """{"customer":{"id":101,"reference":"demouser@microsoft.com","email":"demouser@microsoft.com"}}""");
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/subscriptions.json"))
            {
                return MaxioTestHost.Json(HttpStatusCode.Created, SubscriptionJson);
            }

            throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        });

        using var factory = MaxioTestHost.Create(handler);
        var client = factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());

        var first = await client.PostAsync("/api/subscriptions", new StringContent("""{"planHandle":"eshop-pro"}""", Encoding.UTF8, "application/json"));
        Assert.AreEqual(HttpStatusCode.OK, first.StatusCode);
        var firstModel = (await first.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>();

        var second = await client.PostAsync("/api/subscriptions", new StringContent("""{"planHandle":"eshop-pro"}""", Encoding.UTF8, "application/json"));
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        var secondModel = (await second.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>();

        Assert.AreEqual(firstModel!.Subscription.SubscriptionId, secondModel!.Subscription.SubscriptionId);
        Assert.AreEqual(1, handler.Requests.Count(r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath.EndsWith("/customers.json")));
        Assert.AreEqual(1, handler.Requests.Count(r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath.EndsWith("/subscriptions.json")));
    }

    [TestMethod]
    public async Task RejectsUnknownPlanWithoutProviderWrites()
    {
        var handler = new StubHttpMessageHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.Contains("/product_families/") && path.EndsWith("/products.json"))
            {
                return MaxioTestHost.Json(HttpStatusCode.OK, PlansJson);
            }

            throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        });

        using var factory = MaxioTestHost.Create(handler);
        var client = factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());

        var response = await client.PostAsync("/api/subscriptions", new StringContent("""{"planHandle":"does-not-exist"}""", Encoding.UTF8, "application/json"));
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.AreEqual(0, handler.Requests.Count(r => r.Method == HttpMethod.Post));
    }

    [TestMethod]
    public async Task ListsMySubscriptionsLiveFromProvider()
    {
        var handler = new StubHttpMessageHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path.EndsWith("/customers/lookup.json"))
            {
                return MaxioTestHost.Json(HttpStatusCode.OK, """{"customer":{"id":101,"reference":"demouser@microsoft.com"}}""");
            }

            if (request.Method == HttpMethod.Get && path.EndsWith("/customers/101/subscriptions.json"))
            {
                return MaxioTestHost.Json(HttpStatusCode.OK, "[" + SubscriptionJson + "]");
            }

            throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        });

        using var factory = MaxioTestHost.Create(handler);
        var client = factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());

        var response = await client.GetAsync("/api/my-subscriptions");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var model = (await response.Content.ReadAsStringAsync()).FromJson<ListMySubscriptionsResponse>();
        Assert.IsNotNull(model);
        Assert.AreEqual(1, model.Subscriptions.Count);
        Assert.AreEqual(555, model.Subscriptions[0].SubscriptionId);
        Assert.AreEqual("eshop-pro", model.Subscriptions[0].PlanHandle);
        Assert.AreEqual(29900, model.Subscriptions[0].PriceInCents);
        Assert.AreEqual("active", model.Subscriptions[0].State);
        Assert.IsNotNull(model.Subscriptions[0].NextBillingDate);
    }

    [TestMethod]
    public async Task ListsNoSubscriptionsWhenCustomerDoesNotExist()
    {
        var handler = new StubHttpMessageHandler(request =>
        {
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.EndsWith("/customers/lookup.json"))
            {
                return MaxioTestHost.NotFound();
            }

            throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        });

        using var factory = MaxioTestHost.Create(handler);
        var client = factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());

        var response = await client.GetAsync("/api/my-subscriptions");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var model = (await response.Content.ReadAsStringAsync()).FromJson<ListMySubscriptionsResponse>();
        Assert.IsNotNull(model);
        Assert.AreEqual(0, model.Subscriptions.Count);
    }

    [TestMethod]
    public async Task ReconcilesCustomerAfterConnectionFailureOnCreate()
    {
        var lookupCalls = 0;
        var handler = new StubHttpMessageHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.Contains("/product_families/") && path.EndsWith("/products.json"))
            {
                return MaxioTestHost.Json(HttpStatusCode.OK, PlansJson);
            }

            if (request.Method == HttpMethod.Get && path.EndsWith("/customers/lookup.json"))
            {
                lookupCalls++;
                if (lookupCalls == 1)
                {
                    return MaxioTestHost.NotFound();
                }

                return MaxioTestHost.Json(HttpStatusCode.OK, """{"customer":{"id":77,"reference":"demouser@microsoft.com"}}""");
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/customers.json"))
            {
                throw new HttpRequestException("connection reset");
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/subscriptions.json"))
            {
                return MaxioTestHost.Json(HttpStatusCode.Created, """
                    {
                      "subscription": {
                        "id": 888,
                        "state": "active",
                        "product_price_in_cents": 29900,
                        "next_assessment_at": "2026-02-01T00:00:00Z",
                        "current_period_ends_at": "2026-02-01T00:00:00Z",
                        "product": { "handle": "eshop-pro", "name": "Pro Plan" }
                      }
                    }
                    """);
            }

            throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        });

        using var factory = MaxioTestHost.Create(handler);
        var client = factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());

        var response = await client.PostAsync("/api/subscriptions", new StringContent("""{"planHandle":"eshop-pro"}""", Encoding.UTF8, "application/json"));
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var model = (await response.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>();
        Assert.IsNotNull(model);
        Assert.AreEqual(888, model.Subscription.SubscriptionId);
        Assert.AreEqual(77, model.Subscription.CustomerId);

        Assert.AreEqual(1, handler.Requests.Count(r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath.EndsWith("/customers.json")));
        Assert.AreEqual(1, handler.Requests.Count(r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath.EndsWith("/subscriptions.json")));
        var subscriptionBody = handler.Bodies[handler.Requests.FindIndex(r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath.EndsWith("/subscriptions.json"))];
        using var doc = JsonDocument.Parse(subscriptionBody!);
        Assert.AreEqual(77, doc.RootElement.GetProperty("subscription").GetProperty("customer_id").GetInt32());
    }

    [TestMethod]
    public async Task ReconcilesSubscriptionAfterConnectionFailureOnCreate()
    {
        string? sentReference = null;
        var handler = new StubHttpMessageHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.Contains("/product_families/") && path.EndsWith("/products.json"))
            {
                return MaxioTestHost.Json(HttpStatusCode.OK, PlansJson);
            }

            if (request.Method == HttpMethod.Get && path.EndsWith("/customers/lookup.json"))
            {
                return MaxioTestHost.NotFound();
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/customers.json"))
            {
                return MaxioTestHost.Json(HttpStatusCode.Created, """{"customer":{"id":101,"reference":"demouser@microsoft.com","email":"demouser@microsoft.com"}}""");
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/subscriptions.json"))
            {
                throw new HttpRequestException("connection reset");
            }

            if (request.Method == HttpMethod.Get && path.EndsWith("/subscriptions/lookup.json"))
            {
                var query = request.RequestUri!.Query;
                sentReference = Uri.UnescapeDataString(query.Replace("?reference=", string.Empty));
                return MaxioTestHost.Json(HttpStatusCode.OK, """
                    {
                      "subscription": {
                        "id": 999,
                        "state": "active",
                        "product_price_in_cents": 29900,
                        "next_assessment_at": "2026-02-01T00:00:00Z",
                        "current_period_ends_at": "2026-02-01T00:00:00Z",
                        "reference": "eshop-reference",
                        "product": { "handle": "eshop-pro", "name": "Pro Plan" }
                      }
                    }
                    """);
            }

            throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        });

        using var factory = MaxioTestHost.Create(handler);
        var client = factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());

        var response = await client.PostAsync("/api/subscriptions", new StringContent("""{"planHandle":"eshop-pro"}""", Encoding.UTF8, "application/json"));
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var model = (await response.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>();
        Assert.IsNotNull(model);
        Assert.AreEqual(999, model.Subscription.SubscriptionId);

        Assert.AreEqual(1, handler.Requests.Count(r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath.EndsWith("/subscriptions.json")));
        var subscriptionBody = handler.Bodies[handler.Requests.FindIndex(r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath.EndsWith("/subscriptions.json"))];
        using var doc = JsonDocument.Parse(subscriptionBody!);
        var sentBodyReference = doc.RootElement.GetProperty("subscription").GetProperty("reference").GetString();
        Assert.AreEqual(sentBodyReference, sentReference);
    }

    [TestMethod]
    public void MaxioOptionsRejectsMissingCredentialsWithoutLeakingValues()
    {
        var options = new MaxioOptions
        {
            ApiKey = " ",
            Subdomain = "test-site",
            ProductFamilyHandle = "test-family"
        };

        var ex = Assert.ThrowsException<InvalidOperationException>(() => options.Validate());
        StringAssert.Contains(ex.Message, "Maxio:ApiKey");
    }

    [TestMethod]
    public void HostRefusesToStartWhenMaxioApiKeyMissing()
    {
        using var factory = new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Maxio:ApiKey"] = ""
                });
            });
        });

        var ex = Assert.ThrowsException<OptionsValidationException>(() => factory.CreateClient());
        StringAssert.Contains(ex.Message, "Maxio:ApiKey");
    }

    [TestMethod]
    public async Task InMemoryStoreRejectsDuplicateClaimPrimaryKey()
    {
        var dbName = "duplicate-claim-" + Guid.NewGuid().ToString("N");
        var options = new Microsoft.EntityFrameworkCore.DbContextOptionsBuilder<Microsoft.eShopWeb.Infrastructure.Data.CatalogContext>()
            .UseInMemoryDatabase(dbName)
            .Options;

        using (var first = new Microsoft.eShopWeb.Infrastructure.Data.CatalogContext(options))
        {
            first.MaxioCustomerRecords.Add(new Microsoft.eShopWeb.ApplicationCore.Entities.Subscriptions.MaxioCustomerRecord
            {
                Reference = "dup-user",
                Status = Microsoft.eShopWeb.ApplicationCore.Entities.Subscriptions.MaxioClaimStatus.Pending,
                CreatedAtUtc = DateTimeOffset.UtcNow,
                UpdatedAtUtc = DateTimeOffset.UtcNow
            });
            await first.SaveChangesAsync();
        }

        using var second = new Microsoft.eShopWeb.Infrastructure.Data.CatalogContext(options);
        second.MaxioCustomerRecords.Add(new Microsoft.eShopWeb.ApplicationCore.Entities.Subscriptions.MaxioCustomerRecord
        {
            Reference = "dup-user",
            Status = Microsoft.eShopWeb.ApplicationCore.Entities.Subscriptions.MaxioClaimStatus.Pending,
            CreatedAtUtc = DateTimeOffset.UtcNow,
            UpdatedAtUtc = DateTimeOffset.UtcNow
        });

        Exception? caught = null;
        try
        {
            await second.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            caught = ex;
        }

        Assert.IsNotNull(caught, "Expected the store to reject the duplicate primary key.");
        Assert.IsTrue(caught is DbUpdateException or ArgumentException, "Unexpected duplicate exception type: " + caught.GetType().FullName);
    }
}