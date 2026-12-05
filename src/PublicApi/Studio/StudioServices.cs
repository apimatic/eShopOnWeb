using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The services every studio endpoint needs, as the single dependency of an endpoint.</summary>
public class StudioServices
{
    public StudioCatalogService Catalog { get; }
    public StudioBookingService Bookings { get; }
    public StudioClientService Clients { get; }
    public ILogger<StudioServices> Logger { get; }

    public StudioServices(StudioCatalogService catalog, StudioBookingService bookings, StudioClientService clients,
        ILogger<StudioServices> logger)
    {
        Catalog = catalog;
        Bookings = bookings;
        Clients = clients;
        Logger = logger;
    }
}
