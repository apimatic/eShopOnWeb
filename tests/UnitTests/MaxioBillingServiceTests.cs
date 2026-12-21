using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests;

public class MaxioBillingServiceTests
{
    private static MaxioSettings Settings(string baseUrl = "") => new()
    {
        ApiKey = "test-api-key",
        Subdomain = "test-site",
        ProductFamilyHandle = "test-family",
        BaseUrl = baseUrl
    };

    [Fact]
    public async Task GetPlansAsync_UsesHandlePathFiltersArchivedAndAuthenticates()
    {
        var handler = new RecordingHandler((request, _) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("/product_families/handle:test-family/products.json?page=1&per_page=200", request.RequestUri!.PathAndQuery);
            Assert.Equal("Basic dGVzdC1hcGkta2V5Ong=", request.Headers.Authorization?.ToString());
            Assert.Contains("application/json", request.Headers.Accept.ToString());

            return Json("""
                [
                  {"product":{"id":1,"handle":"pro","name":"Pro Plan","price_in_cents":29900,"interval":1,"interval_unit":"month","require_credit_card":false}},
                  {"product":{"id":2,"handle":"old","name":"Old Plan","price_in_cents":100,"archived_at":"2020-01-01T00:00:00Z"}}
                ]
                """);
        });

        var service = CreateService(handler);
        var plans = await service.GetPlansAsync();

