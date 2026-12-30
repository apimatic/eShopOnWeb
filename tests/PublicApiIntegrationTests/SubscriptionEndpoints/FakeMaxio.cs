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

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// An in-memory stand-in for the Maxio endpoints the integration uses, plugged in as the SDK's HttpClient handler.
/// Records every request (method, path, body) and can be told to fail a given write.
/// </summary>
public sealed class FakeMaxio : HttpMessageHandler
{
    public sealed record Product(int Id, string Handle, string Name, long PriceInCents, bool Archived = false);
    public sealed record RecordedRequest(HttpMethod Method, string Path, string Query, string? Body);

    private readonly object _gate = new();
    private int _nextId = 1000;

    public List<Product> Products { get; } = new()
    {
        new Product(1, "eshop-pro", "Pro Plan", 29900),
        new Product(2, "basic-plan", "Basic Plan", 2900),
        new Product(3, "old-plan", "Old Plan", 100, Archived: true),
    };

    /// <summary>reference → customer id</summary>
    public Dictionary<string, int> Customers { get; } = new(StringComparer.OrdinalIgnoreCase);

    public Dictionary<int, (int CustomerId, string ProductHandle, string State)> Subscriptions { get; } = new();

    /// <summary>What GET /site.json reports as relationship_invoicing_enabled.</summary>
    public bool? RelationshipInvoicing { get; set; } = true;

    /// <summary>The payment_collection_method sent with each subscription create, by subscription id.</summary>
    public Dictionary<int, string?> CollectionMethods { get; } = new();

    public ConcurrentQueue<RecordedRequest> Requests { get; } = new();

    /// <summary>"POST /subscriptions.json" etc. → what to do instead of (or after) acting.</summary>
    public Dictionary<string, Failure> Failures { get; } = new();

    /// <summary>Delay before answering a write, to make concurrent requests overlap.</summary>
    public TimeSpan WriteDelay { get; set; } = TimeSpan.Zero;

    public enum Failure
    {
        /// <summary>Act, then drop the connection (outcome unknown to the caller).</summary>
        ActThenDrop,
        /// <summary>Drop the connection without acting.</summary>
        DropWithoutActing,
        /// <summary>Answer 422 with an error list, without acting.</summary>
        Reject422,
        /// <summary>Answer 503 without acting.</summary>
        Unavailable503,
        /// <summary>Answer 401 without acting.</summary>
        Unauthorized401,
    }

    public int Count(string method, string pathPattern) =>
        Requests.Count(r => r.Method.Method == method && Regex.IsMatch(r.Path, "^" + pathPattern + "$"));

    public int AddSubscription(int customerId, string productHandle, string state)
    {
        lock (_gate)
        {
            var id = ++_nextId;
            Subscriptions[id] = (customerId, productHandle, state);
            return id;
        }
    }

