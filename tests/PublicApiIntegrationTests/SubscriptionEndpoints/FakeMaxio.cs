using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// An in-memory stand-in for the Maxio endpoints the integration calls, behind the SDK's HttpClient seam.
/// It holds customers and subscriptions unique by reference, like the provider, and counts writes.
/// </summary>
public sealed class FakeMaxio : HttpMessageHandler
{
    private int _nextId = 1000;
    private readonly ConcurrentDictionary<string, JsonObject> _customers = new();
    private readonly ConcurrentDictionary<string, JsonObject> _subscriptions = new();

    public List<(string Handle, string Name, long PriceInCents, bool Archived)> Products { get; } = new()
    {
        ("basic-plan", "Basic Plan", 2900, false),
        ("eshop-pro", "Pro Plan", 29900, false),
        ("retired-plan", "Retired Plan", 100, true),
    };

    /// <summary>Generates this many extra products, to exercise the page cap.</summary>
    public int ExtraProducts { get; set; }

    public bool RelationshipInvoicing { get; set; } = true;

    /// <summary>Runs on each subscription POST after the record is stored; return a response to replace the 201, or throw to drop the connection.</summary>
    public Func<HttpResponseMessage?>? AfterSubscriptionStored { get; set; }

    /// <summary>When set, a subscription POST is refused with this 422 body and nothing is stored.</summary>
    public string? RejectSubscriptionWith { get; set; }

    public int CustomerPosts;
    public int SubscriptionPosts;
    public ConcurrentQueue<string> SubscriptionBodies { get; } = new();

    public int CustomerCount => _customers.Count;
    public int SubscriptionCount => _subscriptions.Count;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        var query = HttpUtility.ParseQueryString(request.RequestUri.Query);
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);

        if (request.Method == HttpMethod.Get && path == "/site.json")
        {
            return Json(HttpStatusCode.OK, new JsonObject { ["site"] = new JsonObject { ["relationship_invoicing_enabled"] = RelationshipInvoicing } });
        }

        if (request.Method == HttpMethod.Get && Regex.IsMatch(path, "^/product_families/[^/]+/products.json$"))
        {
            var page = int.Parse(query["page"] ?? "1");
            var perPage = int.Parse(query["per_page"] ?? "20");
            var all = Products.Concat(Enumerable.Range(0, ExtraProducts).Select(i => ($"extra-{i}", $"Extra {i}", 100L, false))).ToList();
            var items = new JsonArray(all.Skip((page - 1) * perPage).Take(perPage).Select(p => (JsonNode)new JsonObject
            {
                ["product"] = new JsonObject
                {
                    ["handle"] = p.Item1,
                    ["name"] = p.Item2,
                    ["price_in_cents"] = p.Item3,
                    ["interval"] = 1,
                    ["interval_unit"] = "month",
                    ["archived_at"] = p.Item4 ? "2026-01-01T00:00:00Z" : null,
                },
            }).ToArray());
            return Json(HttpStatusCode.OK, items);
        }

        if (request.Method == HttpMethod.Get && path == "/customers/lookup.json")
        {
            return _customers.TryGetValue(query["reference"] ?? "", out var c)
                ? Json(HttpStatusCode.OK, new JsonObject { ["customer"] = c.DeepClone() })
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        if (request.Method == HttpMethod.Post && path == "/customers.json")
        {
            Interlocked.Increment(ref CustomerPosts);
            var sent = JsonNode.Parse(body!)!["customer"]!;
            var reference = (string)sent["reference"]!;
            var customer = new JsonObject
            {
                ["id"] = Interlocked.Increment(ref _nextId),
                ["reference"] = reference,
                ["email"] = (string?)sent["email"],
            };
            return _customers.TryAdd(reference, customer)
                ? Json(HttpStatusCode.Created, new JsonObject { ["customer"] = customer.DeepClone() })
                : Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray("Reference must be unique.") });
        }

        if (request.Method == HttpMethod.Get && path == "/subscriptions/lookup.json")
        {
            return _subscriptions.TryGetValue(query["reference"] ?? "", out var s)
                ? Json(HttpStatusCode.OK, new JsonObject { ["subscription"] = s.DeepClone() })
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        if (request.Method == HttpMethod.Post && path == "/subscriptions.json")
        {
            Interlocked.Increment(ref SubscriptionPosts);
            SubscriptionBodies.Enqueue(body!);
            if (RejectSubscriptionWith is { } message)
            {
                return Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray(message) });
            }

            var sent = JsonNode.Parse(body!)!["subscription"]!;
            var reference = (string)sent["reference"]!;
            var customer = _customers[(string)sent["customer_reference"]!];
            var product = Products.Single(p => p.Handle == (string)sent["product_handle"]!);
            var subscription = new JsonObject
            {
                ["id"] = Interlocked.Increment(ref _nextId),
                ["state"] = "active",
                ["reference"] = reference,
                ["product_price_in_cents"] = product.PriceInCents,
                ["currency"] = "USD",
                ["current_period_ends_at"] = "2027-01-12T10:00:00+00:00",
                ["next_assessment_at"] = "2027-01-12T10:00:00+00:00",
                ["created_at"] = "2026-12-12T10:00:00+00:00",
                ["product"] = new JsonObject
                {
                    ["handle"] = product.Handle,
                    ["name"] = product.Name,
                    ["price_in_cents"] = product.PriceInCents,
                    ["interval"] = 1,
                    ["interval_unit"] = "month",
                },
                ["customer"] = new JsonObject { ["id"] = (int)customer["id"]!, ["reference"] = (string)customer["reference"]! },
            };
            if (!_subscriptions.TryAdd(reference, subscription))
            {
                return Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray("Reference has already been taken.") });
            }

            return AfterSubscriptionStored?.Invoke()
                ?? Json(HttpStatusCode.Created, new JsonObject { ["subscription"] = subscription.DeepClone() });
        }

        var customerSubscriptions = Regex.Match(path, "^/customers/(\\d+)/subscriptions.json$");
        if (request.Method == HttpMethod.Get && customerSubscriptions.Success)
        {
            var id = int.Parse(customerSubscriptions.Groups[1].Value);
            var mine = _subscriptions.Values
                .Where(s => (int)s["customer"]!["id"]! == id)
                .Select(s => (JsonNode)new JsonObject { ["subscription"] = s.DeepClone() })
                .ToArray();
            return Json(HttpStatusCode.OK, new JsonArray(mine));
        }

        return new HttpResponseMessage(HttpStatusCode.NotImplemented)
        {
            Content = new StringContent($"FakeMaxio has no route for {request.Method} {path}"),
        };
    }

    private static HttpResponseMessage Json(HttpStatusCode status, JsonNode node) => new(status)
    {
        Content = new StringContent(node.ToJsonString(new JsonSerializerOptions()), Encoding.UTF8, "application/json"),
    };
}
