namespace InventorySystem.Core.Services;

// The parts of the dashboard, and which of them a person sees (chosen per role by the SuperAdmin).
public static class DashboardSections
{
    // Saved with every role setup so that "nothing ticked" is different from "never set up".
    public const string ConfiguredMarker = "*";

    public sealed record Section(string Code, string Title, string Description);

    public static readonly IReadOnlyList<Section> All =
    [
        new("StatSales", "Sales today", "Today's sales total and the change from yesterday"),
        new("StatPurchases", "Purchases today", "Today's purchases total and the change from last week"),
        new("StatItems", "Inventory items", "Number of active items and how many are low on stock"),
        new("StatOrders", "Production orders", "Pending and active production orders"),
        new("QuickActions", "Quick actions", "Shortcut buttons; each one appears only if the person may use it"),
        new("SalesChart", "Sales and purchases chart", "Sales and purchases for the last 7 days"),
        new("RecentActivity", "Recent activity", "Latest sales, purchases and production orders"),
        new("TopItems", "Top selling items", "Best sellers this month"),
        new("LowStock", "Low stock alerts", "Items at or below their reorder level"),
        new("TopCustomers", "Top customers", "Biggest customers this month"),
        new("TopSuppliers", "Top suppliers", "Biggest suppliers this month"),
    ];

    public sealed record QuickLink(string Label, string Icon, string Url, string Permission);

    // Shortcut buttons; a person sees only the ones their permissions allow.
    public static readonly IReadOnlyList<QuickLink> QuickLinks =
    [
        new("New Sale", "🛒", "/Sale/Index", "Sale.Create"),
        new("New Purchase", "📥", "/Purchase/Index", "Purchase.Create"),
        new("Add Item", "➕", "/Item/Index", "Item.View"),
        new("Customers & Suppliers", "👥", "/Parties/Index", "Parties.View"),
        new("Reports", "📊", "/Report/StockReport", "Report.View"),
        new("Stock Adjust", "📦", "/StockAdjustment/Create", "StockAdjustment.Create"),
        new("Create Production Order", "🏭", "/Production/Create", "Production.Create"),
        new("Pay Money", "💳", "/Accounts/PaymentVoucher", "Accounts.Create"),
    ];

    // The simple page for people with no dashboard sections also offers Cost Sheet.
    public static readonly IReadOnlyList<QuickLink> SimplePageLinks = [.. QuickLinks, new("Cost Sheet", "📋", "/CostSheet/Index", "CostSheet.View")];

    public static readonly HashSet<string> Codes = All.Select(s => s.Code).ToHashSet();

    // saved: the sections stored for the role, or null when the role has never been set up.
    // A role with saved choices shows exactly those. An Admin role never set up shows everything, as it always did.
    // Any other role never set up shows nothing, so the person gets the simple welcome page, as before.
    // SuperAdmin always sees everything. A person with several roles sees the combined sections.
    public static HashSet<string> ForUser(bool isSuperAdmin, IEnumerable<(string Role, IReadOnlyCollection<string>? Saved)> roles)
    {
        if (isSuperAdmin) return new HashSet<string>(Codes);
        var result = new HashSet<string>();
        foreach (var (role, saved) in roles)
        {
            if (saved != null) result.UnionWith(saved.Where(Codes.Contains));
            else if (role.Equals("Admin", StringComparison.OrdinalIgnoreCase)) result.UnionWith(Codes);
        }
        return result;
    }
}
