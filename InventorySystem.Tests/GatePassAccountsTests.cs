using System.Security.Claims;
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

// The Outward gate pass books the sale (customer debit + Sales credit); the sale invoice posts nothing.
public class GatePassAccountsTests
{
    private static ApplicationDbContext Db()
    {
        var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)).Options);
        db.Database.EnsureCreated();
        db.ItemCategory.AddRange(new ItemCategory { CategoryId = 5, CategoryName = "Hi Sun", GroupType = "FinishedGoods", IsActive = true }, new ItemCategory { CategoryId = 6, CategoryName = "Reels", GroupType = "RawMaterial", IsActive = true });
        db.Parties.AddRange(new Party { PartyId = 901, PartyName = "Plain Co", PartyType = "customer", Status = "active" });
        db.Items.Add(new Items { ItemID = 902, CategoryID = 5, ItemName = "Boxes", IsActive = true, ItemType = "FinishedGoods", StockUnit = "pcs", SalePrice = 150 });
        db.SaveChanges(); return db;
    }
    private static GatePassController Gate(ApplicationDbContext db, bool gl = true)
    {
        var accounts = new AccountService(db);
        return new GatePassController(db, null, new LedgerPostingService(db, accounts), Options.Create(new AccountingOptions { PostToGeneralLedger = gl }))
        { ControllerContext = new() { HttpContext = new DefaultHttpContext { User = new(new ClaimsIdentity([new Claim(ClaimTypes.Name, "QA")], "QA")) } } };
    }
    private static SaleController Sales(ApplicationDbContext db)
    {
        var accounts = new AccountService(db);
        return new SaleController(db, new LedgerPostingService(db, accounts), Options.Create(new AccountingOptions()), new StockService(db));
    }
    private static GatePass Pass(int? partyId = 901, int? groupId = null, decimal? price = 150, decimal qty = 100, string direction = "Outward", long? itemId = null) => new()
    {
        Direction = direction, PartyId = partyId, GroupId = groupId, PartyName = "Customer", BranchId = 1, PassDate = DateTime.Today,
        Lines = [new() { ItemId = itemId, Description = "Boxes", Unit = "pcs", UnitPrice = price, TotalQuantity = qty }]
    };
    private static async Task<decimal> Owed(ApplicationDbContext db, int party) => (await new AccountService(db).GetPartyStatementAsync(party, null, null)).LastOrDefault()?.Balance ?? 0;

    [Theory][InlineData(true)][InlineData(false)]
    public async Task AnOutwardPass_DebitsTheCustomerOnce_WithOrWithoutGeneralLedger(bool gl)
    {
        using var db = Db(); var c = Gate(db, gl);
        Assert.IsType<OkObjectResult>(await c.Save(Pass()));
        var row = await db.AccountLedger.SingleAsync(); Assert.Equal(TransactionTypes.GatePass, row.TransactionType); Assert.Equal(15000, row.Debit); Assert.Equal(901, row.PartyId);
        Assert.Equal(15000, await Owed(db, 901)); Assert.Equal(15000, (await new AccountService(db).GetOutstandingReportAsync("customer")).Single().Balance);
        var pass = await db.GatePasses.SingleAsync(); Assert.Equal(gl, pass.GLVoucherId != null);
        if (gl) { var gls = await db.GeneralLedger.Where(g => g.VoucherId == pass.GLVoucherId).ToListAsync(); Assert.Equal(15000, gls.Sum(g => g.Debit)); Assert.Equal(15000, gls.Sum(g => g.Credit)); }
    }

    [Fact] public async Task ALineWithoutAPrice_TakesTheItemsSalePrice()
    {
        using var db = Db(); var c = Gate(db);
        Assert.IsType<OkObjectResult>(await c.Save(Pass(price: null, qty: 10, itemId: 902, groupId: 5, partyId: null)));
        Assert.Equal(150, (await db.GatePassLines.SingleAsync()).UnitPrice); Assert.Equal(1500, (await db.AccountLedger.SingleAsync()).Debit);
    }

    [Fact] public async Task ACustomerGroupPass_PostsToTheGroupsCustomerAccount()
    {
        using var db = Db(); var c = Gate(db);
        Assert.IsType<OkObjectResult>(await c.Save(Pass(partyId: null, groupId: 5, itemId: 902, qty: 4)));
        var party = await db.Parties.SingleAsync(p => p.PartyCode == "FG-GROUP:5"); Assert.Equal("Hi Sun", party.PartyName);
        Assert.Equal(party.PartyId, (await db.AccountLedger.SingleAsync()).PartyId); Assert.Equal(600, await Owed(db, party.PartyId));
    }

    [Fact] public async Task EditingRepostsTheNewAmount_AndCancellingRemovesIt()
    {
        using var db = Db(); var c = Gate(db); var model = Pass(); Assert.IsType<OkObjectResult>(await c.Save(model));
        var saved = await db.GatePasses.SingleAsync(); model.Id = saved.Id; model.Revision = saved.Revision; model.Lines[0].TotalQuantity = 40;
        Assert.IsType<OkObjectResult>(await c.Save(model)); Assert.Equal(6000, await Owed(db, 901));
        Assert.Equal(1, await db.AccountLedger.CountAsync()); Assert.Equal(2, await db.AccountLedger.IgnoreQueryFilters().CountAsync());   // the first posting was voided
        var current = await db.GatePasses.SingleAsync();
        Assert.IsType<OkObjectResult>(await c.Cancel(new GatePassController.CancelRequest { Id = current.Id, Revision = current.Revision, Reason = "Entered twice" }));
        Assert.Equal(0, await Owed(db, 901)); Assert.Empty(await new AccountService(db).GetOutstandingReportAsync("customer")); Assert.Null((await db.GatePasses.SingleAsync()).GLVoucherId);
    }

    [Fact] public async Task AnInwardPass_AndAZeroAmountPass_PostNothing()
    {
        using var db = Db(); var c = Gate(db);
        Assert.IsType<OkObjectResult>(await c.Save(Pass(direction: "Inward"))); Assert.IsType<OkObjectResult>(await c.Save(Pass(price: 0)));
        Assert.Empty(await db.AccountLedger.ToListAsync()); Assert.All(await db.GatePasses.ToListAsync(), g => Assert.Null(g.GLVoucherId));
    }

    [Fact] public async Task AnOutwardPass_NeedsACustomerFromTheList()
    {
        using var db = Db(); var c = Gate(db);
        var r = await c.Save(Pass(partyId: null)); Assert.IsType<BadRequestObjectResult>(r); Assert.Empty(await db.GatePasses.ToListAsync());
    }

    [Fact] public async Task ASaleInvoice_PostsNothing_SoTheCustomerIsNotChargedTwice()
    {
        using var db = Db(); Assert.IsType<OkObjectResult>(await Gate(db).Save(Pass()));
        var sale = new SaleInvoiceViewModel { CustomerID = "901", BranchID = 1, PaymentMode = 0, SaleDate = DateTime.Today, Items = [new() { ItemId = 902, Quantity = 100, SalePrice = 150 }] };
        Assert.IsType<OkObjectResult>(await Sales(db).Save(sale));
        Assert.Equal(15000, await Owed(db, 901)); Assert.Equal(1, await db.AccountLedger.CountAsync()); Assert.Null((await db.SaleInvoice.SingleAsync()).GLVoucherId);
    }

    [Fact] public async Task AnOlderPostedInvoice_KeepsItsAccountsWhenEdited()
    {
        using var db = Db(); var sales = Sales(db); var model = new SaleInvoiceViewModel { CustomerID = "901", BranchID = 1, PaymentMode = 0, SaleDate = DateTime.Today, Items = [new() { ItemId = 902, Quantity = 10, SalePrice = 150 }], NetAmount = 1500, TotalAmount = 1500 };
        Assert.IsType<OkObjectResult>(await sales.Save(model)); var invoice = await db.SaleInvoice.SingleAsync();
        db.AccountLedger.Add(new AccountLedger { PartyId = 901, EntryDate = DateTime.Today, TransactionType = TransactionTypes.SaleInvoice, ReferenceId = invoice.SaleId, Debit = 1500, Credit = 0, BranchId = 1, CreatedDate = DateTime.Now }); await db.SaveChangesAsync();
        model.SaleId = invoice.SaleId; model.NetAmount = 3000; model.TotalAmount = 3000; model.Items[0].Quantity = 20;
        Assert.IsType<OkObjectResult>(await sales.Update(model));
        Assert.Equal(3000, await Owed(db, 901));   // the old posting was replaced, not dropped
    }

    [Fact] public async Task APassAlreadyBookedByAnOlderInvoice_IsNotBookedAgainWhenSaved()
    {
        using var db = Db(); var c = Gate(db);
        db.GatePasses.Add(new GatePass { Direction = "Outward", PartyId = 901, PartyName = "Customer", BranchId = 1, PassDate = DateTime.Today, Lines = [new() { Description = "Boxes", Unit = "pcs", UnitPrice = 150, TotalQuantity = 100 }] }); await db.SaveChangesAsync();
        var pass = await db.GatePasses.Include(g => g.Lines).SingleAsync();
        db.SaleInvoice.Add(new SaleInvoice { CustomerID = "901", BranchID = 1, GatePassId = pass.Id, SaleDate = DateTime.Today, NetAmount = 15000 }); await db.SaveChangesAsync();
        var sale = await db.SaleInvoice.SingleAsync(); db.AccountLedger.Add(new AccountLedger { PartyId = 901, EntryDate = DateTime.Today, TransactionType = TransactionTypes.SaleInvoice, ReferenceId = sale.SaleId, Debit = 15000, Credit = 0, BranchId = 1, CreatedDate = DateTime.Now }); await db.SaveChangesAsync();
        var model = Pass(); model.Id = pass.Id; model.Revision = pass.Revision; Assert.IsType<OkObjectResult>(await c.Save(model));
        Assert.Equal(15000, await Owed(db, 901)); Assert.DoesNotContain(await db.AccountLedger.ToListAsync(), l => l.TransactionType == TransactionTypes.GatePass);
    }

    [Fact] public void TheScreens_ShowTheOutwardPrice_AndHideThePaymentModeOnNewInvoices()
    {
        string Src(params string[] p) { var dir = new DirectoryInfo(AppContext.BaseDirectory); while (dir != null && !File.Exists(Path.Combine(dir.FullName, "InventorySystem", "Views", "Sale", "Index.cshtml"))) dir = dir.Parent; return File.ReadAllText(Path.Combine(new[] { dir!.FullName, "InventorySystem" }.Concat(p).ToArray())); }
        Assert.Contains("<th>Total Qty</th><th>Unit Price</th>", Src("Views", "GatePass", "Create.cshtml"));
        Assert.DoesNotContain("gp-price').closest('td').hidden=true", Src("wwwroot", "js", "gatepass.js"));
        Assert.Contains("id=\"paymentModeGroup\" hidden", Src("Views", "Sale", "Index.cshtml"));
    }
}
