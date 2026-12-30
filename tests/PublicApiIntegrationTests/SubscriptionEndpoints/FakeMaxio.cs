using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Web;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// A small stateful stand-in for the Maxio Advanced Billing endpoints the integration calls, plugged in
/// under the SDK's HttpClient. It answers with the wire shapes the SDK models declare, holds customer
/// references unique like Maxio does, and can drop a response after committing a write.
/// </summary>
public sealed class FakeMaxio : HttpMessageHandler
{
    public const string Host = "maxio.test";
    public const string BaseUrl = "https://" + Host;
    public const string FamilyHandle = "test-family";

    private readonly object _gate = new();
    private readonly List<(string Method, string Path)> _requests = new();
    private readonly Dictionary<int, JsonObject> _customers = new();
    private readonly Dictionary<int, JsonObject> _subscriptions = new();
    private readonly HashSet<string> _dropAfterCommit = new();
    private int _nextId = 1000;

    public bool RelationshipInvoicing { get; set; } = true;
    public TimeSpan CreateSubscriptionDelay { get; set; } = TimeSpan.Zero;

    public static readonly JsonObject[] Products =
    [
        Product(1, "eshop-pro", "Pro Plan", 29900),
        Product(2, "basic-plan", "Basic Plan", 2900),
        Product(3, "old-plan", "Retired Plan", 1000, archived: true),
    ];

    public void Reset()
    {
        lock (_gate)
        {
            _requests.Clear();
            _customers.Clear();
            _subscriptions.Clear();
            _dropAfterCommit.Clear();
            RelationshipInvoicing = true;
            CreateSubscriptionDelay = TimeSpan.Zero;
        }
    }

    /// <summary>The next <paramref name="method"/> <paramref name="path"/> write is committed, then its connection fails.</summary>
    public void DropResponseAfterCommit(string method, string path)
    {
        lock (_gate) _dropAfterCommit.Add($"{method} {path}");
    }

    public int Count(string method, string pathPrefix)
    {
        lock (_gate) return _requests.Count(r => r.Method == method && r.Path.StartsWith(pathPrefix, StringComparison.Ordinal));
    }

    public int CustomerCount { get { lock (_gate) return _customers.Count; } }
    public int SubscriptionCount { get { lock (_gate) return _subscriptions.Count; } }

    public JsonObject? SentSubscriptionBody { get; private set; }

