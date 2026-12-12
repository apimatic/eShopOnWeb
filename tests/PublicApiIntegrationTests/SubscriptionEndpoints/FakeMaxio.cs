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

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>What the fake does with the next subscription create.</summary>
public enum CreateFault
{
    None,
    /// <summary>Maxio creates the subscription, then the connection drops before the response arrives.</summary>
    DropAfterCommit,
    /// <summary>The connection drops before Maxio processes anything.</summary>
    DropBeforeCommit,
    /// <summary>Maxio refuses the subscription with a 422 error list.</summary>
    Reject422,
}

/// <summary>
/// A small in-memory stand-in for the Maxio Advanced Billing API, plugged in as the primary handler of
/// the SDK's named HttpClient. It serves only the routes the integration uses and counts the writes
/// that actually reached it, so tests can assert "exactly one create".
/// </summary>
public sealed class FakeMaxio : HttpMessageHandler
{
    private readonly object _gate = new();
    private readonly Dictionary<string, int> _customersByReference = new();
    private readonly Dictionary<int, JsonObject> _subscriptions = new();
    private int _nextId = 1000;

    public List<(HttpMethod Method, Uri Uri)> Requests { get; } = new();
    public int CustomerCreates { get; private set; }
    public int SubscriptionCreates { get; private set; }

    /// <summary>Faults applied to successive subscription creates; empty means no fault.</summary>
    public Queue<CreateFault> CreateFaults { get; } = new();

    /// <summary>When true, the next customer create is committed and then the connection drops.</summary>
    public bool DropNextCustomerCreateAfterCommit { get; set; }

    /// <summary>When true, subscription lookups by reference fail with a 400.</summary>
    public bool FailSubscriptionLookups { get; set; }

    /// <summary>Delay before a subscription create is processed, to widen race windows.</summary>
    public TimeSpan CreateDelay { get; set; } = TimeSpan.Zero;

    public static readonly (string Handle, string Name, long Cents, bool RequireCard)[] Plans =
    [
        ("eshop-pro", "Pro Plan", 29900, false),
        ("basic-plan", "Basic Plan", 2900, false),
        ("card-plan", "Card Plan", 4900, true),
    ];

    public int SubscriptionCount { get { lock (_gate) { return _subscriptions.Count; } } }

    /// <summary>What GET /site.json reports for relationship_invoicing_enabled.</summary>
    public bool RelationshipInvoicing { get; set; } = true;

    /// <summary>The payment_collection_method of every subscription create received.</summary>
    public List<string?> CollectionMethodsSent { get; } = new();

