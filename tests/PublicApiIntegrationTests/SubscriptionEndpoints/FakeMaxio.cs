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

/// <summary>
/// An in-process stand-in for the Maxio API, plugged in under the SDK's own HttpClient.
/// It keeps customers and subscriptions unique by reference, like the provider, and counts every write.
/// </summary>
public sealed class FakeMaxio : HttpMessageHandler
{
    private readonly object _lock = new();
    private readonly Dictionary<string, JsonObject> _customersByReference = new(StringComparer.Ordinal);
    private readonly Dictionary<string, JsonObject> _subscriptionsByReference = new(StringComparer.Ordinal);
    private int _nextId = 1000;

    public const string FamilyHandle = "test-family";

    public List<(string Handle, long PriceInCents, bool RequireCreditCard)> Products { get; } = new()
    {
        ("pro", 29900, false),
        ("basic", 2900, false),
        ("card-only", 5000, true),
    };

    public bool? RelationshipInvoicing { get; set; } = true;

    public int CustomerPosts;
    public int SubscriptionPosts;
    public readonly List<string> SubscriptionBodies = new();

    /// <summary>Delay applied to subscription creates, to widen race windows.</summary>
    public TimeSpan CreateDelay { get; set; } = TimeSpan.Zero;

    /// <summary>When set, the next subscription create is recorded and then the connection "drops".</summary>
    public bool DropNextSubscriptionResponse { get; set; }

    /// <summary>When set, every request is answered with this status (e.g. 401 for bad credentials).</summary>
    public HttpStatusCode? ForceStatus { get; set; }

