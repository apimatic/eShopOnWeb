using System.Text.Json;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Configuration;
using Microsoft.eShopWeb.Infrastructure.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Subscriptions;

public class MaxioSubscriptionServiceTests
{
    private const string Email = "Shopper@Example.com";
    private const string CustomerReference = "eshoponweb:user:SHOPPER@EXAMPLE.COM";
    private const string SubscriptionReference = "eshoponweb:subscription:SHOPPER@EXAMPLE.COM:pro-plan";

    private const string ProductJson = """
        {"product":{"id":7130993,"handle":"pro-plan","name":"Pro Plan","price_in_cents":29900,
        "interval":1,"interval_unit":"month","product_family":{"handle":"test-family"}}}
        """;

    private const string SubscriptionJson = """
        {"subscription":{"id":99,"state":"active","product_price_in_cents":29900,
        "next_assessment_at":"2027-01-21T02:00:00+00:00","activated_at":"2026-12-21T02:00:00+00:00",
        "created_at":"2026-12-21T02:00:00+00:00","customer":{"id":10,"reference":"courtney"},
        "product":{"id":7130993,"handle":"pro-plan","name":"Pro Plan","price_in_cents":29900}}}
        """;

    [Fact]
    public async Task SubscribeAsync_ReusesExistingCustomerAndSubscription()
    {
        var client = new StubClient();
        client.GetResponses[$"products/handle/pro-plan.json"] = ProductJson;
        client.GetResponses[$"customers/lookup.json?reference={Uri.EscapeDataString(CustomerReference)}"] =
            """{"customer":{"id":10,"email":"shopper@example.com","reference":"courtney"}}""";
        client.GetResponses[$"subscriptions/lookup.json?reference={Uri.EscapeDataString(SubscriptionReference)}"] =
            SubscriptionJson;
        var service = CreateService(client);

        var result = await service.SubscribeAsync(Email, "pro-plan");

        Assert.True(result.AlreadyExisting);
        Assert.Equal(99, result.Id);
        Assert.Equal(299m, result.Price);
        Assert.Equal("pro-plan", result.PlanHandle);
        Assert.Equal(new DateTimeOffset(2027, 1, 21, 2, 0, 0, TimeSpan.Zero), result.NextBillingDate);
        Assert.Empty(client.Posts);
    }

    [Fact]
    public async Task SubscribeAsync_CreatesCustomerAndSubscriptionWithRemittance()
    {
        var client = new StubClient();
        client.GetResponses["products/handle/pro-plan.json"] = ProductJson;
        client.GetResponses[$"customers/lookup.json?reference={Uri.EscapeDataString(CustomerReference)}"] =
            new MaxioApiException(404, "not found");
        client.GetResponses[$"subscriptions/lookup.json?reference={Uri.EscapeDataString(SubscriptionReference)}"] =
            new MaxioApiException(404, "not found");
        client.PostResponses["customers.json"] = """{"customer":{"id":10}}""";
        client.PostResponses["subscriptions.json"] = SubscriptionJson;
        var service = CreateService(client);

        var result = await service.SubscribeAsync(Email, "pro-plan");

        Assert.False(result.AlreadyExisting);
        Assert.Equal(99, result.Id);
        Assert.Equal(2, client.Posts.Count);

        var customerPayload = client.Posts[0].Payload;
        Assert.Equal(CustomerReference, customerPayload.GetProperty("customer").GetProperty("reference").GetString());
        Assert.Equal("Shopper@Example.com", customerPayload.GetProperty("customer").GetProperty("email").GetString());

        var subscriptionPayload = client.Posts[1].Payload;
        var body = subscriptionPayload.GetProperty("subscription");
        Assert.Equal("pro-plan", body.GetProperty("product_handle").GetString());
        Assert.Equal(10, body.GetProperty("customer_id").GetInt32());
        Assert.Equal(SubscriptionReference, body.GetProperty("reference").GetString());
        Assert.Equal("remittance", body.GetProperty("payment_collection_method").GetString());
        Assert.True(subscriptionPayload.TryGetProperty("uniqueness_token", out var token)
                    && Guid.TryParse(token.GetString(), out _));
    }

    [Fact]
    public async Task GetSubscriptionsAsync_ReturnsEmptyWhenCustomerDoesNotExist()
    {
        var client = new StubClient();
        client.GetResponses[$"customers/lookup.json?reference={Uri.EscapeDataString(CustomerReference)}"] =
            new MaxioApiException(404, "not found");
        var service = CreateService(client);

        Assert.Empty(await service.GetSubscriptionsAsync(Email));
        Assert.Empty(client.Posts);
    }

    [Fact]
    public async Task SubscribeAsync_RejectsPlanFromAnotherFamily()
    {
        var client = new StubClient();
        client.GetResponses["products/handle/pro-plan.json"] =
            """{"product":{"handle":"pro-plan","name":"Pro Plan","price_in_cents":29900,"interval":1,"interval_unit":"month","product_family":{"handle":"other-family"}}}""";
        var service = CreateService(client);

        await Assert.ThrowsAsync<SubscriptionBadRequestException>(() => service.SubscribeAsync(Email, "pro-plan"));
        Assert.Empty(client.Posts);
    }

    private static MaxioSubscriptionService CreateService(IMaxioClient client) =>
        new(client,
            Options.Create(new MaxioSettings
            {
                ApiKey = "fake-api-key",
                Subdomain = "test-site",
                ProductFamilyHandle = "test-family"
            }),
            NullLogger<MaxioSubscriptionService>.Instance);

    private sealed record Post(string Path, JsonElement Payload);

    private sealed class StubClient : IMaxioClient
    {
        public Dictionary<string, object> GetResponses { get; } = new();
        public Dictionary<string, object> PostResponses { get; } = new();
        public List<Post> Posts { get; } = new();

        public Task<JsonElement> GetAsync(string relativePath, CancellationToken cancellationToken = default)
            => Task.FromResult(Resolve(relativePath, GetResponses));

        public Task<JsonElement> PostAsync(string relativePath, object payload, CancellationToken cancellationToken = default)
        {
            var json = JsonSerializer.SerializeToElement(payload);
            Posts.Add(new Post(relativePath, json));
            return Task.FromResult(Resolve(relativePath, PostResponses));
        }

        private static JsonElement Resolve(string path, IReadOnlyDictionary<string, object> responses)
        {
            if (!responses.TryGetValue(path, out var response))
            {
                throw new InvalidOperationException($"Unexpected Maxio request: {path}");
            }
            if (response is Exception exception)
            {
                throw exception;
            }
            using var document = JsonDocument.Parse((string)response);
            return document.RootElement.Clone();
        }
    }
}
