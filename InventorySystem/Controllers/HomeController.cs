using InventorySystem.Core.Services;
using InventorySystem.Data;
using InventorySystem.Services;
using InventorySystem.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;

namespace InventorySystem.Controllers
{
    [Authorize]
    public class HomeController : Controller
    {
        private readonly ApplicationDbContext _context;
        private readonly IPermissionService _permissions;
        public HomeController(ApplicationDbContext context, IPermissionService permissions) { _context = context; _permissions = permissions; }

        public async Task<IActionResult> Index()
        {
            ViewData["Title"] = "Dashboard";
            var sections = await AllowedSectionsAsync();

            if (sections.Count == 0)
            {
                var links = await AllowedLinksAsync(DashboardSections.SimplePageLinks);
                return View("GenericDashboard", links);
            }

            var vm = await BuildDashboardAsync(sections);
            vm.Sections = sections;
            if (sections.Contains("QuickActions")) vm.QuickLinks = await AllowedLinksAsync(DashboardSections.QuickLinks);
            return View(vm);
        }

        // The sections the signed-in person may see: the SuperAdmin's per-role choices (see DashboardSections).
        private async Task<HashSet<string>> AllowedSectionsAsync()
        {
            var names = User.FindAll(ClaimTypes.Role).Select(c => c.Value).Distinct().ToList();
            var roleRows = await _context.Roles.Where(r => names.Contains(r.Name)).Select(r => new { r.Id, r.Name }).ToListAsync();
            var ids = roleRows.Select(r => r.Id).ToList();
            var saved = new Dictionary<int, List<string>>();
            try
            {
                // Table missing (script not run yet) means nothing saved: everyone keeps the old behaviour.
                var rows = await _context.RoleDashboardSections.Where(s => ids.Contains(s.RoleId)).ToListAsync();
                foreach (var g in rows.GroupBy(s => s.RoleId))
                    saved[g.Key] = g.Where(s => s.SectionCode != DashboardSections.ConfiguredMarker).Select(s => s.SectionCode).ToList();
            }
            catch (Exception) { }
            var roles = names.Select(n =>
            {
                var row = roleRows.FirstOrDefault(r => r.Name == n);
                return (n, row != null && saved.TryGetValue(row.Id, out var list) ? (IReadOnlyCollection<string>?)list : null);
            });
            return DashboardSections.ForUser(User.IsInRole("SuperAdmin"), roles);
        }

        private async Task<List<DashboardSections.QuickLink>> AllowedLinksAsync(IEnumerable<DashboardSections.QuickLink> all)
        {
            var result = new List<DashboardSections.QuickLink>();
            foreach (var l in all)
                if (await _permissions.HasPermissionAsync(User, l.Permission)) result.Add(l);
            return result;
        }

        // ── API endpoint for Sales Chart (AJAX refresh) ───────────────────────
        [HttpGet]
        public async Task<IActionResult> GetChartData()
        {
            if (!(await AllowedSectionsAsync()).Contains("SalesChart")) return Forbid();
            var today = DateTime.Today;
            var labels = new List<string>();
            var sales = new List<decimal>();
            var purchases = new List<decimal>();

            for (int i = 6; i >= 0; i--)
            {
                var day = today.AddDays(-i);
                labels.Add(day.ToString("dd MMM"));

                var daySales = await _context.SaleInvoice.Counted()
                    .Where(s => s.SaleDate.HasValue && s.SaleDate.Value.Date == day)
                    .SumAsync(s => (decimal?)s.NetAmount ?? 0);

                var dayPurchases = await _context.PurchaseInvoice
                    .Where(p => p.PurchaseDate.HasValue && p.PurchaseDate.Value.Date == day)
                    .SumAsync(p => (decimal?)p.TotalAmount ?? 0);

                sales.Add(daySales);
                purchases.Add(dayPurchases);
            }

            return Json(new { labels, sales, purchases });
        }

        private sealed class ItemBalance
        {
            public long ItemID { get; set; }
            public string? ItemName { get; set; }
            public string? Category { get; set; }
            public decimal ReorderLevel { get; set; }
            public decimal Quantity { get; set; }
        }

