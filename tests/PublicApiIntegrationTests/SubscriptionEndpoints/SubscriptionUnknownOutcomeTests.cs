using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionUnknownOutcomeTests
{
    [TestMethod]
    public async Task CreateCustomerConnectionFailureLeavesClaimAndDoesNotPostAgain()
    {
        var handler = new FailingMaxioHandler(WriteOperation.Customer);
        using var application = CreateApplication(handler);
        using var client = application.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost")
        });
        await AuthenticateAsync(client);

        var first = await client.PostAsJsonAsync("api/subscriptions", new { });
        await AssertUnknownOutcomeAsync(first);
        var second = await client.PostAsJsonAsync("api/subscriptions", new { });
        await AssertUnknownOutcomeAsync(second);

        Assert.AreEqual(1, handler.CustomerCreateRequests);
        Assert.AreEqual(0, handler.SubscriptionCreateRequests);
    }

    [TestMethod]
    public async Task CreateSubscriptionConnectionFailureLeavesClaimAndDoesNotPostAgain()
    {
        var handler = new FailingMaxioHandler(WriteOperation.Subscription);
        using var application = CreateApplication(handler);
        using var client = application.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost")
        });
        await AuthenticateAsync(client);

        var first = await client.PostAsJsonAsync("api/subscriptions", new { });
        await AssertUnknownOutcomeAsync(first);
        var second = await client.PostAsJsonAsync("api/subscriptions", new { });
        await AssertUnknownOutcomeAsync(second);

        Assert.AreEqual(0, handler.CustomerCreateRequests);
        Assert.AreEqual(1, handler.SubscriptionCreateRequests);
    }

    private static WebApplicationFactory<Program> CreateApplication(FailingMaxioHandler handler) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, configuration) =>
            {
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["MAXIO_ENVIRONMENT"] = "US",
                    ["Maxio:ApiKey"] = "test-only-key",
                    ["Maxio:Subdomain"] = "test-only-site",
                    ["Maxio:ProductFamilyHandle"] = "test-only-family"
                });
            });
            builder.ConfigureTestServices(services =>
            {
                services.Configure<HttpClientFactoryOptions>(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName,
                    options => options.HttpMessageHandlerBuilderActions.Add(
                        httpClientBuilder => httpClientBuilder.PrimaryHandler = handler));
            });
        });

    private static async Task AuthenticateAsync(HttpClient client)
    {
        var response = await client.PostAsJsonAsync("api/authenticate", new
        {
            Username = "demouser@microsoft.com",
            Password = AuthorizationConstants.DEFAULT_PASSWORD
        });
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var token = document.RootElement.GetProperty("token").GetString();
        Assert.IsFalse(string.IsNullOrWhiteSpace(token));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    private static async Task AssertUnknownOutcomeAsync(HttpResponseMessage response)
    {
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.IsTrue(document.RootElement.GetProperty("outcomeUnknown").GetBoolean());
    }

    private enum WriteOperation
    {
        Customer,
        Subscription
    }

    private sealed class FailingMaxioHandler : HttpMessageHandler
    {
        private readonly WriteOperation _failedWrite;

        public FailingMaxioHandler(WriteOperation failedWrite)
        {
            _failedWrite = failedWrite;
        }

        public int CustomerCreateRequests { get; private set; }
        public int SubscriptionCreateRequests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.StartsWith("/product_families/", StringComparison.Ordinal))
                return Task.FromResult(JsonResponse(HttpStatusCode.OK,
                    "[{\"product\":{\"handle\":\"eshop-pro\",\"name\":\"Pro\",\"price_in_cents\":29900,\"interval\":1,\"interval_unit\":\"month\"}}]"));

            if (path == "/customers/lookup.json")
            {
                if (_failedWrite == WriteOperation.Customer)
                    return Task.FromResult(JsonResponse(HttpStatusCode.NotFound, "{}"));

                return Task.FromResult(JsonResponse(HttpStatusCode.OK,
                    "{\"customer\":{\"id\":12345,\"first_name\":\"Test\",\"last_name\":\"User\",\"email\":\"test@example.com\"}}"));
            }

            if (path == "/customers.json")
            {
                CustomerCreateRequests++;
                throw new HttpRequestException("Simulated connection loss after the create request was sent.");
            }

            if (path == "/subscriptions/lookup.json")
                return Task.FromResult(JsonResponse(HttpStatusCode.NotFound, "{}"));

            if (path == "/subscriptions.json")
            {
                SubscriptionCreateRequests++;
                throw new HttpRequestException("Simulated connection loss after the create request was sent.");
            }

            throw new InvalidOperationException($"Unexpected Maxio SDK request: {request.Method} {path}");
        }

        private static HttpResponseMessage JsonResponse(HttpStatusCode statusCode, string json) =>
            new(statusCode)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
    }
}
