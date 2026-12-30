using System;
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
/// A small, stateful stand-in for the Maxio Advanced Billing HTTP API, plugged in at the SDK's HttpClient seam.
/// Implements only the routes the subscription integration uses.
/// </summary>
public sealed class FakeMaxio : HttpMessageHandler
{
    private readonly object _gate = new();
    private int _nextId = 1000;

    public bool RelationshipInvoicing { get; set; } = true;
    public List<(string Handle, string Name, long PriceInCents)> Products { get; } = new()
    {
        ("eshop-pro", "Pro Plan", 29900),
        ("basic-plan", "Basic Plan", 2900),
    };

    public Dictionary<string, (int Id, string Reference, string Email)> Customers { get; } = new();
    public Dictionary<int, FakeSubscription> Subscriptions { get; } = new();

    /// <summary>Every request as "METHOD /path", in order.</summary>
    public List<string> Requests { get; } = new();
    public List<string?> Bodies { get; } = new();

    /// <summary>Delay applied to writes, to widen race windows.</summary>
    public TimeSpan WriteDelay { get; set; } = TimeSpan.Zero;

    /// <summary>When set, the next subscription create is applied and then the connection "drops".</summary>
    public bool DropConnectionAfterNextSubscriptionCreate { get; set; }

    /// <summary>When set, subscription creates are refused with this 422 error.</summary>
    public string? RejectSubscriptionCreateWith { get; set; }

    public int Count(string methodAndPathPrefix) => Requests.Count(r => r.StartsWith(methodAndPathPrefix, StringComparison.Ordinal));

    public sealed class FakeSubscription
    {
        public int Id;
        public int CustomerId;
        public string Reference = "";
        public string ProductHandle = "";
        public string State = "active";
        public string? CollectionMethod;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = StripBasePath(Uri.UnescapeDataString(request.RequestUri!.AbsolutePath));
        var query = HttpUtility.ParseQueryString(request.RequestUri.Query);
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        lock (_gate)
        {
            Requests.Add($"{request.Method} {path}");
            Bodies.Add(body);
        }

        if (request.Method != HttpMethod.Get && WriteDelay > TimeSpan.Zero)
        {
            await Task.Delay(WriteDelay, cancellationToken);
        }

        lock (_gate)
        {
            return Route(request.Method, path, query, body);
        }
    }

    /// <summary>Drops any path prefix a configured base URL adds (e.g. a proxy path).</summary>
    private static string StripBasePath(string path)
    {
        var roots = new[] { "/site.json", "/product_families/", "/customers", "/subscriptions" };
        var starts = roots.Select(r => path.IndexOf(r, StringComparison.Ordinal)).Where(i => i >= 0).ToList();
        return starts.Count == 0 ? path : path[starts.Min()..];
    }