    /// <summary>When set, subscription creates are refused with this 422 message.</summary>
    public string? RejectSubscriptionWith { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (ForceStatus is { } forced)
        {
            return Json(forced, """{"errors":["forced"]}""");
        }

        var path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath);
        var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query);
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);

        if (request.Method == HttpMethod.Get && path == "/site.json")
        {
            var rel = RelationshipInvoicing is null ? "null" : RelationshipInvoicing.Value ? "true" : "false";
            return Json(HttpStatusCode.OK,
                "{\"site\":{\"id\":1,\"subdomain\":\"test-site\",\"test\":true,\"relationship_invoicing_enabled\":" + rel + "}}");
        }

        if (request.Method == HttpMethod.Get && path == $"/product_families/handle:{FamilyHandle}/products.json")
        {
            var page = int.Parse(query["page"] ?? "1");
            var items = page == 1
                ? Products.Select((p, i) => new JsonObject
                {
                    ["product"] = new JsonObject
                    {
                        ["id"] = i + 1,
                        ["handle"] = p.Handle,
                        ["name"] = p.Handle.ToUpperInvariant(),
                        ["price_in_cents"] = p.PriceInCents,
                        ["interval"] = 1,
                        ["interval_unit"] = "month",
                        ["require_credit_card"] = p.RequireCreditCard,
                        ["product_family"] = new JsonObject { ["handle"] = FamilyHandle },
                    },
                }).ToArray<JsonNode?>()
                : Array.Empty<JsonNode?>();
            return Json(HttpStatusCode.OK, new JsonArray(items).ToJsonString());
        }

        if (path.StartsWith("/product_families/", StringComparison.Ordinal))
        {
            return Json(HttpStatusCode.NotFound, "\"Not Found\"");
        }

        if (request.Method == HttpMethod.Get && path == "/customers/lookup.json")
        {
            lock (_lock)
            {
                return _customersByReference.TryGetValue(query["reference"]!, out var c)
                    ? Json(HttpStatusCode.OK, new JsonObject { ["customer"] = c.DeepClone() }.ToJsonString())
                    : Json(HttpStatusCode.NotFound, "");
            }
        }

        if (request.Method == HttpMethod.Post && path == "/customers.json")
        {
            var customer = JsonNode.Parse(body!)!["customer"]!.AsObject();
            var reference = customer["reference"]!.GetValue<string>();
            lock (_lock)
            {
                CustomerPosts++;
                if (_customersByReference.ContainsKey(reference))
                {
                    return Json((HttpStatusCode)422, """{"errors":["Reference: must be unique - that value has been taken."]}""");
                }

                var created = new JsonObject
                {
                    ["id"] = ++_nextId,
                    ["reference"] = reference,
                    ["email"] = customer["email"]!.GetValue<string>(),
                    ["first_name"] = customer["first_name"]!.GetValue<string>(),
                    ["last_name"] = customer["last_name"]!.GetValue<string>(),
                };
                _customersByReference[reference] = created;
                return Json(HttpStatusCode.Created, new JsonObject { ["customer"] = created.DeepClone() }.ToJsonString());
            }
        }

        if (request.Method == HttpMethod.Get && path == "/subscriptions/lookup.json")
        {
            lock (_lock)
            {
                return _subscriptionsByReference.TryGetValue(query["reference"]!, out var s)
                    ? Json(HttpStatusCode.OK, new JsonObject { ["subscription"] = s.DeepClone() }.ToJsonString())
                    : Json(HttpStatusCode.NotFound, "");
            }
        }

        if (request.Method == HttpMethod.Post && path == "/subscriptions.json")
        {
            if (CreateDelay > TimeSpan.Zero)
            {
                await Task.Delay(CreateDelay, ct);
            }

            var sub = JsonNode.Parse(body!)!["subscription"]!.AsObject();
            JsonObject created;
            bool drop;
            lock (_lock)
            {
                SubscriptionPosts++;
                SubscriptionBodies.Add(body!);
                if (RejectSubscriptionWith is { } reason)
                {
                    return Json((HttpStatusCode)422, new JsonObject { ["errors"] = new JsonArray(reason) }.ToJsonString());
                }

                var reference = sub["reference"]!.GetValue<string>();
                var handle = sub["product_handle"]!.GetValue<string>();
                var product = Products.Single(p => p.Handle == handle);
                created = new JsonObject
                {
                    ["id"] = ++_nextId,
                    ["reference"] = reference,
                    ["state"] = "active",
                    ["product_price_in_cents"] = product.PriceInCents,
                    ["currency"] = "USD",
                    ["current_period_ends_at"] = "2027-01-12T07:37:53-05:00",
                    ["next_assessment_at"] = "2027-01-12T07:37:53-05:00",
                    ["created_at"] = DateTimeOffset.UtcNow.ToString("O"),
                    ["product"] = new JsonObject
                    {
                        ["handle"] = handle,
                        ["name"] = handle.ToUpperInvariant(),
                        ["price_in_cents"] = product.PriceInCents,
                        ["interval"] = 1,
                        ["interval_unit"] = "month",
                        ["product_family"] = new JsonObject { ["handle"] = FamilyHandle },
                    },
                };
                _subscriptionsByReference[reference] = created;
                drop = DropNextSubscriptionResponse;
                DropNextSubscriptionResponse = false;
            }

            if (drop)
            {
                // The provider acted, then the connection died before the answer arrived.
                throw new HttpRequestException("connection reset by peer");
            }

            return Json(HttpStatusCode.Created, new JsonObject { ["subscription"] = created.DeepClone() }.ToJsonString());
        }

        if (request.Method == HttpMethod.Get && path.StartsWith("/customers/", StringComparison.Ordinal)
            && path.EndsWith("/subscriptions.json", StringComparison.Ordinal))
        {
            var id = int.Parse(path.Split('/')[2]);
            lock (_lock)
            {
                var rows = _subscriptionsByReference.Values
                    .Where(s => _customersByReference.Values.Any(c => c["id"]!.GetValue<int>() == id
                        && s["reference"]!.GetValue<string>().StartsWith(c["reference"]!.GetValue<string>() + ":", StringComparison.Ordinal)))
                    .Select(s => (JsonNode?)new JsonObject { ["subscription"] = s.DeepClone() })
                    .ToArray();
                return Json(HttpStatusCode.OK, new JsonArray(rows).ToJsonString());
            }
        }

        return Json(HttpStatusCode.NotFound, "\"unexpected route\"");
    }

    public int SubscriptionCount
    {
        get { lock (_lock) { return _subscriptionsByReference.Count; } }
    }

    public int CustomerCount
    {
        get { lock (_lock) { return _customersByReference.Count; } }
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json) => new(status)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json"),
    };
}
