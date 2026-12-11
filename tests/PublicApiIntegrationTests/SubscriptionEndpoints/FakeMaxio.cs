using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// An in-memory stand-in for the Maxio endpoints the integration uses, plugged in as the SDK's HttpClient handler.
/// It holds customers and subscriptions by reference, so repeats can be checked against "the provider's record".
/// </summary>
public sealed class FakeMaxio : HttpMessageHandler
{
    private readonly object _gate = new();
    private int _nextId = 1000;

    public ConcurrentDictionary<string, JsonObject> Customers { get; } = new(StringComparer.OrdinalIgnoreCase);
    public ConcurrentDictionary<string, JsonObject> Subscriptions { get; } = new(StringComparer.OrdinalIgnoreCase);
    public ConcurrentQueue<(HttpMethod Method, Uri Uri, string? Body)> Requests { get; } = new();

    public List<JsonObject> Products { get; } = new()
    {
        Product(1, "eshop-pro", "Pro Plan", 29900),
        Product(2, "basic-plan", "Basic Plan", 2900),
    };

    public bool RelationshipInvoicing { get; set; } = true;

    /// <summary>Every products page comes back full, so the walk never sees an end.</summary>
    public bool EndlessCatalog { get; set; }

    /// <summary>Delay on each create, to widen race windows.</summary>
    public TimeSpan CreateDelay { get; set; } = TimeSpan.Zero;

    /// <summary>Another party creates the customer just before our create, which is then refused.</summary>
    public bool CustomerCreatedElsewhereBeforeCreate { get; set; }

    /// <summary>The subscription create lands at the provider, then the connection drops before the answer.</summary>
    public bool DropConnectionAfterSubscriptionCreate { get; set; }

    /// <summary>The subscription create is refused on its merits (nothing is stored).</summary>
    public string? RejectSubscriptionWith { get; set; }

    public int Count(HttpMethod method, string pathSuffix) =>
        Requests.Count(r => r.Method == method && r.Uri.AbsolutePath.EndsWith(pathSuffix, StringComparison.Ordinal));

    public static JsonObject Product(int id, string handle, string name, long priceInCents, bool requireCard = false) => new()
    {
        ["id"] = id,
        ["handle"] = handle,
        ["name"] = name,
        ["price_in_cents"] = priceInCents,
        ["interval"] = 1,
        ["interval_unit"] = "month",
        ["require_credit_card"] = requireCard,
    };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
        var uri = request.RequestUri!;
        Requests.Enqueue((request.Method, uri, body));
        var path = Uri.UnescapeDataString(uri.AbsolutePath);
        var query = ParseQuery(uri.Query);

        if (request.Method == HttpMethod.Get && path.EndsWith("/products.json", StringComparison.Ordinal))
        {
            var perPage = int.Parse(query.GetValueOrDefault("per_page", "20"));
            var page = int.Parse(query.GetValueOrDefault("page", "1"));
            var items = EndlessCatalog
                ? Enumerable.Range(0, perPage).Select(i => Product(10_000 + page * 1000 + i, $"p-{page}-{i}", "P", 100))
                : Products.Skip((page - 1) * perPage).Take(perPage);
            return Json(HttpStatusCode.OK, new JsonArray(items.Select(p => (JsonNode)new JsonObject { ["product"] = p.DeepClone() }).ToArray()));
        }

        if (request.Method == HttpMethod.Get && path == "/site.json")
        {
            return Json(HttpStatusCode.OK, new JsonObject
            {
                ["site"] = new JsonObject { ["id"] = 1, ["subdomain"] = "fake", ["relationship_invoicing_enabled"] = RelationshipInvoicing },
            });
        }

        if (request.Method == HttpMethod.Get && path == "/customers/lookup.json")
        {
            return Customers.TryGetValue(query["reference"], out var c)
                ? Json(HttpStatusCode.OK, new JsonObject { ["customer"] = c.DeepClone() })
                : Json(HttpStatusCode.NotFound, new JsonObject { ["errors"] = new JsonArray("Not Found") });
        }

