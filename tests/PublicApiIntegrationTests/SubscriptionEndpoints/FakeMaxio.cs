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
using System.Web;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// A stateful stand-in for the Maxio Advanced Billing HTTP API, plugged in as the primary handler of the
/// SDK's named HttpClient. It serves only the routes the integration uses, records every request, and can be
/// told to fail a write after it has acted (a dropped connection).
/// </summary>
public sealed class FakeMaxio : HttpMessageHandler
{
    private readonly object _lock = new();
    private int _nextId = 1000;

    public List<(int Id, string Handle, string Name, long PriceInCents, bool Archived)> Products { get; } = new()
    {
        (1, "eshop-pro", "Pro Plan", 29900, false),
        (2, "basic-plan", "Basic Plan", 2900, false),
        (3, "old-plan", "Retired Plan", 100, true),
    };

    public bool RelationshipInvoicing { get; set; } = true;

    /// <summary>reference → customer JSON node</summary>
    public ConcurrentDictionary<string, JsonObject> Customers { get; } = new();

    /// <summary>reference → subscription JSON node</summary>
    public ConcurrentDictionary<string, JsonObject> Subscriptions { get; } = new();

    public ConcurrentQueue<(HttpMethod Method, string Path, string? Body)> Requests { get; } = new();

    /// <summary>When set, the next subscription POST is carried out and then the connection "drops".</summary>
    public bool DropNextSubscriptionResponse { get; set; }

    /// <summary>When set, subscription POSTs are refused with this 422 error list.</summary>
    public string[]? RejectSubscriptionsWith { get; set; }

    /// <summary>Artificial latency for writes, to widen race windows.</summary>
    public TimeSpan WriteDelay { get; set; } = TimeSpan.FromMilliseconds(150);

    public int Count(HttpMethod method, string pathSuffix) =>
        Requests.Count(r => r.Method == method && r.Path.EndsWith(pathSuffix, StringComparison.Ordinal));

