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
using System.Web;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// An in-memory stand-in for the Maxio Advanced Billing API, plugged in at the SDK's HttpClient seam.
/// It keeps customers and subscriptions, counts every request, and can inject faults.
/// </summary>
public sealed class FakeMaxio : HttpMessageHandler
{
    private readonly object _gate = new();
    private readonly Dictionary<int, JsonObject> _customers = new();
    private readonly Dictionary<int, JsonObject> _subscriptions = new();
    private readonly List<string> _requests = new();
    private int _nextId = 1000;

    public static readonly (string Handle, string Name, long Price)[] Products =
    {
        ("eshop-pro", "Pro Plan", 29900),
        ("basic-plan", "Basic Plan", 2900),
    };

    /// <summary>Called before a request is handled; return a response or throw to inject a fault.</summary>
    public Func<HttpRequestMessage, HttpResponseMessage?>? Before { get; set; }

    /// <summary>When it returns true for a request, the request is carried out and then the connection "drops".</summary>
    public Func<HttpRequestMessage, bool>? DropResponseAfterActing { get; set; }

    /// <summary>The last request bodies, keyed by "METHOD /path".</summary>
    public Dictionary<string, string> LastBodies { get; } = new();

    public int Count(string methodAndPathPattern)
    {
        lock (_gate)
        {
            return _requests.Count(r => Regex.IsMatch(r, "^" + methodAndPathPattern + "$"));
        }
    }

    public int SubscriptionCount(Func<JsonObject, bool>? predicate = null)
    {
        lock (_gate)
        {
            return _subscriptions.Values.Count(s => predicate?.Invoke(s) ?? true);
        }
    }

