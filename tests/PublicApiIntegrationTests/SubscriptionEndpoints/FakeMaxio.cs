using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>Stands in for the network to Maxio: enough of its API for the subscribe flow.</summary>
public class FakeMaxio : HttpMessageHandler
{
    private readonly object _gate = new();
    private readonly Dictionary<string, int> _customers = new();
    private readonly List<(int Id, int CustomerId, string Plan, string Reference)> _subscriptions = new();
    private int _nextId = 1000;

    public int CustomerPosts { get; private set; }
    public int SubscriptionPosts { get; private set; }

    /// <summary>Drop the connection on the next customer create, after Maxio has stored it.</summary>
    public bool DropAfterCustomerCreate { get; set; }

    /// <summary>Drop the connection on the next subscription create, after Maxio has stored it.</summary>
    public bool DropAfterSubscriptionCreate { get; set; }

    /// <summary>Drop the connection on the next subscription create, before anything is stored.</summary>
    public bool DropBeforeSubscriptionCreate { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        var path = request.RequestUri!.AbsolutePath;
        var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query);

        lock (_gate)
        {
            if (path.EndsWith("/products.json"))
            {
                return Json(HttpStatusCode.OK, new[] { new { product = Product("eshop-pro") } });
            }

            if (path.EndsWith("/customers/lookup.json"))
            {
                return _customers.TryGetValue(query["reference"]!, out var id)
                    ? Json(HttpStatusCode.OK, new { customer = new { id } })
                    : Json(HttpStatusCode.NotFound, new { });
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/customers.json"))
            {
                CustomerPosts++;
                var reference = JsonDocument.Parse(body!).RootElement.GetProperty("customer")
                    .GetProperty("reference").GetString()!;
                var id = _nextId++;
                _customers.Add(reference, id);
                if (DropAfterCustomerCreate)
                {
                    DropAfterCustomerCreate = false;
                    throw new HttpRequestException("connection reset");
                }

                return Json(HttpStatusCode.Created, new { customer = new { id, reference } });
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/subscriptions.json"))
            {
                SubscriptionPosts++;
                if (DropBeforeSubscriptionCreate)
                {
                    DropBeforeSubscriptionCreate = false;
                    throw new HttpRequestException("connection reset");
                }

                var sent = JsonDocument.Parse(body!).RootElement.GetProperty("subscription");
                var subscription = (Id: _nextId++, CustomerId: sent.GetProperty("customer_id").GetInt32(),
                    Plan: sent.GetProperty("product_handle").GetString()!,
                    Reference: sent.GetProperty("reference").GetString()!);
                _subscriptions.Add(subscription);
                if (DropAfterSubscriptionCreate)
                {
                    DropAfterSubscriptionCreate = false;
                    throw new HttpRequestException("connection reset");
                }

                return Json(HttpStatusCode.Created, Envelope(subscription));
            }

            if (path.EndsWith("/subscriptions.json")) // /customers/{id}/subscriptions.json
            {
                var customerId = int.Parse(path.Split('/')[^2]);
                return Json(HttpStatusCode.OK,
                    _subscriptions.Where(s => s.CustomerId == customerId).Select(Envelope).ToArray());
            }

            if (path.EndsWith("/subscriptions/lookup.json"))
            {
                var found = _subscriptions.Where(s => s.Reference == query["reference"]).ToList();
                return found.Count == 1
                    ? Json(HttpStatusCode.OK, Envelope(found[0]))
                    : Json(HttpStatusCode.NotFound, new { });
            }

            throw new InvalidOperationException($"FakeMaxio does not serve {request.Method} {path}");
        }
    }

    private static object Product(string handle) =>
        new { handle, name = "Pro Plan", price_in_cents = 29900, interval = 1, interval_unit = "month" };

    private static object Envelope((int Id, int CustomerId, string Plan, string Reference) s) => new
    {
        subscription = new
        {
            id = s.Id,
            state = "active",
            reference = s.Reference,
            currency = "USD",
            product_price_in_cents = 29900,
            next_assessment_at = "2030-01-31T12:00:00Z",
            product = Product(s.Plan)
        }
    };

    private static HttpResponseMessage Json(HttpStatusCode status, object body) =>
        new(status) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
}
