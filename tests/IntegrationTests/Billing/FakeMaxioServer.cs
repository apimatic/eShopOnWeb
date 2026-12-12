#nullable enable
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

namespace Microsoft.eShopWeb.Tests.Billing;

/// <summary>
/// An in-process stand-in for the Maxio API, plugged into the SDK's HttpClient seam. It keeps customers and
/// subscriptions in memory, counts every request, and lets a test inject faults on the write paths
/// (e.g. "the subscription is created but the connection drops before the response").
/// </summary>
/// <remarks>Shared by IntegrationTests and PublicApiIntegrationTests (linked source file).</remarks>
public sealed class FakeMaxioServer : HttpMessageHandler
{
    private readonly object _gate = new();
    private int _nextCustomerId = 5000;
    private int _nextSubscriptionId = 9000;

    public List<(string Handle, string Name, long PriceInCents, bool RequireCreditCard)> Products { get; } = new()
    {
        ("basic-plan", "Basic Plan", 2900, false),
        ("eshop-pro", "Pro Plan", 29900, false),
    };

    public ConcurrentDictionary<string, JsonObject> CustomersByReference { get; } = new();
    public ConcurrentDictionary<string, JsonObject> SubscriptionsByReference { get; } = new();
    public ConcurrentQueue<(HttpMethod Method, string PathAndQuery, string? Body)> Requests { get; } = new();

    /// <summary>Applied to the next POST /subscriptions.json calls, in order.</summary>
    public ConcurrentQueue<WriteFault> SubscriptionPostFaults { get; } = new();

    /// <summary>Applied to the next POST /customers.json calls, in order.</summary>
    public ConcurrentQueue<WriteFault> CustomerPostFaults { get; } = new();

    /// <summary>When set, every lookup (customer or subscription by reference) answers 500.</summary>
    public bool FailLookups { get; set; }

    /// <summary>Delay before answering POST /subscriptions.json (widens race windows).</summary>
    public TimeSpan SubscriptionPostDelay { get; set; } = TimeSpan.Zero;

    public int Count(HttpMethod method, string pathFragment) =>
        Requests.Count(r => r.Method == method && r.PathAndQuery.Contains(pathFragment, StringComparison.Ordinal));

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        var path = request.RequestUri!.AbsolutePath;
        var query = request.RequestUri.Query;
        Requests.Enqueue((request.Method, request.RequestUri.PathAndQuery, body));

        if (request.Method == HttpMethod.Get && path.EndsWith("/products.json", StringComparison.Ordinal))
        {
            return ListProducts(query);
        }

        if (request.Method == HttpMethod.Get && path.EndsWith("/customers/lookup.json", StringComparison.Ordinal))
        {
            if (FailLookups) return Status(HttpStatusCode.InternalServerError, "{}");
            var reference = QueryValue(query, "reference");
            return CustomersByReference.TryGetValue(reference, out var c)
                ? Json(HttpStatusCode.OK, new JsonObject { ["customer"] = c.DeepClone() })
                : Status(HttpStatusCode.NotFound, "");
        }

        if (request.Method == HttpMethod.Post && path.EndsWith("/customers.json", StringComparison.Ordinal))
        {
            return CreateCustomer(body!);
        }

        if (request.Method == HttpMethod.Get && path.EndsWith("/subscriptions/lookup.json", StringComparison.Ordinal))
        {
            if (FailLookups) return Status(HttpStatusCode.InternalServerError, "{}");
            var reference = QueryValue(query, "reference");
            return SubscriptionsByReference.TryGetValue(reference, out var s)
                ? Json(HttpStatusCode.OK, new JsonObject { ["subscription"] = s.DeepClone() })
                : Status(HttpStatusCode.NotFound, "");
        }

        if (request.Method == HttpMethod.Post && path.EndsWith("/subscriptions.json", StringComparison.Ordinal))
        {
            if (SubscriptionPostDelay > TimeSpan.Zero)
            {
                await Task.Delay(SubscriptionPostDelay, cancellationToken);
            }
            return CreateSubscription(body!);
        }

        if (request.Method == HttpMethod.Get && path.StartsWith("/customers/", StringComparison.Ordinal) && path.EndsWith("/subscriptions.json", StringComparison.Ordinal))
        {
            var id = int.Parse(path.Split('/')[2]);
            var list = new JsonArray(SubscriptionsByReference.Values
                .Where(s => s["customer"]?["id"]?.GetValue<int>() == id)
                .Select(s => (JsonNode)new JsonObject { ["subscription"] = s.DeepClone() })
                .ToArray());
            return Json(HttpStatusCode.OK, list);
        }

