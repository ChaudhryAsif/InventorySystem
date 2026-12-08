using InventorySystem.Controllers;
using InventorySystem.Core.Models;
using InventorySystem.Core.Options;
using InventorySystem.Core.Services;
using InventorySystem.Data;
using InventorySystem.Models;
using InventorySystem.Services.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Options;
namespace InventorySystem.Tests;

// Editing or cancelling a purchase whose goods were already sold may take stock below zero.
public class PurchaseStockBelowZeroTests
{
    private static ApplicationDbContext Db()
    {
        var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)).Options);
        db.Database.EnsureCreated();
        db.ItemCategory.Add(new ItemCategory { CategoryId = 6, CategoryName = "Reels", GroupType = "RawMaterial", IsActive = true });
        db.Parties.Add(new Party { PartyId = 950, PartyCode = "RAW-GROUP:6", PartyName = "Paper Mill", PartyType = "supplier", Status = "active" });
        db.Items.Add(new Items { ItemID = 903, CategoryID = 6, ItemName = "Reel", IsActive = true, StockUnit = "kg", ItemType = "RawMaterial" });
        db.SaveChanges(); return db;
    }
    private static PurchaseController Buy(ApplicationDbContext db)
    {
        var context = new DefaultHttpContext(); context.Request.Headers["X-Operation-Reason"] = "Entered wrong";
        return new(db, new LedgerPostingService(db, new AccountService(db)), Options.Create(new AccountingOptions()), new StockService(db)) { ControllerContext = new() { HttpContext = context } };
    }
    private static PurchaseInvoiceViewModel Invoice(decimal qty) => new()
    { VendorID = "950", BranchID = 1, PaymentMode = 0, PurchaseDate = new DateTime(2026, 12, 2), Items = [new() { Itemid = 903, Quantity = qty, PurPrice = 100 }] };

    // Saves 10 kg, then 8 kg goes out, leaving 2.
    private static async Task<(ApplicationDbContext db, PurchaseController c, PurchaseInvoice invoice)> BoughtThenUsed()
    {
        var db = Db(); var c = Buy(db); Assert.IsType<OkObjectResult>(await c.Save(Invoice(10)));
        await new StockService(db).AdjustAsync(903, 1, -8); await db.SaveChangesAsync();
        return (db, c, await db.PurchaseInvoice.SingleAsync());
    }

    [Fact] public async Task CancellingAfterTheGoodsWereUsed_TakesStockBelowZero()
    {
        var (db, c, invoice) = await BoughtThenUsed();
        var result = Assert.IsType<OkObjectResult>(await c.Delete(invoice.PurchaseId));
        Assert.Contains("success = True", result.Value!.ToString());
        Assert.Equal(-8, await db.Stock.SumAsync(s => s.Quantity));
        Assert.True((await db.PurchaseInvoice.IgnoreQueryFilters().SingleAsync()).IsCancelled);
    }

    [Fact] public async Task LoweringTheQuantityAfterTheGoodsWereUsed_TakesStockBelowZero()
    {
        var (db, c, invoice) = await BoughtThenUsed();
        var edit = Invoice(5); edit.PurchaseId = invoice.PurchaseId;
        Assert.IsType<OkObjectResult>(await c.Update(edit));
        Assert.Equal(-3, await db.Stock.SumAsync(s => s.Quantity));
        Assert.Equal(5, (await db.PurchaseInvoiceBody.SingleAsync()).Quantity);
    }
}
