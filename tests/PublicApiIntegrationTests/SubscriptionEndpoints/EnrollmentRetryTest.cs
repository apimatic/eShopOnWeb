using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class EnrollmentRetryTest
{
    [TestMethod]
    [DataRow(false, HttpStatusCode.Conflict)]
    [DataRow(true, HttpStatusCode.OK)]
    public async Task RetryAfterUncertainOutcomeDoesNotCreateAnotherSubscription(bool maxioCommitted, HttpStatusCode retryStatus)
    {
        using var maxio = new MaxioStub(maxioCommitted);
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Maxio:ApiKey"] = "stub-key",
                    ["Maxio:Subdomain"] = "unused",
                    ["Maxio:ProductFamilyHandle"] = "test-family",
                    ["Maxio:BaseUrl"] = "https://billing.example.test/test/base"
                }));
            builder.ConfigureTestServices(services => services.AddHttpClient<MaxioClient>()
                .ConfigurePrimaryHttpMessageHandler(() => maxio));
        });
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        using var login = await client.PostAsJsonAsync("api/authenticate", new
        {
            Username = "demouser@microsoft.com",
            Password = AuthorizationConstants.DEFAULT_PASSWORD
        });
        var credentials = await login.Content.ReadFromJsonAsync<AuthenticateResponse>();
        Assert.IsNotNull(credentials);
        Assert.IsTrue(credentials.Result);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", credentials.Token);
        var enrollment = new { PlanHandle = "test-plan" };

        using var original = await client.PostAsJsonAsync("api/subscriptions", enrollment);
        Assert.AreEqual(HttpStatusCode.GatewayTimeout, original.StatusCode);
        using var retry = await client.PostAsJsonAsync("api/subscriptions", enrollment);
        Assert.AreEqual(retryStatus, retry.StatusCode);
        Assert.AreEqual(1, maxio.SubscriptionPosts);

        if (maxioCommitted)
        {
            var subscription = await retry.Content.ReadFromJsonAsync<SubscriptionDto>();
            Assert.AreEqual(456L, subscription?.Id);
            Assert.AreEqual("test-plan", subscription?.PlanHandle);
        }
    }

    private sealed class MaxioStub : HttpMessageHandler
    {
        private readonly bool _committed;
        private string? _customerReference;
        private object? _subscription;

        public MaxioStub(bool committed) => _committed = committed;

        public int SubscriptionPosts { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            const string basePath = "/test/base/";
            var uri = request.RequestUri!;
            Assert.AreEqual("billing.example.test", uri.Host);
            StringAssert.StartsWith(uri.AbsolutePath, basePath);
            var resource = uri.AbsolutePath[basePath.Length..];

            switch (resource)
            {
                case "site.json":
                    return Json(new { site = new { id = _committed ? 11 : 10, test = true, currency = "USD", relationship_invoicing_enabled = true } });
                case "product_families/handle:test-family/products.json":
                    return Json(new[] { new { product = new { handle = "test-plan", name = "Test plan" } } });
                case "customers/lookup.json":
                    return _customerReference is null ? new HttpResponseMessage(HttpStatusCode.NotFound) : Customer();
                case "customers.json":
                    using (var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken)))
                    {
                        _customerReference = body.RootElement.GetProperty("customer").GetProperty("reference").GetString();
                    }
                    return Customer();
                case "subscriptions/lookup.json":
                    return _subscription is null ? new HttpResponseMessage(HttpStatusCode.NotFound) : Json(_subscription);
                case "subscriptions.json":
                    SubscriptionPosts++;
                    if (_committed)
                    {
                        _subscription = new
                        {
                            subscription = new
                            {
                                id = 456,
                                state = "active",
                                customer = new { id = 123, reference = _customerReference },
                                product = new { handle = "test-plan" }
                            }
                        };
                    }
                    throw new TaskCanceledException("Simulated lost response.");
                default:
                    throw new InvalidOperationException($"Unexpected Maxio resource '{resource}'.");
            }
        }

        private HttpResponseMessage Customer() => Json(new { customer = new { id = 123, reference = _customerReference } });

        private static HttpResponseMessage Json(object body) =>
            new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
    }
}