    public void CancelSubscription(int id)
    {
        lock (_gate) { _subscriptions[id]["state"] = "canceled"; }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        var path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath);
        var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query);
        lock (_gate) { Requests.Add((request.Method, request.RequestUri)); }

        if (request.Headers.Authorization?.Scheme != "Basic")
        {
            return Json(HttpStatusCode.Unauthorized, "{}");
        }

        if (request.Method == HttpMethod.Get && path.StartsWith("/product_families/") && path.EndsWith("/products.json"))
        {
            if (path != "/product_families/handle:test-family/products.json")
            {
                return Json(HttpStatusCode.NotFound, "\"Product family not found\"");
            }
            var page = int.Parse(query["page"] ?? "1");
            var items = page == 1
                ? Plans.Select((p, i) => new JsonObject
                {
                    ["product"] = new JsonObject
                    {
                        ["id"] = 7000 + i,
                        ["handle"] = p.Handle,
                        ["name"] = p.Name,
                        ["description"] = p.Name + " description",
                        ["price_in_cents"] = p.Cents,
                        ["interval"] = 1,
                        ["interval_unit"] = "month",
                        ["require_credit_card"] = p.RequireCard,
                    },
                }).ToArray<JsonNode?>()
                : Array.Empty<JsonNode?>();
            return Json(HttpStatusCode.OK, new JsonArray(items).ToJsonString());
        }

        if (request.Method == HttpMethod.Get && path == "/site.json")
        {
            return Json(HttpStatusCode.OK, JsonSerializer.Serialize(new { site = new { id = 1, subdomain = "test-site", relationship_invoicing_enabled = RelationshipInvoicing } }));
        }

        if (request.Method == HttpMethod.Get && path == "/customers/lookup.json")
        {
            lock (_gate)
            {
                return _customersByReference.TryGetValue(query["reference"] ?? "", out var id)
                    ? Json(HttpStatusCode.OK, CustomerJson(id, query["reference"]!))
                    : Json(HttpStatusCode.NotFound, "{\"errors\":[\"Not Found\"]}");
            }
        }

        if (request.Method == HttpMethod.Post && path == "/customers.json")
        {
            var customer = JsonNode.Parse(body!)!["customer"]!;
            var reference = customer["reference"]!.GetValue<string>();
            lock (_gate)
            {
                CustomerCreates++;
                if (_customersByReference.ContainsKey(reference))
                {
                    return Json(HttpStatusCode.UnprocessableEntity, "{\"errors\":[\"Reference must be unique.\"]}");
                }
                var id = _nextId++;
                _customersByReference[reference] = id;
                if (DropNextCustomerCreateAfterCommit)
                {
                    DropNextCustomerCreateAfterCommit = false;
                    throw new HttpRequestException("connection reset (after customer commit)");
                }
                return Json(HttpStatusCode.Created, CustomerJson(id, reference));
            }
        }

        if (request.Method == HttpMethod.Get && path.StartsWith("/customers/") && path.EndsWith("/subscriptions.json"))
        {
            var customerId = int.Parse(path.Split('/')[2]);
            lock (_gate)
            {
                var list = _subscriptions.Values
                    .Where(s => s["customer"]!["id"]!.GetValue<int>() == customerId)
                    .Select(s => (JsonNode?)new JsonObject { ["subscription"] = s.DeepClone() })
                    .ToArray();
                return Json(HttpStatusCode.OK, new JsonArray(list).ToJsonString());
            }
        }

        if (request.Method == HttpMethod.Post && path == "/subscriptions.json")
        {
            if (CreateDelay > TimeSpan.Zero)
            {
                await Task.Delay(CreateDelay, cancellationToken);
            }

            var sub = JsonNode.Parse(body!)!["subscription"]!;
            CreateFault fault;
            lock (_gate)
            {
                SubscriptionCreates++;
                CollectionMethodsSent.Add(sub["payment_collection_method"]?.GetValue<string>());
                fault = CreateFaults.Count > 0 ? CreateFaults.Dequeue() : CreateFault.None;
            }

            switch (fault)
            {
                case CreateFault.DropBeforeCommit:
                    throw new HttpRequestException("connection reset (before commit)");
                case CreateFault.Reject422:
                    return Json(HttpStatusCode.UnprocessableEntity, "{\"errors\":[\"Product is not available for signup.\"]}");
            }

            JsonObject created;
            lock (_gate)
            {
                var id = _nextId++;
                var plan = Plans.Single(p => p.Handle == sub["product_handle"]!.GetValue<string>());
                var customerId = sub["customer_id"]!.GetValue<int>();
                created = new JsonObject
                {
                    ["id"] = id,
                    ["state"] = "active",
                    ["reference"] = sub["reference"]!.GetValue<string>(),
                    ["product_price_in_cents"] = plan.Cents,
                    ["currency"] = "USD",
                    ["created_at"] = "2026-12-12T10:00:00-05:00",
                    ["current_period_ends_at"] = "2027-01-12T10:00:00-05:00",
                    ["next_assessment_at"] = "2027-01-12T10:00:00-05:00",
                    ["customer"] = new JsonObject { ["id"] = customerId },
                    ["product"] = new JsonObject { ["handle"] = plan.Handle, ["name"] = plan.Name },
                };
                _subscriptions[id] = created;
            }

            if (fault == CreateFault.DropAfterCommit)
            {
                throw new HttpRequestException("connection reset (after commit)");
            }
            return Json(HttpStatusCode.Created, new JsonObject { ["subscription"] = created.DeepClone() }.ToJsonString());
        }

        if (request.Method == HttpMethod.Get && path == "/subscriptions/lookup.json")
        {
            if (FailSubscriptionLookups)
            {
                return Json(HttpStatusCode.BadRequest, "{\"errors\":[\"lookup unavailable\"]}");
            }
            lock (_gate)
            {
                var match = _subscriptions.Values.FirstOrDefault(s => s["reference"]?.GetValue<string>() == query["reference"]);
                return match is null
                    ? new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("") }
                    : Json(HttpStatusCode.OK, new JsonObject { ["subscription"] = match.DeepClone() }.ToJsonString());
            }
        }

        if (request.Method == HttpMethod.Get && path.StartsWith("/subscriptions/") && path.EndsWith(".json"))
        {
            var id = int.Parse(path["/subscriptions/".Length..^".json".Length]);
            lock (_gate)
            {
                return _subscriptions.TryGetValue(id, out var s)
                    ? Json(HttpStatusCode.OK, new JsonObject { ["subscription"] = s.DeepClone() }.ToJsonString())
                    : Json(HttpStatusCode.NotFound, "{}");
            }
        }

        return Json(HttpStatusCode.NotFound, "{\"errors\":[\"unexpected route in FakeMaxio\"]}");
    }

    private static string CustomerJson(int id, string reference) =>
        JsonSerializer.Serialize(new { customer = new { id, reference, email = reference } });

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}