        // ── Private builder ───────────────────────────────────────────────────
        private async Task<DashboardViewModel> BuildDashboardAsync(HashSet<string> show)
        {
            var today = DateTime.Today;
            var yesterday = today.AddDays(-1);
            var weekAgo = today.AddDays(-7);


            // ── Stat Cards ────────────────────────────────────────────────────
            // Each block runs only for a section this person may see.
            decimal todaySales = 0, yesterdaySales = 0, todayPurchases = 0, lastWeekPurchases = 0;
            if (show.Contains("StatSales"))
            {
                todaySales = await _context.SaleInvoice.Counted()
                    .Where(s => s.SaleDate.HasValue && s.SaleDate.Value.Date == today)
                    .SumAsync(s => (decimal?)s.NetAmount ?? 0);

                yesterdaySales = await _context.SaleInvoice.Counted()
                    .Where(s => s.SaleDate.HasValue && s.SaleDate.Value.Date == yesterday)
                    .SumAsync(s => (decimal?)s.NetAmount ?? 0);
            }

            if (show.Contains("StatPurchases"))
            {
                todayPurchases = await _context.PurchaseInvoice
                    .Where(p => p.PurchaseDate.HasValue && p.PurchaseDate.Value.Date == today)
                    .SumAsync(p => (decimal?)p.TotalAmount ?? 0);

                lastWeekPurchases = await _context.PurchaseInvoice
                    .Where(p => p.PurchaseDate.HasValue && p.PurchaseDate.Value.Date >= weekAgo && p.PurchaseDate.Value.Date < today)
                    .SumAsync(p => (decimal?)p.TotalAmount ?? 0);
            }

            int totalItems = 0, lowStockItems = 0;
            var itemBalances = new List<ItemBalance>();
            if (show.Contains("StatItems") || show.Contains("LowStock"))
            {
                totalItems = await _context.Items.CountAsync(i => i.IsActive == true);

                itemBalances = await _context.Items.Where(i => i.IsActive == true).Select(i => new ItemBalance
                {
                    ItemID = i.ItemID, ItemName = i.ItemName, Category = i.Category.CategoryName, ReorderLevel = i.ReorderLevel,
                    Quantity = _context.Stock.Where(st => st.ItemId == i.ItemID).Sum(st => (decimal?)st.Quantity) ?? 0
                }).ToListAsync();
                lowStockItems = itemBalances.Count(i => i.Quantity <= i.ReorderLevel);
            }

            int pendingOrders = 0, yesterdayPending = 0;
            if (show.Contains("StatOrders"))
            {
                pendingOrders = await _context.ProductionOrder
                    .CountAsync(p => p.Status == "Pending" || p.Status == "InProduction");

                yesterdayPending = await _context.ProductionOrder
                    .CountAsync(p => p.CreatedDate.Date == yesterday
                                  && (p.Status == "Pending" || p.Status == "InProduction"));
            }

            // ── Sales Chart last 7 days ───────────────────────────────────────
            var chartLabels = new List<string>();
            var chartSales = new List<decimal>();
            var chartPurchases = new List<decimal>();

            if (show.Contains("SalesChart"))
            for (int i = 6; i >= 0; i--)
            {
                var day = today.AddDays(-i);
                chartLabels.Add(day.ToString("dd MMM"));

                var ds = await _context.SaleInvoice.Counted()
                    .Where(s => s.SaleDate.HasValue && s.SaleDate.Value.Date == day)
                    .SumAsync(s => (decimal?)s.NetAmount ?? 0);

                var dp = await _context.PurchaseInvoice
                    .Where(p => p.PurchaseDate.HasValue && p.PurchaseDate.Value.Date == day)
                    .SumAsync(p => (decimal?)p.TotalAmount ?? 0);

                chartSales.Add(ds);
                chartPurchases.Add(dp);
            }

            // ── Recent Activity ───────────────────────────────────────────────
            var activities = new List<RecentActivityItem>();
            if (show.Contains("RecentActivity"))
            {
            var recentSales = await _context.SaleInvoice.Counted()
                .OrderByDescending(s => s.SaleDate).ThenByDescending(s => s.SaleId)
                .Take(3)
                .Select(s => new RecentActivityItem
                {
                    Icon = "🛒",
                    Title = $"Sale Invoice #{s.SaleId} — {s.NetAmount:N0}",
                    Time = s.SaleDate.HasValue ? s.SaleDate.Value.ToString("dd MMM, hh:mm tt") : "",
                    Type = "sale"
                }).ToListAsync();

            var recentPurchases = await _context.PurchaseInvoice
                .OrderByDescending(p => p.PurchaseDate).ThenByDescending(p => p.PurchaseId)
                .Take(3)
                .Select(p => new RecentActivityItem
                {
                    Icon = "📦",
                    Title = $"Purchase Invoice #{p.PurchaseId} — {p.TotalAmount:N0}",
                    Time = p.PurchaseDate.HasValue ? p.PurchaseDate.Value.ToString("dd MMM, hh:mm tt") : "",
                    Type = "purchase"
                }).ToListAsync();

            var recentProduction = await _context.ProductionOrder
                .OrderByDescending(p => p.ProductionOrderId)
                .Take(2)
                .Select(p => new RecentActivityItem
                {
                    Icon = "🏭",
                    Title = $"Production Order #{p.ProductionOrderId} — {p.ProductName} ({p.Status})",
                    Time = p.CreatedDate.ToString("dd MMM, hh:mm tt"),
                    Type = "production"
                }).ToListAsync();

            activities = recentSales
                .Concat(recentPurchases)
                .Concat(recentProduction)
                .OrderByDescending(a => a.Time)
                .Take(8)
                .ToList();
            }

            // ── Top Selling Items (this month) ────────────────────────────────
            var monthStart = new DateTime(today.Year, today.Month, 1);
            var topSellingItems = new List<TopSellingItem>();
            if (show.Contains("TopItems"))
            {
            var topSelling = await _context.SaleInvoiceBody
                .Where(b => b.SaleInvoice != null
                         && !b.SaleInvoice.IsInward
                         && b.SaleInvoice.SaleDate.HasValue
                         && b.SaleInvoice.SaleDate.Value >= monthStart)
                .GroupBy(b => b.ItemId)
                .Select(g => new
                {
                    ItemId = g.Key,
                    QuantitySold = g.Sum(x => x.Quantity ?? 0),
                    Revenue = g.Sum(x => x.Total ?? 0)
                })
                .OrderByDescending(g => g.Revenue)
                .Take(5)
                .ToListAsync();

            foreach (var t in topSelling)
            {
                if (t.ItemId == null) continue;
                var item = await _context.Items
                    .Include(i => i.Category)
                    .FirstOrDefaultAsync(i => i.ItemID == t.ItemId);
                var stock = await _context.Stock
                    .Where(s => s.ItemId == t.ItemId)
                    .SumAsync(s => (decimal?)s.Quantity ?? 0);

                topSellingItems.Add(new TopSellingItem
                {
                    ItemId = t.ItemId.Value,
                    ItemName = item?.ItemName ?? "—",
                    Category = item?.Category?.CategoryName ?? "—",
                    QuantitySold = t.QuantitySold,
                    Revenue = t.Revenue,
                    CurrentStock = stock
                });
            }
            }

            // ── Low Stock Alerts ──────────────────────────────────────────────
            var lowStock = !show.Contains("LowStock") ? new List<LowStockAlert>() : itemBalances.Where(i => i.Quantity <= i.ReorderLevel).OrderBy(i => i.Quantity).Take(5)
                .Select(i => new LowStockAlert { ItemId = i.ItemID, ItemName = i.ItemName ?? "—", Category = i.Category, CurrentStock = i.Quantity }).ToList();

            // ── Top Customers (this month) ────────────────────────────────────
            var topCustomerList = new List<TopParty>();
            if (show.Contains("TopCustomers"))
            {
            var topCustomers = await _context.SaleInvoice.Counted()
                .Where(s => s.SaleDate.HasValue && s.SaleDate.Value >= monthStart)
                .GroupBy(s => s.CustomerID)
                .Select(g => new
                {
                    CustomerId = g.Key,
                    Total = g.Sum(x => x.NetAmount ?? 0),
                    Count = g.Count()
                })
                .OrderByDescending(g => g.Total)
                .Take(5)
                .ToListAsync();

            foreach (var c in topCustomers)
            {
                var party = await _context.Parties
                    .FirstOrDefaultAsync(p => p.PartyId.ToString() == c.CustomerId);
                topCustomerList.Add(new TopParty
                {
                    PartyName = party?.PartyName ?? c.CustomerId ?? "—",
                    TotalAmount = c.Total,
                    TotalInvoices = c.Count
                });
            }
            }

            // ── Top Suppliers (this month) ────────────────────────────────────
            var topSupplierList = new List<TopParty>();
            if (show.Contains("TopSuppliers"))
            {
            var topSuppliers = await _context.PurchaseInvoice
                .Where(p => p.PurchaseDate.HasValue && p.PurchaseDate.Value >= monthStart)
                .GroupBy(p => p.VendorID)
                .Select(g => new
                {
                    VendorId = g.Key,
                    Total = g.Sum(x => x.TotalAmount ?? 0),
                    Count = g.Count()
                })
                .OrderByDescending(g => g.Total)
                .Take(5)
                .ToListAsync();

            foreach (var s in topSuppliers)
            {
                var party = await _context.Parties
                    .FirstOrDefaultAsync(p => p.PartyId.ToString() == s.VendorId);
                topSupplierList.Add(new TopParty
                {
                    PartyName = party?.PartyName ?? s.VendorId ?? "—",
                    TotalAmount = s.Total,
                    TotalInvoices = s.Count
                });
            }
            }

            return new DashboardViewModel
            {
                TodaySales = todaySales,
                YesterdaySales = yesterdaySales,
                TodayPurchases = todayPurchases,
                LastWeekPurchases = lastWeekPurchases,
                TotalItems = totalItems,
                LowStockCount = lowStockItems,
                PendingOrders = pendingOrders,
                YesterdayPendingOrders = yesterdayPending,
                ChartLabels = chartLabels,
                ChartSalesData = chartSales,
                ChartPurchaseData = chartPurchases,
                RecentActivities = activities,
                TopSellingItems = topSellingItems,
                LowStockAlerts = lowStock,
                TopCustomers = topCustomerList,
                TopSuppliers = topSupplierList
            };
        }
    }
}
