using System;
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
/// A small stateful stand-in for the Maxio Advanced Billing API, plugged in under the SDK's own named
/// HttpClient. It models only what the subscription endpoints use, with Maxio's wire shapes, and counts writes
/// so tests can assert "the provider acted once".
/// </summary>
public sealed class FakeMaxio : HttpMessageHandler
{
    public const string FamilyHandle = "test-family"; // matches appsettings.test.json

    private readonly object _lock = new();
    private readonly Dictionary<string, (int Id, string Email)> _customers = new();
    private readonly Dictionary<int, Sub> _subscriptions = new();
    private int _nextCustomerId = 1000;
    private int _nextSubscriptionId = 5000;

    public List<(string Handle, string Name, long PriceInCents, bool Archived)> Products { get; } = new()
    {
        ("pro-plan", "Pro Plan", 29900, false),
        ("basic-plan", "Basic Plan", 2900, false),
        ("legacy-plan", "Legacy Plan", 100, true),
    };

    public int CustomerCreates;
    public int SubscriptionCreates;
    public int ProductChanges;
    public int Cancels;
    public string? LastPaymentCollectionMethod;

    /// <summary>When set, the next subscription POST is carried out and then the connection "drops".</summary>
    public bool DropNextCreateSubscriptionAfterActing { get; set; }

    /// <summary>When set, the next DELETE cancels and then the connection "drops".</summary>
    public bool DropNextCancelAfterActing { get; set; }

    /// <summary>Delay applied to subscription creation, to widen race windows.</summary>
    public TimeSpan CreateSubscriptionDelay { get; set; } = TimeSpan.Zero;

    /// <summary>When set, product listing answers with this status.</summary>
    public HttpStatusCode? ProductsStatus { get; set; }

    /// <summary>When set, subscription creation is refused with this 422 message.</summary>
    public string? RejectCreateSubscriptionWith { get; set; }

    public int SubscriptionCount { get { lock (_lock) return _subscriptions.Count; } }
    public int CustomerCount { get { lock (_lock) return _customers.Count; } }

    public (int Id, string Email)? Customer(string reference)
    {
        lock (_lock) return _customers.TryGetValue(reference, out var c) ? c : null;
    }

    public int SeedSubscription(string reference, string handle, string state = "active")
    {
        lock (_lock)
        {
            if (!_customers.TryGetValue(reference, out var c))
            {
                c = (_nextCustomerId++, reference);
                _customers[reference] = c;
            }

            var id = _nextSubscriptionId++;
            _subscriptions[id] = new Sub { Id = id, CustomerId = c.Id, Reference = reference, Handle = handle, State = state };
            return id;
        }
    }

    public Sub? Subscription(int id)
    {
        lock (_lock) return _subscriptions.TryGetValue(id, out var s) ? s : null;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath);
        var query = request.RequestUri.Query;
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
        var method = request.Method.Method;

        if (method == "GET" && Regex.IsMatch(path, $"/product_families/handle:{FamilyHandle}/products\\.json$"))
        {
            if (ProductsStatus is { } status)
            {
                return Json(status, """{"errors":["internal error"]}""");
            }

            var page = int.Parse(Regex.Match(query, "page=(\\d+)").Groups[1].Value);
            var products = page == 1
                ? Products.Where(p => !p.Archived).Select((p, i) => new JsonObject { ["product"] = ProductJson(p.Handle, i + 1) })
                : Enumerable.Empty<JsonObject>();
            return Json(HttpStatusCode.OK, new JsonArray(products.ToArray<JsonNode>()).ToJsonString());
        }

        if (method == "GET" && path.EndsWith("/site.json"))
        {
            return Json(HttpStatusCode.OK, """{"site":{"id":1,"subdomain":"test","relationship_invoicing_enabled":true}}""");
        }

        if (method == "GET" && path.EndsWith("/customers/lookup.json"))
        {
            var reference = Uri.UnescapeDataString(Regex.Match(query, "reference=([^&]*)").Groups[1].Value);
            lock (_lock)
            {
                return _customers.TryGetValue(reference, out var c)
                    ? Json(HttpStatusCode.OK, CustomerJson(c.Id, reference, c.Email))
                    : Json(HttpStatusCode.NotFound, "");
            }
        }

        if (method == "POST" && path.EndsWith("/customers.json"))
        {
            var customer = JsonNode.Parse(body!)!["customer"]!;
            var reference = (string)customer["reference"]!;
            lock (_lock)
            {
                if (_customers.ContainsKey(reference))
                {
                    return Json((HttpStatusCode)422, """{"errors":["Reference must be unique."]}""");
                }

                Interlocked.Increment(ref CustomerCreates);
                var c = (_nextCustomerId++, (string)customer["email"]!);
                _customers[reference] = c;
                return Json(HttpStatusCode.Created, CustomerJson(c.Item1, reference, c.Item2));
            }
        }

