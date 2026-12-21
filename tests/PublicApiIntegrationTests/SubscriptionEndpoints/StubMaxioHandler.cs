using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// An in-memory stand-in for the Advanced Billing API. It reproduces the response
/// envelopes, 404 lookups and unique-reference 422 errors verified against Maxio.
/// </summary>
internal sealed class StubMaxioHandler : HttpMessageHandler
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly object _gate = new();
    private readonly Dictionary<string, StubCustomer> _customers = new();
    private readonly Dictionary<long, StubSubscription> _subscriptions = new();
    private long _nextCustomerId = 1001;
    private long _nextSubscriptionId = 2001;

    public int CustomerCreates { get; private set; }
    public int SubscriptionCreates { get; private set; }
    public List<string> RequestUris { get; } = new();

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        lock (_gate)
        {
            RequestUris.Add(request.RequestUri.ToString());

            if (path.EndsWith("/products.json", StringComparison.Ordinal))
            {
                return JsonResponse(HttpStatusCode.OK, @"[
                  {""product"":{""id"":11,""name"":""Basic Plan"",""handle"":""basic-plan"",""price_in_cents"":2900,""interval"":1,""interval_unit"":""month"",""archived_at"":null}},
                  {""product"":{""id"":12,""name"":""Pro Plan"",""handle"":""pro-plan"",""price_in_cents"":29900,""interval"":1,""interval_unit"":""month"",""archived_at"":null}}
                ]");
            }

            if (path.EndsWith("/customers/lookup.json", StringComparison.Ordinal))
            {
                var reference = Query(request, "reference");
                return _customers.TryGetValue(reference, out var found)
                    ? JsonResponse(HttpStatusCode.OK, JsonSerializer.Serialize(new { customer = found.Data }, Json))
                    : JsonResponse(HttpStatusCode.NotFound, "{}");
            }

            if (path.EndsWith("/customers.json", StringComparison.Ordinal) && request.Method == HttpMethod.Post)
            {
                using var document = JsonDocument.Parse(request.Content!.ReadAsStringAsync(cancellationToken).Result);
                var customer = document.RootElement.GetProperty("customer");
                var reference = customer.GetProperty("reference").GetString()!;
                if (_customers.ContainsKey(reference))
                {
                    return JsonResponse(HttpStatusCode.UnprocessableEntity,
                        @"{""errors"":[""Reference: must be unique - that value has been taken.""]}");
                }

                var id = _nextCustomerId++;
                var data = new StubData
                {
                    Id = id,
                    Reference = reference,
                    FirstName = customer.GetProperty("first_name").GetString()!,
                    LastName = customer.GetProperty("last_name").GetString()!,
                    Email = customer.GetProperty("email").GetString()!
                };
                _customers[reference] = new StubCustomer(id, data);
                CustomerCreates++;
                return JsonResponse(HttpStatusCode.Created, JsonSerializer.Serialize(new { customer = data }, Json));
            }

            if (path.EndsWith("/subscriptions/lookup.json", StringComparison.Ordinal))
            {
                var reference = Query(request, "reference");
                var match = _subscriptions.Values.FirstOrDefault(s => s.Data.Reference == reference);
                return match is null
                    ? JsonResponse(HttpStatusCode.NotFound, "{}")
                    : JsonResponse(HttpStatusCode.OK, JsonSerializer.Serialize(new { subscription = match.Data }, Json));
            }

            if (path.EndsWith("/subscriptions.json", StringComparison.Ordinal) && request.Method == HttpMethod.Post)
            {
                using var document = JsonDocument.Parse(request.Content!.ReadAsStringAsync(cancellationToken).Result);
                var payload = document.RootElement.GetProperty("subscription");
                var reference = payload.GetProperty("reference").GetString()!;
                if (_subscriptions.Values.Any(s => s.Data.Reference == reference))
                {
                    return JsonResponse(HttpStatusCode.UnprocessableEntity,
                        @"{""errors"":[""Reference: must be unique - that value has been taken.""]}");
                }

                var customerId = payload.GetProperty("customer_id").GetInt64();
                var handle = payload.GetProperty("product_handle").GetString()!;
                var price = handle == "pro-plan" ? 29900 : 2900;
                var id = _nextSubscriptionId++;
                var data = new StubData
                {
                    Id = id,
                    State = "active",
                    Reference = reference,
                    ProductPriceInCents = price,
                    NextBillingAt = DateTimeOffset.UtcNow.AddMonths(1).ToString("O"),
                    CurrentPeriodEndsAt = DateTimeOffset.UtcNow.AddMonths(1).ToString("O"),
                    CreatedAt = DateTimeOffset.UtcNow.ToString("O"),
                    Product = new StubProduct { Id = handle == "pro-plan" ? 12 : 11, Handle = handle, Name = handle == "pro-plan" ? "Pro Plan" : "Basic Plan", PriceInCents = price }
                };
                data.Customer = _customers.Values.First(c => c.Id == customerId).Data;
                _subscriptions[id] = new StubSubscription(id, data);
                SubscriptionCreates++;
                return JsonResponse(HttpStatusCode.Created, JsonSerializer.Serialize(new { subscription = data }, Json));
            }

            if (path.EndsWith("/subscriptions.json", StringComparison.Ordinal) && request.Method == HttpMethod.Get)
            {
                var customerId = long.Parse(Query(request, "customer_id"));
                var results = _subscriptions.Values
                    .Where(s => s.Data.Customer?.Id == customerId)
                    .Select(s => new { subscription = s.Data })
                    .ToList();
                return JsonResponse(HttpStatusCode.OK, JsonSerializer.Serialize(results, Json));
            }

            var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length >= 2 && segments[^2] == "subscriptions" && request.Method == HttpMethod.Get &&
                long.TryParse(segments[^1].Replace(".json", string.Empty), out var subscriptionId) &&
                _subscriptions.TryGetValue(subscriptionId, out var subscription))
            {
                subscription.Data.CurrentBillingAmountInCents = subscription.Data.ProductPriceInCents;
                return JsonResponse(HttpStatusCode.OK, JsonSerializer.Serialize(new { subscription = subscription.Data }, Json));
            }

            return JsonResponse(HttpStatusCode.NotFound, "{}");
        }
    }

    private static string Query(HttpRequestMessage request, string key)
    {
        var pairs = request.RequestUri!.Query.TrimStart('?').Split('&');
        foreach (var pair in pairs)
        {
            var parts = pair.Split('=', 2);
            if (parts[0] == key)
            {
                return Uri.UnescapeDataString(parts.Length > 1 ? parts[1] : string.Empty);
            }
        }

        return string.Empty;
    }

    private static Task<HttpResponseMessage> JsonResponse(HttpStatusCode status, string json) =>
        Task.FromResult(new HttpResponseMessage(status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        });

    internal sealed record StubCustomer(long Id, StubData Data);
    internal sealed record StubSubscription(long Id, StubData Data);

    internal sealed class StubData
    {
        [JsonPropertyName("id")]
        public long Id { get; set; }

        [JsonPropertyName("state")]
        public string State { get; set; } = "active";

        [JsonPropertyName("reference")]
        public string Reference { get; set; } = string.Empty;

        [JsonPropertyName("first_name")]
        public string? FirstName { get; set; }

        [JsonPropertyName("last_name")]
        public string? LastName { get; set; }

        [JsonPropertyName("email")]
        public string? Email { get; set; }

        [JsonPropertyName("product_price_in_cents")]
        public long ProductPriceInCents { get; set; }

        [JsonPropertyName("current_billing_amount_in_cents")]
        public long? CurrentBillingAmountInCents { get; set; }

        [JsonPropertyName("next_billing_at")]
        public string? NextBillingAt { get; set; }

        [JsonPropertyName("current_period_ends_at")]
        public string? CurrentPeriodEndsAt { get; set; }

        [JsonPropertyName("created_at")]
        public string? CreatedAt { get; set; }

        [JsonPropertyName("product")]
        public StubProduct? Product { get; set; }

        [JsonPropertyName("customer")]
        public StubData? Customer { get; set; }
    }

    internal sealed class StubProduct
    {
        [JsonPropertyName("id")]
        public long Id { get; set; }

        [JsonPropertyName("handle")]
        public string Handle { get; set; } = string.Empty;

        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("price_in_cents")]
        public long PriceInCents { get; set; }
    }
}