    private HttpResponseMessage Route(HttpMethod method, string path, System.Collections.Specialized.NameValueCollection query, string? body)
    {
        if (method == HttpMethod.Get && path == "/site.json")
        {
            return Json(200, new JsonObject { ["site"] = new JsonObject { ["id"] = 1, ["relationship_invoicing_enabled"] = RelationshipInvoicing } });
        }

        if (method == HttpMethod.Get && path.StartsWith("/product_families/handle:", StringComparison.Ordinal) && path.EndsWith("/products.json", StringComparison.Ordinal))
        {
            var page = int.Parse(query["page"] ?? "1");
            var items = page == 1 ? Products.Select(p => (JsonNode)new JsonObject { ["product"] = ProductJson(p.Handle) }).ToArray() : Array.Empty<JsonNode>();
            return Json(200, new JsonArray(items));
        }

        if (method == HttpMethod.Get && path == "/customers/lookup.json")
        {
            var reference = query["reference"]!;
            return Customers.TryGetValue(reference, out var c)
                ? Json(200, new JsonObject { ["customer"] = CustomerJson(c) })
                : Json(404, new JsonObject { ["errors"] = new JsonArray("Not found") });
        }

        if (method == HttpMethod.Post && path == "/customers.json")
        {
            var customer = JsonNode.Parse(body!)!["customer"]!;
            var reference = customer["reference"]!.GetValue<string>();
            if (Customers.ContainsKey(reference))
            {
                return Json(422, new JsonObject { ["errors"] = new JsonArray("Reference: must be unique - that value has been taken.") });
            }

            var created = (++_nextId, reference, customer["email"]!.GetValue<string>());
            Customers[reference] = created;
            return Json(201, new JsonObject { ["customer"] = CustomerJson(created) });
        }

        if (method == HttpMethod.Get && path == "/subscriptions.json")
        {
            var customerId = int.Parse(query["customer_id"]!);
            var page = int.Parse(query["page"] ?? "1");
            var rows = page == 1
                ? Subscriptions.Values.Where(s => s.CustomerId == customerId).Select(s => (JsonNode)new JsonObject { ["subscription"] = SubscriptionJson(s) }).ToArray()
                : Array.Empty<JsonNode>();
            return Json(200, new JsonArray(rows));
        }

        if (method == HttpMethod.Post && path == "/subscriptions.json")
        {
            if (RejectSubscriptionCreateWith is { } error)
            {
                return Json(422, new JsonObject { ["errors"] = new JsonArray(error) });
            }

            var sub = JsonNode.Parse(body!)!["subscription"]!;
            var customerId = sub["customer_id"]!.GetValue<int>();
            var customer = Customers.Values.Single(c => c.Id == customerId);
            var created = new FakeSubscription
            {
                Id = ++_nextId,
                CustomerId = customerId,
                Reference = customer.Reference,
                ProductHandle = sub["product_handle"]!.GetValue<string>(),
                CollectionMethod = sub["payment_collection_method"]?.GetValue<string>(),
            };
            Subscriptions[created.Id] = created;

            if (DropConnectionAfterNextSubscriptionCreate)
            {
                DropConnectionAfterNextSubscriptionCreate = false;
                throw new HttpRequestException("connection reset by peer (simulated)");
            }

            return Json(201, new JsonObject { ["subscription"] = SubscriptionJson(created) });
        }

        if (path.StartsWith("/subscriptions/", StringComparison.Ordinal) && path.EndsWith(".json", StringComparison.Ordinal))
        {
            var id = int.Parse(path["/subscriptions/".Length..^".json".Length]);
            if (!Subscriptions.TryGetValue(id, out var s))
            {
                return Json(404, new JsonObject());
            }

            if (method == HttpMethod.Get)
            {
                return Json(200, new JsonObject { ["subscription"] = SubscriptionJson(s) });
            }

            if (method == HttpMethod.Put)
            {
                var handle = JsonNode.Parse(body!)!["subscription"]!["product_handle"]!.GetValue<string>();
                s.ProductHandle = handle;
                return Json(200, new JsonObject { ["subscription"] = SubscriptionJson(s) });
            }

            if (method == HttpMethod.Delete)
            {
                if (s.State == "canceled")
                {
                    return Json(422, new JsonObject { ["errors"] = new JsonArray("The subscription is already canceled") });
                }

                s.State = "canceled";
                return Json(200, new JsonObject { ["subscription"] = SubscriptionJson(s) });
            }
        }

        return Json(500, new JsonObject { ["errors"] = new JsonArray($"FakeMaxio: no route for {method} {path}") });
    }

    private JsonObject ProductJson(string handle)
    {
        var p = Products.Single(x => x.Handle == handle);
        return new JsonObject
        {
            ["id"] = Math.Abs(handle.GetHashCode()) % 100000,
            ["handle"] = p.Handle,
            ["name"] = p.Name,
            ["price_in_cents"] = p.PriceInCents,
            ["interval"] = 1,
            ["interval_unit"] = "month",
        };
    }

    private static JsonObject CustomerJson((int Id, string Reference, string Email) c) => new()
    {
        ["id"] = c.Id,
        ["reference"] = c.Reference,
        ["email"] = c.Email,
    };

    private JsonObject SubscriptionJson(FakeSubscription s) => new()
    {
        ["id"] = s.Id,
        ["state"] = s.State,
        ["product"] = ProductJson(s.ProductHandle),
        ["product_price_in_cents"] = Products.Single(p => p.Handle == s.ProductHandle).PriceInCents,
        ["customer"] = new JsonObject { ["id"] = s.CustomerId, ["reference"] = s.Reference },
        ["currency"] = "USD",
        ["next_assessment_at"] = "2027-01-30T12:00:00-05:00",
        ["payment_collection_method"] = s.CollectionMethod,
    };

    private static HttpResponseMessage Json(int status, JsonNode body) => new((HttpStatusCode)status)
    {
        Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
    };
}
