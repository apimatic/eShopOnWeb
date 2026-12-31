using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// Stands in for the Maxio API, including its rule that customer and subscription references are unique.
/// </summary>
public class FakeMaxio : HttpMessageHandler
{
    private readonly object _gate = new();
    private readonly Dictionary<string, int> _customers = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(int CustomerId, string Reference, Dictionary<string, object?> Body)> _subscriptions = new();

    public bool Down { get; set; }
    public int CustomerCount { get { lock (_gate) return _customers.Count; } }
    public int SubscriptionCount { get { lock (_gate) return _subscriptions.Count; } }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        var path = request.RequestUri!.AbsolutePath.Trim('/');

        lock (_gate)
        {
            if (Down) return Respond(HttpStatusCode.InternalServerError, new { });

            if (path == "product_families/handle:test-family/products.json")
            {
                return Respond(HttpStatusCode.OK, new[] { Product("pro", 29900), Product("basic", 2900) }
                    .Select(p => new { product = p }));
            }

            if (path == "customers/lookup.json")
            {
                var reference = Uri.UnescapeDataString(request.RequestUri.Query.Split('=')[1]);
                return _customers.TryGetValue(reference, out var id)
                    ? Respond(HttpStatusCode.OK, new { customer = new { id, reference } })
                    : Respond(HttpStatusCode.NotFound, new { });
            }

            if (path == "customers.json" && request.Method == HttpMethod.Post)
            {
                var reference = JsonDocument.Parse(body!).RootElement.GetProperty("customer").GetProperty("reference").GetString()!;
                if (!_customers.TryAdd(reference, _customers.Count + 1)) return NotUnique();
                return Respond(HttpStatusCode.Created, new { customer = new { id = _customers[reference], reference } });
            }

            if (path == "subscriptions.json" && request.Method == HttpMethod.Post)
            {
                var input = JsonDocument.Parse(body!).RootElement.GetProperty("subscription");
                var reference = input.GetProperty("reference").GetString()!;
                if (_subscriptions.Any(s => s.Reference == reference)) return NotUnique();

                var handle = input.GetProperty("product_handle").GetString()!;
                var price = handle == "pro" ? 29900 : 2900;
                var subscription = new Dictionary<string, object?>
                {
                    ["id"] = _subscriptions.Count + 1,
                    ["state"] = "active",
                    ["reference"] = reference,
                    ["product_price_in_cents"] = price,
                    ["currency"] = "USD",
                    ["created_at"] = DateTimeOffset.UtcNow,
                    ["next_assessment_at"] = DateTimeOffset.UtcNow.AddMonths(1),
                    ["product"] = Product(handle, price)
                };
                _subscriptions.Add((input.GetProperty("customer_id").GetInt32(), reference, subscription));
                return Respond(HttpStatusCode.Created, new { subscription });
            }

            var parts = path.Split('/');
            if (parts.Length == 3 && parts[0] == "customers" && parts[2] == "subscriptions.json")
            {
                var customerId = int.Parse(parts[1]);
                return Respond(HttpStatusCode.OK,
                    _subscriptions.Where(s => s.CustomerId == customerId).Select(s => new { subscription = s.Body }));
            }

            return Respond(HttpStatusCode.NotFound, new { });
        }
    }

    private static object Product(string handle, int price) =>
        new { handle, name = handle, price_in_cents = price, interval = 1, interval_unit = "month", require_credit_card = false };

    private static HttpResponseMessage NotUnique() =>
        Respond(HttpStatusCode.UnprocessableEntity, new { errors = new[] { "Reference: must be unique - that value has been taken." } });

    private static HttpResponseMessage Respond(HttpStatusCode status, object body) =>
        new(status) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
}
