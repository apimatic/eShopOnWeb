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

/// <summary>A request the fake received, with its body captured while it was still readable.</summary>
public sealed record RecordedRequest(HttpMethod Method, string Path, string Query, string? Body);

public enum WriteFault
{
    None,

    /// <summary>The connection fails before Maxio acts: nothing is created.</summary>
    FailBeforeApplying,

    /// <summary>Maxio acts, then the connection drops: the record exists but the caller never sees the response.</summary>
    FailAfterApplying,
}

/// <summary>
/// An in-memory stand-in for the Maxio API routes this integration uses, plugged in as the primary
/// handler of the SDK's named HttpClient. Keeps customers and subscriptions so re-reads see writes.
/// </summary>
public sealed class FakeMaxio : HttpMessageHandler
{
    private readonly object _gate = new();
    private readonly ConcurrentQueue<RecordedRequest> _requests = new();
    private readonly Dictionary<string, JsonObject> _customersByReference = new();
    private readonly Dictionary<int, JsonObject> _subscriptionsById = new();
    private int _nextId = 1000;

    public List<JsonObject> Products { get; } = new()
    {
        Product(1, "basic-plan", "Basic Plan", 2900),
        Product(2, "eshop-pro", "Pro Plan", 29900),
        Product(3, "card-plan", "Card Plan", 1500, requireCreditCard: true),
        Product(4, "old-plan", "Old Plan", 500, archived: true),
    };

    public bool RelationshipInvoicing { get; set; } = true;
    public WriteFault CreateCustomerFault { get; set; }
    public WriteFault CreateSubscriptionFault { get; set; }

    /// <summary>When true every subscription read (lookup, list) answers 401, so a re-read cannot settle anything.</summary>
    public bool FailSubscriptionReads { get; set; }

    /// <summary>When true, <see cref="FailSubscriptionReads"/> switches on as soon as a CreateSubscription arrives.</summary>
    public bool FailSubscriptionReadsOnceCreateIsSent { get; set; }

    /// <summary>When set, CreateSubscription answers 422 with these errors.</summary>
    public string[]? RejectSubscriptionWith { get; set; }

    /// <summary>Delay before answering CreateSubscription — widens the race window for concurrency tests.</summary>
    public TimeSpan CreateSubscriptionDelay { get; set; }

    public IReadOnlyList<RecordedRequest> Requests => _requests.ToList();

    public int Count(HttpMethod method, string path) =>
        _requests.Count(r => r.Method == method && r.Path == path);

    public int SubscriptionCount { get { lock (_gate) { return _subscriptionsById.Count; } } }

    public int CustomerCount { get { lock (_gate) { return _customersByReference.Count; } } }

    public static JsonObject Product(int id, string handle, string name, long priceInCents, bool requireCreditCard = false, bool archived = false) => new()
    {
        ["id"] = id,
        ["handle"] = handle,
        ["name"] = name,
        ["price_in_cents"] = priceInCents,
        ["interval"] = 1,
        ["interval_unit"] = "month",
        ["require_credit_card"] = requireCreditCard,
        ["archived_at"] = archived ? "2026-01-01T00:00:00-05:00" : null,
    };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        var path = request.RequestUri!.AbsolutePath;
        var query = HttpUtility.ParseQueryString(request.RequestUri.Query);
        var recorded = new RecordedRequest(request.Method, path, request.RequestUri.Query, body);
        _requests.Enqueue(recorded);

        if (request.Method == HttpMethod.Get && path == "/site.json")
        {
            return Json(HttpStatusCode.OK, new JsonObject
            {
                ["site"] = new JsonObject { ["id"] = 1, ["subdomain"] = "test-site", ["relationship_invoicing_enabled"] = RelationshipInvoicing, ["test"] = true },
            });
        }

        if (request.Method == HttpMethod.Get && path.StartsWith("/product_families/") && path.EndsWith("/products.json"))
        {
            var page = int.Parse(query["page"] ?? "1");
            var perPage = int.Parse(query["per_page"] ?? "20");
            var items = Products.Skip((page - 1) * perPage).Take(perPage)
                .Select(p => (JsonNode)new JsonObject { ["product"] = p.DeepClone() }).ToArray();
            return Json(HttpStatusCode.OK, new JsonArray(items));
        }

        if (request.Method == HttpMethod.Get && path == "/customers/lookup.json")
        {
            lock (_gate)
            {
                return _customersByReference.TryGetValue(query["reference"] ?? string.Empty, out var customer)
                    ? Json(HttpStatusCode.OK, new JsonObject { ["customer"] = customer.DeepClone() })
                    : Json(HttpStatusCode.NotFound, new JsonObject { ["errors"] = new JsonArray("Not Found") });
            }
        }