        var plan = Assert.Single(plans);
        Assert.Equal("pro", plan.Handle);
        Assert.Equal(29900, plan.PriceInCents);
        Assert.Equal(299m, plan.Price);
        Assert.Equal("month", plan.IntervalUnit);
        Assert.Equal("https://test-site.chargify.com/", handler.BaseAddress);
    }

    [Fact]
    public async Task SubscribeAsync_CreatesCustomerAndRemittanceSubscriptionOnce()
    {
        var customerCreated = false;
        var subscriptionCreated = false;
        string? subscriptionBody = null;

        var handler = new RecordingHandler((request, body) =>
        {
            var path = request.RequestUri!.AbsolutePath;

            if (path == "/product_families/handle:test-family/products.json")
            {
                return Json("""[{"product":{"id":1,"handle":"pro","name":"Pro","price_in_cents":29900,"interval":1,"interval_unit":"month"}}]""");
            }

            if (path == "/customers/lookup.json")
            {
                return customerCreated
                    ? Json("""{"customer":{"id":42,"reference":"eshop-user-ref"}}""")
                    : new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") };
            }

            if (path == "/customers.json" && request.Method == HttpMethod.Post)
            {
                customerCreated = true;
                using var doc = JsonDocument.Parse(body);
                var customer = doc.RootElement.GetProperty("customer");
                Assert.Equal("shopper@example.test", customer.GetProperty("email").GetString());
                Assert.False(string.IsNullOrWhiteSpace(customer.GetProperty("reference").GetString()));
                return new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent("""{"customer":{"id":42,"reference":"eshop-user-ref"}}""", Encoding.UTF8, "application/json")
                };
            }

            if (path == "/subscriptions/lookup.json")
            {
                return subscriptionCreated
                    ? Json(SubscriptionJson("active"))
                    : new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") };
            }

            if (path == "/subscriptions.json" && request.Method == HttpMethod.Post)
            {
                subscriptionCreated = true;
                subscriptionBody = body;
                return new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent(SubscriptionJson("active"), Encoding.UTF8, "application/json")
                };
            }

            throw new InvalidOperationException($"Unexpected request {request.Method} {path}");
        });

        var service = CreateService(handler);
        var first = await service.SubscribeAsync("shopper@example.test", "shopper@example.test", "pro");
        var second = await service.SubscribeAsync("shopper@example.test", "shopper@example.test", "pro");

        Assert.Equal(777L, first.Id);
        Assert.Equal(777L, second.Id);
        Assert.Equal("active", second.State);
        Assert.Equal("pro", second.PlanHandle);
        Assert.Equal(299m, second.Price);
        Assert.Equal(new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero), second.NextBillingDate);
        Assert.Equal(42L, second.CustomerId);

        using var json = JsonDocument.Parse(subscriptionBody!);
        var subscription = json.RootElement.GetProperty("subscription");
        Assert.Equal("eshop-user-ref", subscription.GetProperty("customer_reference").GetString());
        Assert.Equal("pro", subscription.GetProperty("product_handle").GetString());
        Assert.False(string.IsNullOrWhiteSpace(subscription.GetProperty("reference").GetString()));
        // Confirmed against the live sandbox: without this, Maxio rejects the positive balance.
        Assert.Equal("remittance", subscription.GetProperty("payment_collection_method").GetString());

        Assert.Single(handler.Requests.Where(r => r.Method == HttpMethod.Post && r.Path == "/customers.json"));
        Assert.Single(handler.Requests.Where(r => r.Method == HttpMethod.Post && r.Path == "/subscriptions.json"));
    }

    [Fact]
    public async Task GetSubscriptionsAsync_ReturnsEmpty_WhenMaxioCustomerDoesNotExist()
    {
        var handler = new RecordingHandler((request, _) =>
            new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") });

        var service = CreateService(handler);
        var subscriptions = await service.GetSubscriptionsAsync("new-shopper@example.test");

        Assert.Empty(subscriptions);
        Assert.All(handler.Requests, r => Assert.Equal(HttpMethod.Get, r.Method));
    }

    [Fact]
    public void BaseUrlOverride_IsUsedVerbatimWithBasicAuthentication()
    {
        var settings = Settings("https://proxy.example.test/maxio-api/");
        using var client = new HttpClient();
        var services = new ServiceCollection()
            .AddSingleton<IOptions<MaxioSettings>>(Options.Create(settings))
            .BuildServiceProvider();
        MaxioBillingService.ConfigureClient(services, client);

        Assert.Equal("https://proxy.example.test/maxio-api/", client.BaseAddress!.ToString());
        Assert.Equal("Basic dGVzdC1hcGkta2V5Ong=", client.DefaultRequestHeaders.Authorization?.ToString());
        Assert.Equal(MaxioBillingService.BuildBaseAddress(settings), settings.BaseUrl);
    }

    private static MaxioBillingService CreateService(RecordingHandler handler)
    {
        var client = new HttpClient(handler) { BaseAddress = new Uri("https://test-site.chargify.com/") };
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
            "Basic", Convert.ToBase64String(Encoding.ASCII.GetBytes("test-api-key:x")));
        client.DefaultRequestHeaders.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));
        return new MaxioBillingService(client, Options.Create(Settings()), NullLogger<MaxioBillingService>.Instance);
    }

    private static HttpResponseMessage Json(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static string SubscriptionJson(string state) => """
        {"subscription":{"id":777,"reference":"eshop-sub-ref","state":"STATE",
         "customer":{"id":42,"reference":"eshop-user-ref"},
         "product":{"id":1,"handle":"pro","name":"Pro","price_in_cents":29900,"interval":1,"interval_unit":"month"},
         "product_price_in_cents":29900,"current_period_ends_at":"2027-01-01T00:00:00+00:00"}}
        """.Replace("STATE", state, StringComparison.Ordinal);

    private sealed class RecordingHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, string, HttpResponseMessage> _respond;

        public RecordingHandler(Func<HttpRequestMessage, string, HttpResponseMessage> respond) => _respond = respond;

        public List<(HttpMethod Method, string Path)> Requests { get; } = new();

        public string BaseAddress { get; private set; } = string.Empty;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            BaseAddress = request.RequestUri!.GetLeftPart(UriPartial.Authority) + "/";
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add((request.Method, request.RequestUri.AbsolutePath));
            return _respond(request, body);
        }
    }
}
