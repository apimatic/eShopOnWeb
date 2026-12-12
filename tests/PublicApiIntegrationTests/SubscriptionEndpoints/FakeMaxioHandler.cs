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
using Microsoft.AspNetCore.WebUtilities;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// In-memory stand-in for the Maxio API, plugged in under the SDK's HttpClient so the PublicApi
/// tests never reach the network. It keeps customers unique by reference (as the provider does)
/// and counts every write it receives.
/// Special plans: <c>fake-drop</c> creates the subscription and then drops the connection;
/// <c>fake-refused</c> answers 422; <c>fake-unauthorized</c> answers 401.
/// </summary>
public sealed class FakeMaxioHandler : HttpMessageHandler
{
    public const string ProductFamilyHandle = "test-family";

    private readonly object _gate = new();
    private readonly Dictionary<string, JsonObject> _customers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, JsonObject> _subscriptions = new(StringComparer.Ordinal);
    private readonly HashSet<string> _dropped = new(StringComparer.Ordinal);
    private int _nextId = 1000;

    public static FakeMaxioHandler Instance { get; } = new();

    public static readonly (string Handle, string Name, long PriceInCents)[] Plans =
    {
        ("fake-basic", "Fake Basic", 2900),
        ("fake-pro", "Fake Pro", 29900),
        ("fake-drop", "Fake Drop", 1000),
        ("fake-refused", "Fake Refused", 1000),
        ("fake-unauthorized", "Fake Unauthorized", 1000),
    };

    /// <summary>Delay before a write lands, to widen race windows.</summary>
    public TimeSpan WriteDelay { get; set; } = TimeSpan.FromMilliseconds(150);

    public int CustomerPosts(string reference) => Count(p => p.Path == "/customers.json" && p.Reference == reference);
    public int SubscriptionPosts(string reference) => Count(p => p.Path == "/subscriptions.json" && p.Reference == reference);
    public bool HasCustomer(string reference) { lock (_gate) return _customers.ContainsKey(reference); }
    public int SubscriptionCount(string reference) { lock (_gate) return _subscriptions.ContainsKey(reference) ? 1 : 0; }

    private readonly List<(string Path, string? Reference)> _posts = new();