        if (request.Method == HttpMethod.Post && path == "/customers.json")
        {
            if (CreateCustomerFault == WriteFault.FailBeforeApplying)
            {
                throw new HttpRequestException("connection reset (before applying)");
            }

            var input = JsonNode.Parse(body!)!["customer"]!.AsObject();
            JsonObject created;
            lock (_gate)
            {
                created = new JsonObject
                {
                    ["id"] = ++_nextId,
                    ["first_name"] = input["first_name"]?.GetValue<string>(),
                    ["last_name"] = input["last_name"]?.GetValue<string>(),
                    ["email"] = input["email"]?.GetValue<string>(),
                    ["reference"] = input["reference"]?.GetValue<string>(),
                };
                _customersByReference[created["reference"]!.GetValue<string>()] = created;
            }

            if (CreateCustomerFault == WriteFault.FailAfterApplying)
            {
                throw new HttpRequestException("connection reset (after applying)");
            }

            return Json(HttpStatusCode.Created, new JsonObject { ["customer"] = created.DeepClone() });
        }

        if (request.Method == HttpMethod.Get && path == "/subscriptions/lookup.json")
        {
            if (FailSubscriptionReads)
            {
                return Json(HttpStatusCode.Unauthorized, new JsonObject());
            }

            lock (_gate)
            {
                var match = _subscriptionsById.Values.FirstOrDefault(s => s["reference"]?.GetValue<string>() == query["reference"]);
                return match is null
                    ? new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent(string.Empty) }
                    : Json(HttpStatusCode.OK, new JsonObject { ["subscription"] = match.DeepClone() });
            }
        }

        if (request.Method == HttpMethod.Post && path == "/subscriptions.json")
        {
            if (FailSubscriptionReadsOnceCreateIsSent)
            {
                FailSubscriptionReads = true;
            }

            if (CreateSubscriptionDelay > TimeSpan.Zero)
            {
                await Task.Delay(CreateSubscriptionDelay, cancellationToken);
            }

            if (RejectSubscriptionWith is { } errors)
            {
                return Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray(errors.Select(e => (JsonNode)e!).ToArray()) });
            }

            if (CreateSubscriptionFault == WriteFault.FailBeforeApplying)
            {
                throw new HttpRequestException("connection reset (before applying)");
            }

            var input = JsonNode.Parse(body!)!["subscription"]!.AsObject();
            var handle = input["product_handle"]!.GetValue<string>();
            var product = Products.Single(p => p["handle"]!.GetValue<string>() == handle);
            JsonObject created;
            lock (_gate)
            {
                created = new JsonObject
                {
                    ["id"] = ++_nextId,
                    ["state"] = "active",
                    ["reference"] = input["reference"]?.GetValue<string>(),
                    ["product"] = product.DeepClone(),
                    ["product_price_in_cents"] = product["price_in_cents"]!.GetValue<long>(),
                    ["currency"] = "USD",
                    ["current_period_ends_at"] = "2027-01-12T11:47:05+05:00",
                    ["next_assessment_at"] = "2027-01-12T11:47:05+05:00",
                    ["activated_at"] = "2026-12-12T11:47:05+05:00",
                    ["created_at"] = "2026-12-12T11:47:05+05:00",
                    ["payment_collection_method"] = input["payment_collection_method"]?.GetValue<string>(),
                    ["customer"] = new JsonObject { ["id"] = input["customer_id"]!.GetValue<int>() },
                };
                _subscriptionsById[created["id"]!.GetValue<int>()] = created;
            }

            if (CreateSubscriptionFault == WriteFault.FailAfterApplying)
            {
                throw new HttpRequestException("connection reset (after applying)");
            }

            return Json(HttpStatusCode.Created, new JsonObject { ["subscription"] = created.DeepClone() });
        }

        if (request.Method == HttpMethod.Get && path.StartsWith("/subscriptions/") && path.EndsWith(".json"))
        {
            var id = int.Parse(path["/subscriptions/".Length..^".json".Length]);
            lock (_gate)
            {
                return _subscriptionsById.TryGetValue(id, out var s)
                    ? Json(HttpStatusCode.OK, new JsonObject { ["subscription"] = s.DeepClone() })
                    : new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent(string.Empty) };
            }
        }

        if (request.Method == HttpMethod.Get && path.StartsWith("/customers/") && path.EndsWith("/subscriptions.json"))
        {
            if (FailSubscriptionReads)
            {
                return Json(HttpStatusCode.Unauthorized, new JsonObject());
            }

            var customerId = int.Parse(path.Split('/')[2]);
            lock (_gate)
            {
                var items = _subscriptionsById.Values
                    .Where(s => s["customer"]!["id"]!.GetValue<int>() == customerId)
                    .Select(s => (JsonNode)new JsonObject { ["subscription"] = s.DeepClone() })
                    .ToArray();
                return Json(HttpStatusCode.OK, new JsonArray(items));
            }
        }

        return new HttpResponseMessage(HttpStatusCode.NotImplemented) { Content = new StringContent($"FakeMaxio has no route for {request.Method} {path}") };
    }

    private static HttpResponseMessage Json(HttpStatusCode status, JsonNode body) => new(status)
    {
        Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
    };
}
