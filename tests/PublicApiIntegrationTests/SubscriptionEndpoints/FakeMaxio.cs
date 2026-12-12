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
/// A stateful, in-memory stand-in for the Maxio endpoints the integration uses, plugged in at the SDK's
/// HttpClient seam. Faults can be injected per write to exercise the converge-on-key paths.
/// </summary>
public sealed class FakeMaxio : HttpMessageHandler
{
    public const string FamilyHandle = "test-family";

    private readonly object _lock = new();
    private int _nextId = 1000;

    public List<JsonObject> Products { get; } = new();
    public Dictionary<string, JsonObject> CustomersByReference { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<JsonObject> Subscriptions { get; } = new();
    public bool? RelationshipInvoicing { get; set; } = true;

    /// <summary>Requests seen, as "METHOD /path".</summary>
    public List<string> Requests { get; } = new();

    /// <summary>Bodies of POST requests, captured while readable.</summary>
    public List<string> PostBodies { get; } = new();

    /// <summary>Fault for the next subscription create: applied once, then cleared.</summary>
    public CreateFault NextSubscriptionCreateFault { get; set; }

    /// <summary>Delay applied to subscription creates (widens race windows).</summary>
    public TimeSpan SubscriptionCreateDelay { get; set; }

    /// <summary>Extra subscriptions returned by the list endpoint for any customer (simulates an ignored filter).</summary>
    public List<JsonObject> ForeignListRows { get; } = new();

    public enum CreateFault
    {
        None,
        /// <summary>Store the record, then drop the connection (outcome unknown to the caller).</summary>
        StoreThenDropConnection,
        /// <summary>Store the record, then answer 422 (as a duplicate-reference refusal would).</summary>
        StoreThenReject422,
        /// <summary>Do not store; answer 422 with a validation error.</summary>
        Reject422,
    }

    public FakeMaxio WithDefaultCatalog()
    {
        Products.Add(Product(1, "pro", "Pro Plan", 29900));
        Products.Add(Product(2, "basic", "Basic Plan", 2900));
        Products.Add(Product(3, "old", "Old Plan", 100, archived: true));
        Products.Add(Product(4, "card-only", "Card Plan", 500, requireCard: true));
        return this;
    }

    public static JsonObject Product(int id, string handle, string name, long priceInCents, bool archived = false, bool requireCard = false) => new()
    {
        ["id"] = id,
        ["handle"] = handle,
        ["name"] = name,
        ["price_in_cents"] = priceInCents,
        ["interval"] = 1,
        ["interval_unit"] = "month",
        ["require_credit_card"] = requireCard,
        ["archived_at"] = archived ? "2026-01-01T00:00:00Z" : null,
    };

    public int CountRequests(string methodAndPath)
    {
        lock (_lock) return Requests.Count(r => r == methodAndPath);
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath);
        var query = HttpUtility.ParseQueryString(request.RequestUri.Query);
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        lock (_lock)
        {
            Requests.Add($"{request.Method} {path}");
            if (body is not null) PostBodies.Add(body);
        }

        if (request.Method == HttpMethod.Get && path == $"/product_families/handle:{FamilyHandle}/products.json")
        {
            var page = int.Parse(query["page"] ?? "1");
            var perPage = int.Parse(query["per_page"] ?? "20");
            var rows = Products.Skip((page - 1) * perPage).Take(perPage).Select(p => new JsonObject { ["product"] = p.DeepClone() });
            return Json(HttpStatusCode.OK, new JsonArray(rows.ToArray<JsonNode?>()));
        }

        if (request.Method == HttpMethod.Get && path.StartsWith("/product_families/", StringComparison.Ordinal))
            return Json(HttpStatusCode.NotFound, JsonValue.Create("Not Found"));

        if (request.Method == HttpMethod.Get && path == "/site.json")
            return Json(HttpStatusCode.OK, new JsonObject { ["site"] = new JsonObject { ["id"] = 1, ["relationship_invoicing_enabled"] = RelationshipInvoicing } });

        if (request.Method == HttpMethod.Get && path == "/customers/lookup.json")
        {
            lock (_lock)
            {
                return CustomersByReference.TryGetValue(query["reference"] ?? "", out var c)
                    ? Json(HttpStatusCode.OK, new JsonObject { ["customer"] = c.DeepClone() })
                    : Json(HttpStatusCode.NotFound, new JsonObject { ["errors"] = new JsonArray("Not Found") });
            }
        }

        if (request.Method == HttpMethod.Post && path == "/customers.json")
        {
            var c = JsonNode.Parse(body!)!["customer"]!.AsObject();
            var reference = c["reference"]!.GetValue<string>();
            lock (_lock)
            {
                if (CustomersByReference.ContainsKey(reference))
                    return Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray("Reference: must be unique - that value has been taken.") });
                var customer = new JsonObject
                {
                    ["id"] = _nextId++,
                    ["reference"] = reference,
                    ["email"] = c["email"]?.GetValue<string>(),
                    ["first_name"] = c["first_name"]?.GetValue<string>(),
                    ["last_name"] = c["last_name"]?.GetValue<string>(),
                };
                CustomersByReference[reference] = customer;
                return Json(HttpStatusCode.Created, new JsonObject { ["customer"] = customer.DeepClone() });
            }
        }

        if (request.Method == HttpMethod.Get && path == "/subscriptions/lookup.json")
        {
            lock (_lock)
            {
                var s = Subscriptions.FirstOrDefault(x => x["reference"]?.GetValue<string>() == query["reference"]);
                return s is null
                    ? new HttpResponseMessage(HttpStatusCode.NotFound)
                    : Json(HttpStatusCode.OK, new JsonObject { ["subscription"] = s.DeepClone() });
            }
        }

        if (request.Method == HttpMethod.Post && path == "/subscriptions.json")
        {
            if (SubscriptionCreateDelay > TimeSpan.Zero)
                await Task.Delay(SubscriptionCreateDelay, cancellationToken);

            var s = JsonNode.Parse(body!)!["subscription"]!.AsObject();
            CreateFault fault;
            lock (_lock)
            {
                fault = NextSubscriptionCreateFault;
                NextSubscriptionCreateFault = CreateFault.None;
            }

            if (fault == CreateFault.Reject422)
                return Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray("No payment method was on file for the $299.00 balance") });

            JsonObject created;
            lock (_lock)
            {
                var reference = s["reference"]?.GetValue<string>();
                if (reference is not null && Subscriptions.Any(x => x["reference"]?.GetValue<string>() == reference))
                    return Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray("Reference must be unique") });

                var customerId = s["customer_id"]!.GetValue<int>();
                var product = Products.First(p => p["handle"]!.GetValue<string>() == s["product_handle"]!.GetValue<string>());
                created = new JsonObject
                {
                    ["id"] = _nextId++,
                    ["state"] = "active",
                    ["reference"] = reference,
                    ["product_price_in_cents"] = product["price_in_cents"]!.DeepClone(),
                    ["currency"] = "USD",
                    ["current_period_ends_at"] = "2027-01-12T12:00:00-05:00",
                    ["activated_at"] = "2026-12-12T12:00:00-05:00",
                    ["created_at"] = "2026-12-12T12:00:00-05:00",
                    ["payment_collection_method"] = s["payment_collection_method"]?.DeepClone(),
                    ["product"] = product.DeepClone(),
                    ["customer"] = new JsonObject { ["id"] = customerId },
                };
                Subscriptions.Add(created);
            }

            return fault switch
            {
                CreateFault.StoreThenDropConnection => throw new HttpRequestException("connection reset by peer"),
                CreateFault.StoreThenReject422 => Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray("Reference must be unique") }),
                _ => Json(HttpStatusCode.Created, new JsonObject { ["subscription"] = created.DeepClone() }),
            };
        }

        if (request.Method == HttpMethod.Get && path == "/subscriptions.json")
        {
            var customerId = int.Parse(query["customer_id"] ?? "0");
            var page = int.Parse(query["page"] ?? "1");
            var perPage = int.Parse(query["per_page"] ?? "20");
            lock (_lock)
            {
                var all = Subscriptions.Where(x => x["customer"]!["id"]!.GetValue<int>() == customerId).Concat(ForeignListRows);
                var rows = all.Skip((page - 1) * perPage).Take(perPage).Select(x => new JsonObject { ["subscription"] = x.DeepClone() });
                return Json(HttpStatusCode.OK, new JsonArray(rows.ToArray<JsonNode?>()));
            }
        }

        return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("unexpected route " + path) };
    }

    private static HttpResponseMessage Json(HttpStatusCode status, JsonNode? node) => new(status)
    {
        Content = new StringContent(node?.ToJsonString() ?? "null", Encoding.UTF8, "application/json"),
    };
}
