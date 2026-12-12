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

/// <summary>How the next POST /subscriptions.json misbehaves.</summary>
public enum SubscriptionCreateFault
{
    None,

    /// <summary>The subscription is created at "Maxio", then the connection drops before the response arrives.</summary>
    DropAfterCommit,

    /// <summary>The connection drops before "Maxio" receives the request; nothing is created.</summary>
    DropBeforeCommit,

    /// <summary>"Maxio" refuses with 422 and an errors list.</summary>
    Reject422,
}

/// <summary>
/// An in-memory stand-in for the slice of the Maxio Advanced Billing API this app uses, plugged in as the primary
/// handler of the SDK's named HttpClient. Records what was sent so tests can count provider writes.
/// </summary>
public class FakeMaxioServer
{
    private readonly object _lock = new();
    private readonly Dictionary<string, JsonObject> _customersByReference = new();
    private readonly List<JsonObject> _subscriptions = new();
    private int _nextCustomerId = 1000;
    private int _nextSubscriptionId = 5000;

    public bool RelationshipInvoicing { get; set; } = true;

    /// <summary>When true, every catalog page is a full page of 200 products (a catalog too large to read).</summary>
    public bool EndlessCatalog { get; set; }
    public TimeSpan SubscriptionCreateDelay { get; set; } = TimeSpan.Zero;
    public SubscriptionCreateFault NextSubscriptionCreateFault { get; set; }

    /// <summary>When true, the next POST /customers.json creates the customer, then the connection drops.</summary>
    public bool DropNextCustomerCreateAfterCommit { get; set; }

    /// <summary>Number of upcoming GET /subscriptions/lookup.json calls answered with 400 (a non-retried failure).</summary>
    public int FailSubscriptionLookups { get; set; }

    public List<string> CustomerCreates { get; } = new();
    public List<JsonObject> SubscriptionCreates { get; } = new();

    public HttpMessageHandler CreateHandler() => new Handler(this);

    public int SubscriptionCreatesFor(string customerReference)
    {
        lock (_lock)
        {
            var id = _customersByReference.TryGetValue(customerReference, out var c) ? (int)c["id"]! : -1;
            return SubscriptionCreates.Count(s => (int?)s["customer_id"] == id);
        }
    }

    public int CustomerCreatesFor(string customerReference)
    {
        lock (_lock)
        {
            return CustomerCreates.Count(r => r == customerReference);
        }
    }

    /// <summary>Seeds a customer and live subscription as if created before this process started.</summary>
    public int SeedExistingSubscription(string customerReference, string planHandle)
    {
        lock (_lock)
        {
            var customer = NewCustomer(customerReference, customerReference + "@example.com");
            return (int)NewSubscription((int)customer["id"]!, planHandle, null)["id"]!;
        }
    }

    private static readonly JsonArray Products = new()
    {
        Product(1, "basic-plan", "Basic Plan", 2900, requireCard: false, archived: false),
        Product(2, "eshop-pro", "Pro Plan", 29900, requireCard: false, archived: false),
        Product(3, "gold-card-plan", "Gold (card required)", 99900, requireCard: true, archived: false),
        Product(4, "old-plan", "Retired plan", 100, requireCard: false, archived: true),
    };

    private static JsonObject Product(int id, string handle, string name, long cents, bool requireCard, bool archived) => new()
    {
        ["id"] = id,
        ["handle"] = handle,
        ["name"] = name,
        ["price_in_cents"] = cents,
        ["interval"] = 1,
        ["interval_unit"] = "month",
        ["require_credit_card"] = requireCard,
        ["archived_at"] = archived ? "2024-01-01T00:00:00Z" : null,
    };

    private JsonObject NewCustomer(string reference, string email)
    {
        var customer = new JsonObject { ["id"] = ++_nextCustomerId, ["reference"] = reference, ["email"] = email };
        _customersByReference[reference] = customer;
        return customer;
    }

    private JsonObject NewSubscription(int customerId, string planHandle, string? reference)
    {
        var product = Products.OfType<JsonObject>().First(p => (string)p["handle"]! == planHandle);
        var subscription = new JsonObject
        {
            ["id"] = ++_nextSubscriptionId,
            ["state"] = "active",
            ["reference"] = reference,
            ["product_price_in_cents"] = (long)product["price_in_cents"]!,
            ["currency"] = "USD",
            ["activated_at"] = "2026-12-12T10:00:00Z",
            ["current_period_ends_at"] = "2027-01-12T10:00:00Z",
            ["next_assessment_at"] = "2027-01-12T10:00:00Z",
            ["customer"] = new JsonObject { ["id"] = customerId },
            ["product"] = new JsonObject { ["id"] = (int)product["id"]!, ["handle"] = planHandle, ["name"] = (string)product["name"]! },
        };
        _subscriptions.Add(subscription);
        return subscription;
    }

    private sealed class Handler : HttpMessageHandler
    {
        private readonly FakeMaxioServer _server;

        public Handler(FakeMaxioServer server) => _server = server;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Headers.Authorization?.Scheme != "Basic")
            {
                return Json(HttpStatusCode.Unauthorized, new JsonObject());
            }