    private int Count(Func<(string Path, string? Reference), bool> predicate) { lock (_gate) return _posts.Count(predicate); }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath);
        var query = QueryHelpers.ParseQuery(request.RequestUri.Query);
        var body = request.Content is null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken));

        if (request.Headers.Authorization?.Scheme != "Basic")
        {
            return Json(HttpStatusCode.Unauthorized, new JsonObject { ["errors"] = new JsonArray("unauthorized") });
        }

        if (request.Method == HttpMethod.Get && path == $"/product_families/handle:{ProductFamilyHandle}/products.json")
        {
            var page = int.Parse(query["page"].FirstOrDefault() ?? "1");
            var items = page == 1 ? Plans.Select(p => (JsonNode)new JsonObject { ["product"] = Product(p.Handle) }).ToArray() : Array.Empty<JsonNode>();
            return Json(HttpStatusCode.OK, new JsonArray(items));
        }

        if (request.Method == HttpMethod.Get && path.StartsWith("/product_families/", StringComparison.Ordinal))
        {
            return Json(HttpStatusCode.NotFound, JsonValue.Create("Not Found"));
        }

        if (request.Method == HttpMethod.Get && path == "/site.json")
        {
            return Json(HttpStatusCode.OK, new JsonObject
            {
                ["site"] = new JsonObject { ["id"] = 1, ["subdomain"] = "test-site", ["test"] = true, ["relationship_invoicing_enabled"] = true },
            });
        }

        if (request.Method == HttpMethod.Get && path == "/customers/lookup.json")
        {
            lock (_gate)
            {
                return _customers.TryGetValue(query["reference"].ToString(), out var c)
                    ? Json(HttpStatusCode.OK, new JsonObject { ["customer"] = c.DeepClone() })
                    : new HttpResponseMessage(HttpStatusCode.NotFound);
            }
        }

        if (request.Method == HttpMethod.Post && path == "/customers.json")
        {
            var customer = body!["customer"]!.AsObject();
            var reference = (string?)customer["reference"];
            lock (_gate) _posts.Add((path, reference));
            await Task.Delay(WriteDelay, cancellationToken);
            lock (_gate)
            {
                if (reference is not null && _customers.ContainsKey(reference))
                {
                    return Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray("Reference must be unique.") });
                }

                var created = new JsonObject
                {
                    ["id"] = _nextId++,
                    ["reference"] = reference,
                    ["email"] = (string?)customer["email"],
                    ["first_name"] = (string?)customer["first_name"],
                    ["last_name"] = (string?)customer["last_name"],
                };
                _customers[reference!] = created;
                return Json(HttpStatusCode.Created, new JsonObject { ["customer"] = created.DeepClone() });
            }
        }

        if (request.Method == HttpMethod.Get && path == "/subscriptions/lookup.json")
        {
            lock (_gate)
            {
                return _subscriptions.TryGetValue(query["reference"].ToString(), out var s)
                    ? Json(HttpStatusCode.OK, new JsonObject { ["subscription"] = s.DeepClone() })
                    : new HttpResponseMessage(HttpStatusCode.NotFound);
            }
        }

        if (request.Method == HttpMethod.Post && path == "/subscriptions.json")
        {
            var sub = body!["subscription"]!.AsObject();
            var reference = (string)sub["reference"]!;
            var handle = (string)sub["product_handle"]!;
            var customerReference = (string)sub["customer_reference"]!;
            lock (_gate) _posts.Add((path, reference));
            await Task.Delay(WriteDelay, cancellationToken);

            // Like the live sandbox: paid plans with no card on file need invoice-based collection.
            if (handle == "fake-refused" || (string?)sub["payment_collection_method"] != "remittance")
            {
                return Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray("No payment method was on file") });
            }

            if (handle == "fake-unauthorized")
            {
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }

            bool drop;
            lock (_gate)
            {
                if (!_customers.TryGetValue(customerReference, out var customer))
                {
                    return Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray("Customer not found") });
                }

                // No uniqueness on subscription references here: a second POST would create a duplicate,
                // which is exactly what the integration must never send.
                _subscriptions[reference] = new JsonObject
                {
                    ["id"] = _nextId++,
                    ["state"] = "active",
                    ["reference"] = reference,
                    ["product_price_in_cents"] = Plans.Single(p => p.Handle == handle).PriceInCents,
                    ["currency"] = "USD",
                    ["next_assessment_at"] = "2027-01-12T09:00:00-05:00",
                    ["current_period_ends_at"] = "2027-01-12T09:00:00-05:00",
                    ["created_at"] = "2026-12-12T09:00:00-05:00",
                    ["product"] = Product(handle),
                    ["customer"] = new JsonObject { ["id"] = (int)customer["id"]!, ["reference"] = customerReference },
                };

                drop = handle == "fake-drop" && _dropped.Add(reference);
            }

            if (drop)
            {
                throw new HttpRequestException("connection reset after the provider acted");
            }

            lock (_gate) return Json(HttpStatusCode.Created, new JsonObject { ["subscription"] = _subscriptions[reference].DeepClone() });
        }

        if (request.Method == HttpMethod.Get && path.StartsWith("/customers/", StringComparison.Ordinal) && path.EndsWith("/subscriptions.json", StringComparison.Ordinal))
        {
            var id = int.Parse(path.Split('/')[2]);
            lock (_gate)
            {
                var items = _subscriptions.Values
                    .Where(s => (int)s["customer"]!["id"]! == id)
                    .Select(s => (JsonNode)new JsonObject { ["subscription"] = s.DeepClone() })
                    .ToArray();
                return Json(HttpStatusCode.OK, new JsonArray(items));
            }
        }

        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    private static JsonObject Product(string handle)
    {
        var plan = Plans.Single(p => p.Handle == handle);
        return new JsonObject
        {
            ["id"] = Array.IndexOf(Plans, plan) + 1,
            ["handle"] = plan.Handle,
            ["name"] = plan.Name,
            ["price_in_cents"] = plan.PriceInCents,
            ["interval"] = 1,
            ["interval_unit"] = "month",
        };
    }

    private static HttpResponseMessage Json(HttpStatusCode status, JsonNode node) => new(status)
    {
        Content = new StringContent(node.ToJsonString(), Encoding.UTF8, "application/json"),
    };
}
