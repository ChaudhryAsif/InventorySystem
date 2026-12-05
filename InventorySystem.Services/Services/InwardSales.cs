using InventorySystem.Core.Models;
using InventorySystem.Data;
using Microsoft.EntityFrameworkCore;

namespace InventorySystem.Core.Services;

// An Inward sale invoice changes no stock and no accounts and is not a sale.
public static class InwardSales
{
    // The invoices that count as sales.
    public static IQueryable<SaleInvoice> Counted(this IQueryable<SaleInvoice> sales) => sales.Where(s => !s.IsInward);

    public static List<int> InwardPassIds(ApplicationDbContext db)
        => db.GatePasses.IgnoreQueryFilters().Where(g => g.Direction == "Inward").Select(g => g.Id).ToList();

    public static string PassNumber(int id, ICollection<int> inwardIds) => (inwardIds.Contains(id) ? "IGP-" : "OGP-") + id.ToString("D6");
}
