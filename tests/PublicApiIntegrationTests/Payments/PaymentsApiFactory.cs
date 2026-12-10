using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace PublicApiIntegrationTests.Payments;

/// <summary>A settable clock for the payment flows (authorization staleness) and the SDK (token expiry).</summary>
public sealed class TestClock : TimeProvider
{
    public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
    public override DateTimeOffset GetUtcNow() => Now;
    public void Advance(TimeSpan by) => Now += by;
}

/// <summary>
/// The real PublicApi host with PayPal swapped for <see cref="FakePayPal"/> at the SDK's HttpClient seam:
/// everything above the HTTP wire (SDK, gateway, services, EF, endpoints, auth) is the production code.
/// </summary>
public sealed class PaymentsApiFactory : WebApplicationFactory<Program>
{
    public PaymentsApiFactory(IDictionary<string, string?>? overrides = null)
    {
        Clock = new TestClock();
        PayPal = new FakePayPal(() => Clock.GetUtcNow());
        _overrides = overrides;
    }

    private readonly IDictionary<string, string?>? _overrides;

    public TestClock Clock { get; }
    public FakePayPal PayPal { get; }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureAppConfiguration((_, configuration) =>
        {
            var settings = new Dictionary<string, string?>
            {
                ["UseOnlyInMemoryDatabase"] = "true",
                ["PayPal:ClientId"] = "test-client-id",
                ["PayPal:ClientSecret"] = "test-client-secret",
                ["PayPal:Environment"] = "sandbox",
                ["PayPal:Currency"] = "USD",
                ["PayPal:BaseUrl"] = FakePayPal.BaseUrl,
                ["PayPal:CallBudget"] = "00:00:20",
            };
            foreach (var (key, value) in _overrides ?? new Dictionary<string, string?>())
            {
                settings[key] = value;
            }

            configuration.AddInMemoryCollection(settings);
        });

        builder.ConfigureTestServices(services =>
        {
            services.AddHttpClient(PayPalServerSdk.ServiceCollectionExtensions.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => PayPal);
            services.AddSingleton<TimeProvider>(Clock);
        });
    }

    public static string NewShopper() => $"shopper-{Guid.NewGuid():N}@example.test";

    public HttpClient ClientFor(string userName, bool admin = false)
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            ApiTokenHelper.CreateToken(userName, admin ? new[] { "Administrators" } : Array.Empty<string>()));
        return client;
    }

    public HttpClient Admin() => ClientFor("admin@microsoft.com", admin: true);
}

public static class PaymentApi
{
    public static readonly object TestCard = new
    {
        number = "4111111111111111",
        expiry = "2030-12",
        securityCode = "123",
        name = "Test Shopper",
        billingAddress = new { addressLine1 = "1 Main St", city = "San Jose", state = "CA", postalCode = "95131", countryCode = "US" },
    };

    public static async Task<JsonNode> ReadJson(this HttpResponseMessage response) =>
        JsonNode.Parse(await response.Content.ReadAsStringAsync())!;

    public static async Task<int> PlaceOrder(this HttpClient client, params (int CatalogItemId, int Quantity)[] items)
    {
        var response = await client.PostAsJsonAsync("api/orders", new
        {
            items = Array.ConvertAll(items, i => new { catalogItemId = i.CatalogItemId, quantity = i.Quantity }),
        });
        response.EnsureSuccessStatusCode();
        return (await response.ReadJson())["orderId"]!.GetValue<int>();
    }

    public static Task<HttpResponseMessage> PayWithCard(this HttpClient client, int orderId, object? card = null) =>
        client.PostAsJsonAsync($"api/orders/{orderId}/pay", new { card = card ?? TestCard });

    public static Task<HttpResponseMessage> PayWithSavedCard(this HttpClient client, int orderId, int paymentMethodId) =>
        client.PostAsJsonAsync($"api/orders/{orderId}/pay", new { paymentMethodId });

    public static Task<HttpResponseMessage> Refund(this HttpClient client, int orderId, decimal? amount, string key) =>
        client.PostAsJsonAsync($"api/orders/{orderId}/refunds", new { amount, idempotencyKey = key });

    public static Task<HttpResponseMessage> PostEmpty(this HttpClient client, string path) =>
        client.PostAsync(path, null);

    public static string Text(this JsonNode? node) => node?.ToJsonString(new JsonSerializerOptions()) ?? "null";
}