    public void SeedSubscription(string customerReference, string subscriptionReference, string productHandle)
    {
        var customer = AddCustomer(customerReference, "seed@example.com");
        var product = Products.Single(p => p.Handle == productHandle);
        AddSubscription(subscriptionReference, customer, product, "remittance");
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        var path = request.RequestUri!.AbsolutePath;
        Requests.Enqueue((request.Method, path, body));
        var query = HttpUtility.ParseQueryString(request.RequestUri.Query);

        if (request.Headers.Authorization?.Scheme != "Basic")
        {
            return Json(HttpStatusCode.Unauthorized, new JsonObject { ["errors"] = new JsonArray("unauthorized") });
        }

        if (request.Method == HttpMethod.Get && path.StartsWith("/product_families/", StringComparison.Ordinal) && path.EndsWith("/products.json", StringComparison.Ordinal))
        {
            var page = int.Parse(query["page"] ?? "1");
            var perPage = int.Parse(query["per_page"] ?? "20");
            var items = Products.Skip((page - 1) * perPage).Take(perPage).Select(p => (JsonNode)new JsonObject
            {
                ["product"] = new JsonObject
                {
                    ["id"] = p.Id,
                    ["handle"] = p.Handle,
                    ["name"] = p.Name,
                    ["price_in_cents"] = p.PriceInCents,
                    ["interval"] = 1,
                    ["interval_unit"] = "month",
                    ["archived_at"] = p.Archived ? "2026-01-01T00:00:00-05:00" : null,
                },
            });
            return Json(HttpStatusCode.OK, new JsonArray(items.ToArray()));
        }

        if (request.Method == HttpMethod.Get && path == "/site.json")
        {
            return Json(HttpStatusCode.OK, new JsonObject
            {
                ["site"] = new JsonObject { ["id"] = 1, ["relationship_invoicing_enabled"] = RelationshipInvoicing },
            });
        }

        if (request.Method == HttpMethod.Get && path == "/customers/lookup.json")
        {
            return Customers.TryGetValue(query["reference"] ?? string.Empty, out var c)
                ? Json(HttpStatusCode.OK, new JsonObject { ["customer"] = c.DeepClone() })
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        if (request.Method == HttpMethod.Post && path == "/customers.json")
        {
            await Task.Delay(WriteDelay, cancellationToken);
            var attrs = JsonNode.Parse(body!)!["customer"]!;
            var reference = (string?)attrs["reference"];
            lock (_lock)
            {
                if (reference is not null && Customers.ContainsKey(reference))
                {
                    return Json(HttpStatusCode.UnprocessableEntity,
                        new JsonObject { ["errors"] = new JsonArray("Reference: must be unique - that value has been taken.") });
                }

                var customer = AddCustomer(reference, (string)attrs["email"]!);
                return Json(HttpStatusCode.Created, new JsonObject { ["customer"] = customer.DeepClone() });
            }
        }

        if (request.Method == HttpMethod.Get && path == "/subscriptions/lookup.json")
        {
            return Subscriptions.TryGetValue(query["reference"] ?? string.Empty, out var s)
                ? Json(HttpStatusCode.OK, new JsonObject { ["subscription"] = s.DeepClone() })
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        if (request.Method == HttpMethod.Post && path == "/subscriptions.json")
        {
            await Task.Delay(WriteDelay, cancellationToken);
            if (RejectSubscriptionsWith is not null)
            {
                return Json(HttpStatusCode.UnprocessableEntity,
                    new JsonObject { ["errors"] = new JsonArray(RejectSubscriptionsWith.Select(e => (JsonNode)e!).ToArray()) });
            }

            var attrs = JsonNode.Parse(body!)!["subscription"]!;
            var customerId = (int)attrs["customer_id"]!;
            var customer = Customers.Values.Single(c => (int)c["id"]! == customerId);
            var product = Products.Single(p => p.Handle == (string)attrs["product_handle"]!);
            JsonObject subscription;
            lock (_lock)
            {
                subscription = AddSubscription((string)attrs["reference"]!, customer, product, (string?)attrs["payment_collection_method"]);
            }

            if (DropNextSubscriptionResponse)
            {
                DropNextSubscriptionResponse = false;
                throw new HttpRequestException("connection reset by peer (simulated, after the provider acted)");
            }

            return Json(HttpStatusCode.Created, new JsonObject { ["subscription"] = subscription.DeepClone() });
        }

        if (request.Method == HttpMethod.Get && path.StartsWith("/customers/", StringComparison.Ordinal) && path.EndsWith("/subscriptions.json", StringComparison.Ordinal))
        {
            var id = int.Parse(path.Split('/')[2]);
            var list = Subscriptions.Values
                .Where(s => (int)s["customer"]!["id"]! == id)
                .Select(s => (JsonNode)new JsonObject { ["subscription"] = s.DeepClone() })
                .ToArray();
            return Json(HttpStatusCode.OK, new JsonArray(list));
        }

        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    private JsonObject AddCustomer(string? reference, string email)
    {
        var customer = new JsonObject
        {
            ["id"] = Interlocked.Increment(ref _nextId),
            ["first_name"] = "Test",
            ["last_name"] = "Shopper",
            ["email"] = email,
            ["reference"] = reference,
        };
        if (reference is not null)
        {
            Customers[reference] = customer;
        }

        return customer;
    }

    private JsonObject AddSubscription(string reference, JsonObject customer,
        (int Id, string Handle, string Name, long PriceInCents, bool Archived) product, string? collectionMethod)
    {
        var subscription = new JsonObject
        {
            ["id"] = Interlocked.Increment(ref _nextId),
            ["state"] = "active",
            ["reference"] = reference,
            ["product_price_in_cents"] = product.PriceInCents,
            ["currency"] = "USD",
            ["payment_collection_method"] = collectionMethod,
            ["created_at"] = "2026-12-12T10:00:00-05:00",
            ["current_period_ends_at"] = "2027-01-12T10:00:00-05:00",
            ["next_assessment_at"] = "2027-01-12T10:00:00-05:00",
            ["customer"] = customer.DeepClone(),
            ["product"] = new JsonObject
            {
                ["id"] = product.Id,
                ["handle"] = product.Handle,
                ["name"] = product.Name,
                ["price_in_cents"] = product.PriceInCents,
                ["interval"] = 1,
                ["interval_unit"] = "month",
            },
        };
        Subscriptions[reference] = subscription;
        return subscription;
    }

    private static HttpResponseMessage Json(HttpStatusCode status, JsonNode node) => new(status)
    {
        Content = new StringContent(node.ToJsonString(), Encoding.UTF8, "application/json"),
    };
}