    /// <summary>Adds a subscription owned by a customer the caller does not know about.</summary>
    public int SeedForeignSubscription()
    {
        lock (_gate)
        {
            var customer = NewCustomer("someone-else", "other@example.com");
            return NewSubscription(customer, Products[0]);
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.RequestUri!.Host != Host)
        {
            throw new InvalidOperationException($"Unexpected Maxio host {request.RequestUri.Host}: Maxio:BaseUrl was not honoured.");
        }
        if (request.Headers.Authorization?.Scheme != "Basic")
        {
            return Json(HttpStatusCode.Unauthorized, new JsonObject { ["errors"] = new JsonArray("unauthorized") });
        }

        var method = request.Method.Method;
        var path = Uri.UnescapeDataString(request.RequestUri.AbsolutePath);
        var query = HttpUtility.ParseQueryString(request.RequestUri.Query);
        var body = request.Content is null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken)) as JsonObject;

        if (method == "POST" && path == "/subscriptions.json" && CreateSubscriptionDelay > TimeSpan.Zero)
        {
            await Task.Delay(CreateSubscriptionDelay, cancellationToken);
        }

        lock (_gate)
        {
            _requests.Add((method, path));
            var response = Route(method, path, query, body);
            if (_dropAfterCommit.Remove($"{method} {path}"))
            {
                throw new HttpRequestException("Simulated connection reset after the provider committed the write.");
            }
            return response;
        }
    }

    private HttpResponseMessage Route(string method, string path, System.Collections.Specialized.NameValueCollection query, JsonObject? body)
    {
        var segments = path.Trim('/').Split('/');
        switch (method, segments.Length)
        {
            case ("GET", 1) when path == "/site.json":
                return Json(HttpStatusCode.OK, new JsonObject
                {
                    ["site"] = new JsonObject { ["id"] = 1, ["subdomain"] = "test", ["relationship_invoicing_enabled"] = RelationshipInvoicing },
                });

            case ("GET", 3) when segments[0] == "product_families" && segments[2] == "products.json":
                if (segments[1] != "handle:" + FamilyHandle)
                    return Json(HttpStatusCode.NotFound, JsonValue.Create("Product family not found")!);
                return Page(Products.Select(p => new JsonObject { ["product"] = p.DeepClone() }), query);

            case ("GET", 2) when path == "/customers/lookup.json":
                var found = _customers.Values.FirstOrDefault(c => (string?)c["reference"] == query["reference"]);
                return found is null
                    ? Json(HttpStatusCode.NotFound, new JsonObject { ["errors"] = new JsonArray("Not Found") })
                    : Json(HttpStatusCode.OK, new JsonObject { ["customer"] = found.DeepClone() });

            case ("POST", 1) when path == "/customers.json":
                var c = body!["customer"]!.AsObject();
                if (_customers.Values.Any(x => (string?)x["reference"] == (string?)c["reference"]))
                    return Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray("Reference must be unique within this site.") });
                var created = NewCustomer((string)c["reference"]!, (string)c["email"]!);
                return Json(HttpStatusCode.Created, new JsonObject { ["customer"] = created.DeepClone() });

            case ("GET", 1) when path == "/subscriptions.json":
                var customerId = int.Parse(query["customer_id"]!);
                return Page(_subscriptions.Values
                    .Where(s => (int)s["customer"]!["id"]! == customerId)
                    .Select(s => new JsonObject { ["subscription"] = s.DeepClone() }), query);

            case ("POST", 1) when path == "/subscriptions.json":
                var sub = body!["subscription"]!.AsObject();
                SentSubscriptionBody = (JsonObject)sub.DeepClone();
                var product = Products.FirstOrDefault(p => (string?)p["handle"] == (string?)sub["product_handle"]);
                var owner = _customers.GetValueOrDefault((int?)sub["customer_id"] ?? -1);
                if (product is null || owner is null)
                    return Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray("Product or customer not found.") });
                var expected = RelationshipInvoicing ? "remittance" : "invoice";
                if ((string?)sub["payment_collection_method"] != expected)
                    return Json(HttpStatusCode.UnprocessableEntity, new JsonObject
                    {
                        ["errors"] = new JsonArray($"No payment method was on file for the ${(long)product["price_in_cents"]! / 100m:0.00} balance"),
                    });
                var id = NewSubscription(owner, product);
                return Json(HttpStatusCode.Created, new JsonObject { ["subscription"] = _subscriptions[id].DeepClone() });

            case ("GET", 2) when segments[0] == "subscriptions" && TryId(segments[1], out var readId):
                return _subscriptions.TryGetValue(readId, out var read)
                    ? Json(HttpStatusCode.OK, new JsonObject { ["subscription"] = read.DeepClone() })
                    : Json(HttpStatusCode.NotFound, new JsonObject { ["errors"] = new JsonArray("Not Found") });

            case ("POST", 3) when segments[0] == "subscriptions" && segments[2] == "migrations.json":
                var target = _subscriptions.GetValueOrDefault(int.Parse(segments[1]));
                if (target is null) return Json(HttpStatusCode.NotFound, new JsonObject { ["errors"] = new JsonArray("Not Found") });
                var handle = (string?)body!["migration"]!["product_handle"];
                var newProduct = Products.FirstOrDefault(p => (string?)p["handle"] == handle);
                if ((string?)target["state"] != "active" || newProduct is null || (string?)target["product"]!["handle"] == handle)
                    return Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray("Migration refused.") });
                if (body["migration"]!["preserve_period"]?.GetValue<bool>() != true)
                    return Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray("Test expects preserve_period=true.") });
                target["product"] = newProduct.DeepClone();
                target["product_price_in_cents"] = (long)newProduct["price_in_cents"]!;
                return Json(HttpStatusCode.OK, new JsonObject { ["subscription"] = target.DeepClone() });

            case ("DELETE", 2) when segments[0] == "subscriptions" && TryId(segments[1], out var cancelId):
                if (!_subscriptions.TryGetValue(cancelId, out var toCancel))
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                if ((string?)toCancel["state"] == "canceled")
                    return Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray("The subscription is already canceled") });
                toCancel["state"] = "canceled";
                toCancel["canceled_at"] = "2026-12-30T12:00:00+00:00";
                toCancel["cancellation_message"] = (string?)body?["subscription"]?["cancellation_message"];
                return Json(HttpStatusCode.OK, new JsonObject { ["subscription"] = toCancel.DeepClone() });
        }

        return Json(HttpStatusCode.NotFound, new JsonObject { ["errors"] = new JsonArray($"No fake route for {method} {path}") });
    }

    private static bool TryId(string segment, out int id) =>
        int.TryParse(segment.EndsWith(".json", StringComparison.Ordinal) ? segment[..^5] : segment, out id);

    private JsonObject NewCustomer(string reference, string email)
    {
        var id = _nextId++;
        var customer = new JsonObject
        {
            ["id"] = id, ["reference"] = reference, ["email"] = email, ["first_name"] = "Test", ["last_name"] = "Customer",
        };
        _customers[id] = customer;
        return customer;
    }

    private int NewSubscription(JsonObject customer, JsonObject product)
    {
        var id = _nextId++;
        _subscriptions[id] = new JsonObject
        {
            ["id"] = id,
            ["state"] = "active",
            ["product"] = product.DeepClone(),
            ["customer"] = customer.DeepClone(),
            ["product_price_in_cents"] = (long)product["price_in_cents"]!,
            ["currency"] = "USD",
            ["current_period_started_at"] = "2026-12-30T00:00:00+00:00",
            ["current_period_ends_at"] = "2027-01-30T00:00:00+00:00",
            ["next_assessment_at"] = "2027-01-30T00:00:00+00:00",
            ["activated_at"] = "2026-12-30T00:00:00+00:00",
            ["created_at"] = "2026-12-30T00:00:00+00:00",
        };
        return id;
    }

    private static JsonObject Product(int id, string handle, string name, long priceInCents, bool archived = false) => new()
    {
        ["id"] = id,
        ["handle"] = handle,
        ["name"] = name,
        ["price_in_cents"] = priceInCents,
        ["interval"] = 1,
        ["interval_unit"] = "month",
        ["archived_at"] = archived ? "2026-01-01T00:00:00+00:00" : null,
    };

    private static HttpResponseMessage Page(IEnumerable<JsonObject> items, System.Collections.Specialized.NameValueCollection query)
    {
        var page = int.Parse(query["page"] ?? "1");
        var perPage = int.Parse(query["per_page"] ?? "20");
        var array = new JsonArray(items.Skip((page - 1) * perPage).Take(perPage).Select(i => (JsonNode)i).ToArray());
        return Json(HttpStatusCode.OK, array);
    }

    private static HttpResponseMessage Json(HttpStatusCode status, JsonNode body) => new(status)
    {
        Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
    };
}