    public int CustomerCount()
    {
        lock (_gate)
        {
            return _customers.Count;
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        lock (_gate)
        {
            _requests.Add($"{request.Method} {path}");
            if (body is not null)
            {
                LastBodies[$"{request.Method} {path}"] = body;
            }
        }

        var injected = Before?.Invoke(request);
        if (injected is not null)
        {
            return injected;
        }

        HttpResponseMessage response;
        lock (_gate)
        {
            response = Handle(request.Method, path, HttpUtility.ParseQueryString(request.RequestUri.Query), body);
        }

        if (DropResponseAfterActing?.Invoke(request) == true)
        {
            throw new HttpRequestException("Simulated connection drop after the provider acted.");
        }
        response.RequestMessage = request;
        return response;
    }

    private HttpResponseMessage Handle(HttpMethod method, string path, System.Collections.Specialized.NameValueCollection query, string? body)
    {
        Match m;
        if (method == HttpMethod.Get && path == "/site.json")
        {
            return Json(HttpStatusCode.OK, new JsonObject { ["site"] = new JsonObject { ["id"] = 1, ["subdomain"] = "test-site", ["relationship_invoicing_enabled"] = true } });
        }
        if (method == HttpMethod.Get && Regex.IsMatch(path, "^/product_families/[^/]+/products.json$"))
        {
            var page = int.Parse(query["page"] ?? "1");
            var list = new JsonArray();
            if (page == 1)
            {
                var id = 1;
                foreach (var p in Products)
                {
                    list.Add(new JsonObject { ["product"] = ProductJson(p.Handle, id++) });
                }
            }
            return Json(HttpStatusCode.OK, list);
        }
        if (method == HttpMethod.Get && path == "/customers/lookup.json")
        {
            var reference = query["reference"];
            var customer = _customers.Values.FirstOrDefault(c => (string?)c["reference"] == reference);
            return customer is null
                ? Json(HttpStatusCode.NotFound, new JsonObject { ["errors"] = new JsonArray("Customer not found") })
                : Json(HttpStatusCode.OK, new JsonObject { ["customer"] = customer.DeepClone() });
        }
        if (method == HttpMethod.Post && path == "/customers.json")
        {
            var c = JsonNode.Parse(body!)!["customer"]!;
            var reference = (string?)c["reference"];
            if (_customers.Values.Any(x => (string?)x["reference"] == reference))
            {
                return Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray("Reference must be unique within your site.") });
            }
            var id = _nextId++;
            var customer = new JsonObject
            {
                ["id"] = id,
                ["first_name"] = (string?)c["first_name"],
                ["last_name"] = (string?)c["last_name"],
                ["email"] = (string?)c["email"],
                ["reference"] = reference,
            };
            _customers[id] = customer;
            return Json(HttpStatusCode.Created, new JsonObject { ["customer"] = customer.DeepClone() });
        }
        if (method == HttpMethod.Get && path == "/subscriptions.json")
        {
            var customerId = int.Parse(query["customer_id"]!);
            var page = int.Parse(query["page"] ?? "1");
            var list = new JsonArray();
            if (page == 1)
            {
                foreach (var s in _subscriptions.Values.Where(s => (int)s["customer"]!["id"]! == customerId))
                {
                    list.Add(new JsonObject { ["subscription"] = s.DeepClone() });
                }
            }
            return Json(HttpStatusCode.OK, list);
        }
        if (method == HttpMethod.Post && path == "/subscriptions.json")
        {
            var s = JsonNode.Parse(body!)!["subscription"]!;
            var customerId = (int)s["customer_id"]!;
            var handle = (string)s["product_handle"]!;
            var id = _nextId++;
            var subscription = new JsonObject
            {
                ["id"] = id,
                ["state"] = "active",
                ["product"] = ProductJson(handle, 1),
                ["product_price_in_cents"] = Products.Single(p => p.Handle == handle).Price,
                ["currency"] = "USD",
                ["customer"] = _customers[customerId].DeepClone(),
                ["created_at"] = "2026-12-30T10:00:00-05:00",
                ["current_period_ends_at"] = "2027-01-30T10:00:00-05:00",
                ["next_assessment_at"] = "2027-01-30T10:00:00-05:00",
                ["payment_collection_method"] = (string?)s["payment_collection_method"],
            };
            _subscriptions[id] = subscription;
            return Json(HttpStatusCode.Created, new JsonObject { ["subscription"] = subscription.DeepClone() });
        }
        if ((m = Regex.Match(path, "^/subscriptions/(\\d+).json$")).Success)
        {
            var id = int.Parse(m.Groups[1].Value);
            if (!_subscriptions.TryGetValue(id, out var subscription))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
            if (method == HttpMethod.Put)
            {
                var handle = (string)JsonNode.Parse(body!)!["subscription"]!["product_handle"]!;
                subscription["product"] = ProductJson(handle, 1);
            }
            else if (method == HttpMethod.Delete)
            {
                if ((string?)subscription["state"] == "canceled")
                {
                    return Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray("The subscription is already canceled") });
                }
                subscription["state"] = "canceled";
                subscription["canceled_at"] = "2026-12-30T11:00:00-05:00";
            }
            return Json(HttpStatusCode.OK, new JsonObject { ["subscription"] = subscription.DeepClone() });
        }
        return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent($"FakeMaxio: no route for {method} {path}") };
    }

    private static JsonObject ProductJson(string handle, int id)
    {
        var p = Products.Single(x => x.Handle == handle);
        return new JsonObject
        {
            ["id"] = id,
            ["handle"] = p.Handle,
            ["name"] = p.Name,
            ["price_in_cents"] = p.Price,
            ["interval"] = 1,
            ["interval_unit"] = "month",
            ["product_family"] = new JsonObject { ["handle"] = "test-family" },
        };
    }

    private static HttpResponseMessage Json(HttpStatusCode status, JsonNode node) => new(status)
    {
        Content = new StringContent(node.ToJsonString(), Encoding.UTF8, "application/json"),
    };

    protected override void Dispose(bool disposing)
    {
        // Shared by the test; nothing to release.
    }
}
