using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Web;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>Stands in for the Maxio API so that these tests never leave the process.</summary>
public class StubMaxio : HttpMessageHandler
{
    private readonly object _gate = new();
    private readonly List<(int Id, string Reference)> _customers = new();
    private readonly List<(int CustomerId, int Id, string Reference, string Handle)> _subscriptions = new();
    private int _nextId = 1;

    /// <summary>When set, subscription signups are refused with this message.</summary>
    public string? RejectSignupsWith { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        var path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath);
        var reference = HttpUtility.ParseQueryString(request.RequestUri.Query)["reference"];

        lock (_gate)
        {
            if (path == "/product_families/handle:test-family/products.json")
            {
                return Reply(HttpStatusCode.OK, new[] { new { product = Product("gold") } });
            }
            if (path == "/customers/lookup.json")
            {
                var match = _customers.Where(c => c.Reference == reference).ToList();
                return match.Count == 0
                    ? Reply(HttpStatusCode.NotFound, new { })
                    : Reply(HttpStatusCode.OK, new { customer = new { id = match[0].Id, reference } });
            }
            if (path == "/customers.json")
            {
                var created = JsonDocument.Parse(body!).RootElement.GetProperty("customer").GetProperty("reference").GetString()!;
                _customers.Add((_nextId, created));
                return Reply(HttpStatusCode.Created, new { customer = new { id = _nextId++, reference = created } });
            }
            if (path == "/subscriptions.json")
            {
                if (RejectSignupsWith is not null)
                {
                    return Reply(HttpStatusCode.UnprocessableEntity, new { errors = new[] { RejectSignupsWith } });
                }
                var signup = JsonDocument.Parse(body!).RootElement.GetProperty("subscription");
                var added = (signup.GetProperty("customer_id").GetInt32(), _nextId++,
                    signup.GetProperty("reference").GetString()!, signup.GetProperty("product_handle").GetString()!);
                _subscriptions.Add(added);
                return Reply(HttpStatusCode.Created, Subscription(added));
            }
            if (path == "/subscriptions/lookup.json")
            {
                var match = _subscriptions.Where(s => s.Reference == reference).ToList();
                return match.Count == 0 ? Reply(HttpStatusCode.NotFound, new { }) : Reply(HttpStatusCode.OK, Subscription(match[0]));
            }
            var customerId = int.Parse(path.Split('/')[2]);
            return Reply(HttpStatusCode.OK, _subscriptions.Where(s => s.CustomerId == customerId).Select(Subscription).ToArray());
        }
    }

    private static object Product(string handle) =>
        new { id = 1, name = "Gold", handle, price_in_cents = 1500, interval = 1, interval_unit = "month" };

    private static object Subscription((int CustomerId, int Id, string Reference, string Handle) s) => new
    {
        subscription = new
        {
            id = s.Id,
            state = "active",
            reference = s.Reference,
            product_price_in_cents = 1500,
            currency = "USD",
            next_assessment_at = "2030-02-01T00:00:00Z",
            product = Product(s.Handle)
        }
    };

    private static HttpResponseMessage Reply(HttpStatusCode status, object body) =>
        new(status) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
}