            var path = request.RequestUri!.AbsolutePath;
            var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query);
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            var s = _server;

            if (request.Method == HttpMethod.Get && path == "/site.json")
            {
                return Json(HttpStatusCode.OK, new JsonObject
                {
                    ["site"] = new JsonObject { ["subdomain"] = "fake", ["test"] = true, ["relationship_invoicing_enabled"] = s.RelationshipInvoicing },
                });
            }

            if (request.Method == HttpMethod.Get && path.StartsWith("/product_families/") && path.EndsWith("/products.json"))
            {
                var page = int.Parse(query["page"] ?? "1");
                if (s.EndlessCatalog)
                {
                    var full = Enumerable.Range(1, 200).Select(i => (JsonNode)new JsonObject
                    {
                        ["product"] = Product(page * 1000 + i, $"plan-{page}-{i}", $"Plan {page}-{i}", 100, requireCard: false, archived: false),
                    }).ToArray();
                    return Json(HttpStatusCode.OK, new JsonArray(full));
                }

                var items = page == 1 ? Products.Select(p => (JsonNode)new JsonObject { ["product"] = p!.DeepClone() }).ToArray() : Array.Empty<JsonNode>();
                return Json(HttpStatusCode.OK, new JsonArray(items));
            }

            if (request.Method == HttpMethod.Get && path == "/customers/lookup.json")
            {
                lock (s._lock)
                {
                    return s._customersByReference.TryGetValue(query["reference"] ?? string.Empty, out var c)
                        ? Json(HttpStatusCode.OK, new JsonObject { ["customer"] = c.DeepClone() })
                        : Json(HttpStatusCode.NotFound, new JsonObject { ["errors"] = new JsonArray("Not Found") });
                }
            }

            if (request.Method == HttpMethod.Post && path == "/customers.json")
            {
                var customer = JsonNode.Parse(body!)!["customer"]!;
                var reference = (string)customer["reference"]!;
                lock (s._lock)
                {
                    s.CustomerCreates.Add(reference);
                    if (s._customersByReference.ContainsKey(reference))
                    {
                        return Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray("Reference must be unique") });
                    }

                    var created = s.NewCustomer(reference, (string)customer["email"]!);
                    if (s.DropNextCustomerCreateAfterCommit)
                    {
                        s.DropNextCustomerCreateAfterCommit = false;
                        throw new HttpRequestException("connection reset (after commit)");
                    }

                    return Json(HttpStatusCode.Created, new JsonObject { ["customer"] = created.DeepClone() });
                }
            }

            if (request.Method == HttpMethod.Get && path.StartsWith("/customers/") && path.EndsWith("/subscriptions.json"))
            {
                var customerId = int.Parse(path.Split('/')[2]);
                lock (s._lock)
                {
                    var list = s._subscriptions.Where(x => (int)x["customer"]!["id"]! == customerId)
                        .Select(x => (JsonNode)new JsonObject { ["subscription"] = x.DeepClone() }).ToArray();
                    return Json(HttpStatusCode.OK, new JsonArray(list));
                }
            }

            if (request.Method == HttpMethod.Get && path == "/subscriptions/lookup.json")
            {
                lock (s._lock)
                {
                    if (s.FailSubscriptionLookups > 0)
                    {
                        s.FailSubscriptionLookups--;
                        return Json(HttpStatusCode.BadRequest, new JsonObject { ["errors"] = new JsonArray("lookup unavailable") });
                    }

                    var found = s._subscriptions.FirstOrDefault(x => (string?)x["reference"] == query["reference"]);
                    return found is null
                        ? new HttpResponseMessage(HttpStatusCode.NotFound)
                        : Json(HttpStatusCode.OK, new JsonObject { ["subscription"] = found.DeepClone() });
                }
            }

            if (request.Method == HttpMethod.Post && path == "/subscriptions.json")
            {
                if (s.SubscriptionCreateDelay > TimeSpan.Zero)
                {
                    await Task.Delay(s.SubscriptionCreateDelay, cancellationToken);
                }

                var sub = (JsonObject)JsonNode.Parse(body!)!["subscription"]!;
                SubscriptionCreateFault fault;
                lock (s._lock)
                {
                    fault = s.NextSubscriptionCreateFault;
                    s.NextSubscriptionCreateFault = SubscriptionCreateFault.None;
                    if (fault == SubscriptionCreateFault.DropBeforeCommit)
                    {
                        throw new HttpRequestException("connection reset (before commit)");
                    }

                    s.SubscriptionCreates.Add((JsonObject)sub.DeepClone());
                    if (fault == SubscriptionCreateFault.Reject422)
                    {
                        return Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray("No payment method was on file") });
                    }

                    var created = s.NewSubscription((int)sub["customer_id"]!, (string)sub["product_handle"]!, (string?)sub["reference"]);
                    if (fault == SubscriptionCreateFault.DropAfterCommit)
                    {
                        throw new HttpRequestException("connection reset (after commit)");
                    }

                    return Json(HttpStatusCode.Created, new JsonObject { ["subscription"] = created.DeepClone() });
                }
            }

            return Json(HttpStatusCode.NotFound, new JsonObject { ["errors"] = new JsonArray($"fake has no route for {request.Method} {path}") });
        }

        private static HttpResponseMessage Json(HttpStatusCode status, JsonNode body) => new(status)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
    }
}