        var customerSubs = Regex.Match(path, "/customers/(\\d+)/subscriptions\\.json$");
        if (method == "GET" && customerSubs.Success)
        {
            var customerId = int.Parse(customerSubs.Groups[1].Value);
            lock (_lock)
            {
                var items = _subscriptions.Values.Where(s => s.CustomerId == customerId)
                    .Select(s => new JsonObject { ["subscription"] = SubscriptionJson(s) });
                return Json(HttpStatusCode.OK, new JsonArray(items.ToArray<JsonNode>()).ToJsonString());
            }
        }

        if (method == "POST" && path.EndsWith("/subscriptions.json"))
        {
            if (CreateSubscriptionDelay > TimeSpan.Zero)
            {
                await Task.Delay(CreateSubscriptionDelay, ct);
            }

            var sub = JsonNode.Parse(body!)!["subscription"]!;
            LastPaymentCollectionMethod = (string?)sub["payment_collection_method"];
            if (RejectCreateSubscriptionWith is { } rejection)
            {
                return Json((HttpStatusCode)422, JsonSerializer.Serialize(new { errors = new[] { rejection } }));
            }

            Sub created;
            lock (_lock)
            {
                var customerId = (int)sub["customer_id"]!;
                var reference = _customers.First(kv => kv.Value.Id == customerId).Key;
                Interlocked.Increment(ref SubscriptionCreates);
                created = new Sub { Id = _nextSubscriptionId++, CustomerId = customerId, Reference = reference, Handle = (string)sub["product_handle"]!, State = "active" };
                _subscriptions[created.Id] = created;
            }

            if (DropNextCreateSubscriptionAfterActing)
            {
                DropNextCreateSubscriptionAfterActing = false;
                throw new HttpRequestException("connection reset (simulated, after the provider acted)");
            }

            return Json(HttpStatusCode.Created, new JsonObject { ["subscription"] = SubscriptionJson(created) }.ToJsonString());
        }

        var one = Regex.Match(path, "/subscriptions/(\\d+)\\.json$");
        if (one.Success)
        {
            var id = int.Parse(one.Groups[1].Value);
            lock (_lock)
            {
                if (!_subscriptions.TryGetValue(id, out var s))
                {
                    return Json(HttpStatusCode.NotFound, "");
                }

                switch (method)
                {
                    case "GET":
                        return Json(HttpStatusCode.OK, new JsonObject { ["subscription"] = SubscriptionJson(s) }.ToJsonString());
                    case "PUT":
                        Interlocked.Increment(ref ProductChanges);
                        s.Handle = (string)JsonNode.Parse(body!)!["subscription"]!["product_handle"]!;
                        return Json(HttpStatusCode.OK, new JsonObject { ["subscription"] = SubscriptionJson(s) }.ToJsonString());
                    case "DELETE":
                        if (s.State == "canceled")
                        {
                            return Json((HttpStatusCode)422, """{"errors":["The subscription is already canceled"]}""");
                        }

                        Interlocked.Increment(ref Cancels);
                        s.State = "canceled";
                        if (DropNextCancelAfterActing)
                        {
                            DropNextCancelAfterActing = false;
                            throw new HttpRequestException("connection reset (simulated, after the provider acted)");
                        }

                        return Json(HttpStatusCode.OK, new JsonObject { ["subscription"] = SubscriptionJson(s) }.ToJsonString());
                }
            }
        }

        return Json(HttpStatusCode.NotFound, $"{{\"errors\":[\"fake has no route for {method} {path}\"]}}");
    }

    private JsonObject ProductJson(string handle, int id)
    {
        var p = Products.First(x => x.Handle == handle);
        return new JsonObject
        {
            ["id"] = id,
            ["handle"] = p.Handle,
            ["name"] = p.Name,
            ["price_in_cents"] = p.PriceInCents,
            ["interval"] = 1,
            ["interval_unit"] = "month",
            ["product_family"] = new JsonObject { ["handle"] = FamilyHandle },
        };
    }

    private JsonObject SubscriptionJson(Sub s) => new()
    {
        ["id"] = s.Id,
        ["state"] = s.State,
        ["product"] = ProductJson(s.Handle, 1),
        ["product_price_in_cents"] = Products.First(x => x.Handle == s.Handle).PriceInCents,
        ["currency"] = "USD",
        ["current_period_ends_at"] = "2027-01-30T11:48:03+05:00",
        ["created_at"] = "2026-12-30T11:48:03+05:00",
        ["customer"] = new JsonObject { ["id"] = s.CustomerId, ["reference"] = s.Reference },
    };

    private static string CustomerJson(int id, string reference, string email) =>
        new JsonObject
        {
            ["customer"] = new JsonObject { ["id"] = id, ["reference"] = reference, ["email"] = email, ["first_name"] = "x", ["last_name"] = "y" },
        }.ToJsonString();

    private static HttpResponseMessage Json(HttpStatusCode status, string json) => new(status)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json"),
    };

    public sealed class Sub
    {
        public int Id { get; init; }
        public int CustomerId { get; init; }
        public string Reference { get; init; } = "";
        public string Handle { get; set; } = "";
        public string State { get; set; } = "";
    }
}