    public int AddCustomer(string reference)
    {
        lock (_gate)
        {
            var id = ++_nextId;
            Customers[reference] = id;
            return id;
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        var path = request.RequestUri!.AbsolutePath;
        Requests.Enqueue(new RecordedRequest(request.Method, path, request.RequestUri.Query, body));

        var key = $"{request.Method.Method} {Regex.Replace(path, @"/\d+", "/{id}")}";
        Failures.TryGetValue(key, out var failure);
        var hasFailure = Failures.ContainsKey(key);

        if (request.Method != HttpMethod.Get && WriteDelay > TimeSpan.Zero)
            await Task.Delay(WriteDelay, cancellationToken);

        if (hasFailure)
        {
            switch (failure)
            {
                case Failure.DropWithoutActing:
                    throw new HttpRequestException("connection reset (fake)");
                case Failure.Reject422:
                    return Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray("Rejected by fake Maxio") });
                case Failure.Unavailable503:
                    return Json(HttpStatusCode.ServiceUnavailable, new JsonObject { ["errors"] = new JsonArray("down") });
                case Failure.Unauthorized401:
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("") };
            }
        }

        var response = Handle(request.Method, path, request.RequestUri.Query, body);
        if (hasFailure && failure == Failure.ActThenDrop)
            throw new HttpRequestException("connection dropped after acting (fake)");
        return response;
    }

    private HttpResponseMessage Handle(HttpMethod method, string path, string query, string? body)
    {
        lock (_gate)
        {
            Match m;
            if (method == HttpMethod.Get && (m = Regex.Match(path, @"^/product_families/([^/]+)/products\.json$")).Success)
            {
                var page = int.Parse(QueryValue(query, "page") ?? "1");
                var perPage = int.Parse(QueryValue(query, "per_page") ?? "20");
                var items = Products.Where(p => !p.Archived || QueryValue(query, "include_archived") == "true")
                    .Skip((page - 1) * perPage).Take(perPage)
                    .Select(p => (JsonNode)new JsonObject { ["product"] = ProductJson(p) });
                return Json(HttpStatusCode.OK, new JsonArray(items.ToArray()));
            }

            if (method == HttpMethod.Get && path == "/site.json")
            {
                return Json(HttpStatusCode.OK, new JsonObject
                {
                    ["site"] = new JsonObject { ["id"] = 1, ["subdomain"] = "fake", ["test"] = true, ["relationship_invoicing_enabled"] = RelationshipInvoicing },
                });
            }

            if (method == HttpMethod.Get && path == "/customers/lookup.json")
            {
                var reference = Uri.UnescapeDataString(QueryValue(query, "reference") ?? "");
                return Customers.TryGetValue(reference, out var id)
                    ? Json(HttpStatusCode.OK, new JsonObject { ["customer"] = CustomerJson(id, reference) })
                    : Json(HttpStatusCode.NotFound, new JsonObject { ["errors"] = new JsonArray("Not Found") });
            }

            if (method == HttpMethod.Post && path == "/customers.json")
            {
                var customer = JsonNode.Parse(body!)!["customer"]!;
                var reference = customer["reference"]!.GetValue<string>();
                if (Customers.ContainsKey(reference))
                    return Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray("Reference must be unique") });
                var id = ++_nextId;
                Customers[reference] = id;
                return Json(HttpStatusCode.Created, new JsonObject { ["customer"] = CustomerJson(id, reference) });
            }

            if (method == HttpMethod.Get && (m = Regex.Match(path, @"^/customers/(\d+)/subscriptions\.json$")).Success)
            {
                var customerId = int.Parse(m.Groups[1].Value);
                var items = Subscriptions.Where(s => s.Value.CustomerId == customerId)
                    .Select(s => (JsonNode)new JsonObject { ["subscription"] = SubscriptionJson(s.Key) });
                return Json(HttpStatusCode.OK, new JsonArray(items.ToArray()));
            }

            if (method == HttpMethod.Post && path == "/subscriptions.json")
            {
                var sub = JsonNode.Parse(body!)!["subscription"]!;
                var handle = sub["product_handle"]!.GetValue<string>();
                var customerId = sub["customer_id"]!.GetValue<int>();
                var collection = sub["payment_collection_method"]?.GetValue<string>();
                if (collection is null or "automatic")
                    return Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray("No payment method was on file for the balance") });
                var id = ++_nextId;
                Subscriptions[id] = (customerId, handle, "active");
                CollectionMethods[id] = collection;
                return Json(HttpStatusCode.Created, new JsonObject { ["subscription"] = SubscriptionJson(id) });
            }

            if ((m = Regex.Match(path, @"^/subscriptions/(\d+)\.json$")).Success)
            {
                var id = int.Parse(m.Groups[1].Value);
                if (!Subscriptions.TryGetValue(id, out var existing))
                    return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("") };

                if (method == HttpMethod.Get)
                    return Json(HttpStatusCode.OK, new JsonObject { ["subscription"] = SubscriptionJson(id) });

                if (method == HttpMethod.Put)
                {
                    var handle = JsonNode.Parse(body!)!["subscription"]!["product_handle"]!.GetValue<string>();
                    Subscriptions[id] = existing with { ProductHandle = handle };
                    return Json(HttpStatusCode.OK, new JsonObject { ["subscription"] = SubscriptionJson(id) });
                }

                if (method == HttpMethod.Delete)
                {
                    if (existing.State == "canceled")
                        return Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray("The subscription is already canceled") });
                    Subscriptions[id] = existing with { State = "canceled" };
                    return Json(HttpStatusCode.OK, new JsonObject { ["subscription"] = SubscriptionJson(id) });
                }
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
        }
    }

    private JsonObject ProductJson(Product p) => new()
    {
        ["id"] = p.Id,
        ["handle"] = p.Handle,
        ["name"] = p.Name,
        ["price_in_cents"] = p.PriceInCents,
        ["interval"] = 1,
        ["interval_unit"] = "month",
        ["archived_at"] = p.Archived ? "2024-01-01T00:00:00-05:00" : null,
    };

    private static JsonObject CustomerJson(int id, string reference) => new()
    {
        ["id"] = id,
        ["reference"] = reference,
        ["email"] = reference,
        ["first_name"] = "x",
        ["last_name"] = "y",
    };

    private JsonObject SubscriptionJson(int id)
    {
        var s = Subscriptions[id];
        var product = Products.First(p => p.Handle == s.ProductHandle);
        return new JsonObject
        {
            ["id"] = id,
            ["state"] = s.State,
            ["product_price_in_cents"] = product.PriceInCents,
            ["current_period_ends_at"] = "2027-01-30T10:00:00-05:00",
            ["next_assessment_at"] = "2027-01-30T10:00:00-05:00",
            ["canceled_at"] = s.State == "canceled" ? "2026-12-30T10:00:00-05:00" : null,
            ["product"] = ProductJson(product),
            ["payment_collection_method"] = CollectionMethods.TryGetValue(id, out var c) ? c : "automatic",
        };
    }

    private static string? QueryValue(string query, string name)
    {
        foreach (var part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = part.Split('=', 2);
            if (kv[0] == name)
                return kv.Length > 1 ? kv[1] : "";
        }
        return null;
    }

    private static HttpResponseMessage Json(HttpStatusCode status, JsonNode node) => new(status)
    {
        Content = new StringContent(node.ToJsonString(new JsonSerializerOptions()), Encoding.UTF8, "application/json"),
    };
}
