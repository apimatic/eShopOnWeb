using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public class UsageDayDto
{
    public string Date { get; set; } = string.Empty;
    public List<UsageComponentDto> Components { get; set; } = new();
    public bool Truncated { get; set; }
}

public class UsageComponentDto
{
    public int? ComponentId { get; set; }
    public string? ComponentHandle { get; set; }
    public string? Name { get; set; }
    public string? UnitName { get; set; }
    public decimal Quantity { get; set; }
    public int OverageQuantity { get; set; }
    public bool Truncated { get; set; }
}