        return Status(HttpStatusCode.NotFound, "{\"errors\":[\"no such route in FakeMaxioServer\"]}");
    }

    private HttpResponseMessage ListProducts(string query)
    {
        var page = int.TryParse(QueryValue(query, "page"), out var p) ? p : 1;
        var perPage = int.TryParse(QueryValue(query, "per_page"), out var pp) ? pp : 20;
        var items = Products.Skip((page - 1) * perPage).Take(perPage).Select((prod, i) => (JsonNode)new JsonObject
        {
            ["product"] = new JsonObject
            {
                ["id"] = 100 + i,
                ["handle"] = prod.Handle,
                ["name"] = prod.Name,
                ["price_in_cents"] = prod.PriceInCents,
                ["interval"] = 1,
                ["interval_unit"] = "month",
                ["require_credit_card"] = prod.RequireCreditCard,
            },
        }).ToArray();
        return Json(HttpStatusCode.OK, new JsonArray(items));
    }

    private HttpResponseMessage CreateCustomer(string body)
    {
        var customer = JsonNode.Parse(body)!["customer"]!;
        var reference = customer["reference"]!.GetValue<string>();
        var fault = CustomerPostFaults.TryDequeue(out var f) ? f : WriteFault.None;
        if (fault == WriteFault.Reject)
        {
            return Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray("Email address: is invalid.") });
        }
        if (fault == WriteFault.ServerErrorBeforeWrite)
        {
            return Status(HttpStatusCode.InternalServerError, "{}");
        }

        JsonObject stored;
        lock (_gate)
        {
            stored = new JsonObject
            {
                ["id"] = ++_nextCustomerId,
                ["reference"] = reference,
                ["email"] = customer["email"]!.GetValue<string>(),
                ["first_name"] = customer["first_name"]!.GetValue<string>(),
                ["last_name"] = customer["last_name"]!.GetValue<string>(),
            };
            CustomersByReference[reference] = stored;
        }

        if (fault == WriteFault.DropConnectionAfterWrite)
        {
            throw new HttpRequestException("connection reset after the customer was created");
        }

        return Json(HttpStatusCode.Created, new JsonObject { ["customer"] = stored.DeepClone() });
    }

    private HttpResponseMessage CreateSubscription(string body)
    {
        var sub = JsonNode.Parse(body)!["subscription"]!;
        var fault = SubscriptionPostFaults.TryDequeue(out var f) ? f : WriteFault.None;
        if (fault == WriteFault.Reject)
        {
            return Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray("No payment method was on file for the $299.00 balance") });
        }
        if (fault == WriteFault.ServerErrorBeforeWrite)
        {
            return Status(HttpStatusCode.InternalServerError, "{}");
        }

        var handle = sub["product_handle"]!.GetValue<string>();
        var product = Products.Single(p => p.Handle == handle);
        var reference = sub["reference"]!.GetValue<string>();
        var customerId = sub["customer_id"]!.GetValue<int>();
        var now = new DateTimeOffset(2026, 12, 12, 6, 0, 0, TimeSpan.FromHours(5));

        JsonObject stored;
        lock (_gate)
        {
            stored = new JsonObject
            {
                ["id"] = ++_nextSubscriptionId,
                ["state"] = "active",
                ["reference"] = reference,
                ["product_price_in_cents"] = product.PriceInCents,
                ["currency"] = "USD",
                ["payment_collection_method"] = sub["payment_collection_method"]?.GetValue<string>(),
                ["created_at"] = now.ToString("O"),
                ["activated_at"] = now.ToString("O"),
                ["current_period_ends_at"] = now.AddMonths(1).ToString("O"),
                ["next_assessment_at"] = now.AddMonths(1).ToString("O"),
                ["customer"] = new JsonObject { ["id"] = customerId },
                ["product"] = new JsonObject
                {
                    ["handle"] = product.Handle,
                    ["name"] = product.Name,
                    ["price_in_cents"] = product.PriceInCents,
                    ["interval"] = 1,
                    ["interval_unit"] = "month",
                },
            };
            SubscriptionsByReference[reference] = stored;
        }

        return fault switch
        {
            WriteFault.DropConnectionAfterWrite => throw new HttpRequestException("connection reset after the subscription was created"),
            WriteFault.DropConnectionAfterWriteThenFailLookups => BreakLookupsAndDrop(),
            WriteFault.ServerErrorAfterWrite => Status(HttpStatusCode.BadGateway, "<html>bad gateway</html>"),
            WriteFault.UnreadableSuccessBody => Status(HttpStatusCode.Created, "{\"subscription\": 42}"),
            _ => Json(HttpStatusCode.Created, new JsonObject { ["subscription"] = stored.DeepClone() }),
        };
    }

    private HttpResponseMessage BreakLookupsAndDrop()
    {
        FailLookups = true;
        throw new HttpRequestException("connection reset after the subscription was created; Maxio lookups now failing");
    }

    private static string QueryValue(string query, string key)
    {
        foreach (var part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = part.Split('=', 2);
            if (kv[0] == key)
            {
                return Uri.UnescapeDataString(kv.Length > 1 ? kv[1].Replace('+', ' ') : "");
            }
        }
        return "";
    }

    private static HttpResponseMessage Json(HttpStatusCode status, JsonNode node) =>
        Status(status, node.ToJsonString(new JsonSerializerOptions()));

    private static HttpResponseMessage Status(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
}

public enum WriteFault
{
    None,
    /// <summary>422 — Maxio refuses the write.</summary>
    Reject,
    /// <summary>500 before anything is stored.</summary>
    ServerErrorBeforeWrite,
    /// <summary>The record is stored, then the connection drops before the response arrives.</summary>
    DropConnectionAfterWrite,
    /// <summary>The record is stored, the connection drops, and every lookup fails from then on (re-read cannot settle it).</summary>
    DropConnectionAfterWriteThenFailLookups,
    /// <summary>The record is stored, then a 502 HTML page comes back.</summary>
    ServerErrorAfterWrite,
    /// <summary>The record is stored, then a 201 whose body does not match the model comes back.</summary>
    UnreadableSuccessBody,
}