        if (request.Method == HttpMethod.Post && path == "/customers.json")
        {
            await Task.Delay(CreateDelay, ct);
            var input = JsonNode.Parse(body!)!["customer"]!.AsObject();
            var reference = (string)input["reference"]!;
            if (CustomerCreatedElsewhereBeforeCreate)
            {
                Customers.TryAdd(reference, NewCustomer(input));
            }

            lock (_gate)
            {
                if (Customers.ContainsKey(reference))
                {
                    return Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray("Reference must be unique.") });
                }

                var created = NewCustomer(input);
                Customers[reference] = created;
                return Json(HttpStatusCode.Created, new JsonObject { ["customer"] = created.DeepClone() });
            }
        }

        if (request.Method == HttpMethod.Get && path == "/subscriptions/lookup.json")
        {
            return Subscriptions.TryGetValue(query["reference"], out var s)
                ? Json(HttpStatusCode.OK, new JsonObject { ["subscription"] = s.DeepClone() })
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        if (request.Method == HttpMethod.Post && path == "/subscriptions.json")
        {
            await Task.Delay(CreateDelay, ct);
            if (RejectSubscriptionWith is { } rejection)
            {
                return Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray(rejection) });
            }

            var input = JsonNode.Parse(body!)!["subscription"]!.AsObject();
            var reference = (string)input["reference"]!;
            JsonObject created;
            lock (_gate)
            {
                created = NewSubscription(input);
                Subscriptions[reference] = created; // like the real provider, nothing here refuses a duplicate
            }

            if (DropConnectionAfterSubscriptionCreate)
            {
                throw new HttpRequestException("connection reset after the provider acted");
            }

            return Json(HttpStatusCode.Created, new JsonObject { ["subscription"] = created.DeepClone() });
        }

        if (request.Method == HttpMethod.Get && path.StartsWith("/customers/", StringComparison.Ordinal) && path.EndsWith("/subscriptions.json", StringComparison.Ordinal))
        {
            var customerId = int.Parse(path.Split('/')[2]);
            var items = Subscriptions.Values
                .Where(s => (int)s["customer"]!["id"]! == customerId)
                .Select(s => (JsonNode)new JsonObject { ["subscription"] = s.DeepClone() });
            return Json(HttpStatusCode.OK, new JsonArray(items.ToArray()));
        }

        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    private JsonObject NewCustomer(JsonObject input) => new()
    {
        ["id"] = Interlocked.Increment(ref _nextId),
        ["reference"] = input["reference"]?.DeepClone(),
        ["email"] = input["email"]?.DeepClone(),
        ["first_name"] = input["first_name"]?.DeepClone(),
        ["last_name"] = input["last_name"]?.DeepClone(),
    };

    private JsonObject NewSubscription(JsonObject input)
    {
        var handle = (string)input["product_handle"]!;
        var product = Products.First(p => (string)p["handle"]! == handle);
        var customer = Customers.Values.First(c => (int)c["id"]! == (int)input["customer_id"]!);
        return new JsonObject
        {
            ["id"] = Interlocked.Increment(ref _nextId),
            ["state"] = "active",
            ["reference"] = input["reference"]?.DeepClone(),
            ["product_price_in_cents"] = product["price_in_cents"]!.DeepClone(),
            ["current_period_ends_at"] = "2027-01-12T00:00:00+00:00",
            ["next_assessment_at"] = "2027-01-12T00:00:00+00:00",
            ["created_at"] = "2026-12-12T00:00:00+00:00",
            ["payment_collection_method"] = input["payment_collection_method"]?.DeepClone(),
            ["customer"] = customer.DeepClone(),
            ["product"] = product.DeepClone(),
        };
    }

    private static Dictionary<string, string> ParseQuery(string query) =>
        query.TrimStart('?')
            .Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(pair => pair.Split('=', 2))
            .ToDictionary(kv => Uri.UnescapeDataString(kv[0]), kv => kv.Length > 1 ? Uri.UnescapeDataString(kv[1]) : string.Empty);

    private static HttpResponseMessage Json(HttpStatusCode status, JsonNode node) => new(status)
    {
        Content = new StringContent(node.ToJsonString(), Encoding.UTF8, "application/json"),
    };
}
