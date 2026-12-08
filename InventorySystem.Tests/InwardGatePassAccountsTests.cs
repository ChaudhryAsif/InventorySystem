using System.Security.Claims;
using System.Text.Json;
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

// The Inward gate pass books the purchase (supplier credit + Purchases debit); a new purchase invoice posts no supplier credit.
public class InwardGatePassAccountsTests
{
    private static readonly DateTime From = new(2026, 12, 1);

    private static ApplicationDbContext Db()
    {
        var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)).Options);
        db.Database.EnsureCreated();
        db.ItemCategory.Add(new ItemCategory { CategoryId = 6, CategoryName = "Reels", GroupType = "RawMaterial", IsActive = true });
        db.Parties.Add(new Party { PartyId = 950, PartyCode = "RAW-GROUP:6", PartyName = "Paper Mill", PartyType = "supplier", Status = "active" });
        db.Items.Add(new Items { ItemID = 903, CategoryID = 6, ItemName = "Reel", IsActive = true, StockUnit = "kg", ItemType = "RawMaterial" });
        db.SaveChanges(); return db;
    }
    private static GatePassController Gate(ApplicationDbContext db, bool gl = true)
        => new(db, null, new LedgerPostingService(db, new AccountService(db)), Options.Create(new AccountingOptions { PostToGeneralLedger = gl }))
        { ControllerContext = new() { HttpContext = new DefaultHttpContext { User = new(new ClaimsIdentity([new Claim(ClaimTypes.Name, "boss"), new Claim(ClaimTypes.Role, "SuperAdmin")], "QA")) } } };
    private static PurchaseController Buy(ApplicationDbContext db, bool gl = true)
        => new(db, new LedgerPostingService(db, new AccountService(db)), Options.Create(new AccountingOptions { PostToGeneralLedger = gl }), new StockService(db));
    private static GatePass Pass(int? partyId = 950, int? groupId = null, decimal? price = 150, decimal qty = 100, long? itemId = 903) => new()
    {
        Direction = "Inward", PartyId = partyId, GroupId = groupId, PartyName = "Paper Mill", BranchId = 1, PassDate = From.AddDays(2),
        Lines = [new() { ItemId = itemId, Description = "Reel", Unit = "kg", UnitPrice = price, TotalQuantity = qty }]
    };
    private static PurchaseInvoiceViewModel Invoice(int mode = 0, decimal price = 120) => new()
    { VendorID = "950", BranchID = 1, PaymentMode = mode, PurchaseDate = From.AddDays(1), Items = [new() { Itemid = 903, Quantity = 10, PurPrice = price }] };
    private static Task<List<AccountLedger>> Rows(ApplicationDbContext db, string type) => db.AccountLedger.Where(l => l.TransactionType == type).ToListAsync();
    private static int Head(ApplicationDbContext db, string code) => db.AccountHeads.Single(a => a.AccountCode == code).AccountHeadId;

    [Theory][InlineData(true)][InlineData(false)]
    public async Task AnInwardPass_CreditsTheSupplier_AndBooksPurchases(bool gl)
    {
        using var db = Db(); Assert.IsType<OkObjectResult>(await Gate(db, gl).Save(Pass()));
        var row = Assert.Single(await Rows(db, TransactionTypes.GatePass));
        Assert.Equal(950, row.PartyId); Assert.Equal(15000, row.Credit); Assert.Equal(0, row.Debit); Assert.StartsWith("Inward Gate Pass", row.Description);
        Assert.Equal(From.AddDays(2), row.EntryDate);
        var pass = await db.GatePasses.SingleAsync(); Assert.Equal(gl, pass.GLVoucherId != null);
        if (gl)
        {
            var lines = await db.GeneralLedger.Where(g => g.VoucherId == pass.GLVoucherId).ToListAsync();
            Assert.Equal(15000, lines.Single(g => g.AccountHeadId == Head(db, "5101")).Debit);
            Assert.Equal(15000, lines.Single(g => g.AccountHeadId == Head(db, "2201")).Credit);
        }
        Assert.Equal(15000, (await new AccountService(db).GetOutstandingReportAsync("supplier")).Single().Balance);
    }

    [Fact] public async Task EditingRepostsTheNewAmount_AndCancellingRemovesIt()
    {
        using var db = Db(); var c = Gate(db); var model = Pass(); Assert.IsType<OkObjectResult>(await c.Save(model));
        var saved = await db.GatePasses.SingleAsync(); model.Id = saved.Id; model.Revision = saved.Revision; model.Lines[0].TotalQuantity = 40;
        Assert.IsType<OkObjectResult>(await c.Save(model));
        Assert.Equal(6000, Assert.Single(await Rows(db, TransactionTypes.GatePass)).Credit);
        Assert.Equal(2, await db.AccountLedger.IgnoreQueryFilters().CountAsync());
        var current = await db.GatePasses.SingleAsync();
        Assert.IsType<OkObjectResult>(await c.Cancel(new GatePassController.CancelRequest { Id = current.Id, Revision = current.Revision, Reason = "Entered twice" }));
        Assert.Empty(await Rows(db, TransactionTypes.GatePass)); Assert.Null((await db.GatePasses.SingleAsync()).GLVoucherId);
        Assert.Empty(await new AccountService(db).GetOutstandingReportAsync("supplier"));
    }

    [Fact] public async Task ARawMaterialGroup_IsCreditedThroughItsSupplierAccount()
    {
        using var db = Db(); Assert.IsType<OkObjectResult>(await Gate(db).Save(Pass(partyId: null, groupId: 6)));
        var account = await db.Parties.SingleAsync(p => p.PartyCode == "RAW-GROUP:6"); Assert.Equal("supplier", account.PartyType);
        var row = Assert.Single(await Rows(db, TransactionTypes.GatePass)); Assert.Equal(account.PartyId, row.PartyId); Assert.Equal(15000, row.Credit);
    }

    [Fact] public async Task AnInwardPass_NeedsASupplierFromTheList()
    {
        using var db = Db(); var result = Assert.IsType<BadRequestObjectResult>(await Gate(db).Save(Pass(partyId: null)));
        Assert.Contains("supplier", JsonSerializer.Serialize(result.Value)); Assert.Empty(db.GatePasses);
    }

    [Fact] public async Task ALineWithoutAPrice_TakesTheLastPurchasePrice()
    {
        using var db = Db(); Assert.IsType<OkObjectResult>(await Buy(db).Save(Invoice(price: 120)));
        Assert.IsType<OkObjectResult>(await Gate(db).Save(Pass(price: null)));
        Assert.Equal(120, (await db.GatePassLines.SingleAsync()).UnitPrice);
        Assert.Equal(12000, Assert.Single(await Rows(db, TransactionTypes.GatePass)).Credit);
    }

    [Fact] public async Task ANewCreditPurchaseInvoice_PostsNothingToTheSupplier()
    {
        using var db = Db(); Assert.IsType<OkObjectResult>(await Buy(db).Save(Invoice()));
        Assert.Empty(await db.AccountLedger.ToListAsync()); Assert.Null((await db.PurchaseInvoice.SingleAsync()).GLVoucherId);
        Assert.Equal(10, await db.Stock.SumAsync(s => s.Quantity));   // stock still comes in
    }

    [Fact] public async Task APaidPurchaseInvoice_PostsNothing_ThePassRecordsPayments()
    {
        using var db = Db(); Assert.IsType<OkObjectResult>(await Buy(db).Save(Invoice(mode: 1)));
        Assert.Empty(await db.AccountLedger.ToListAsync()); Assert.Empty(await db.PaymentVoucher.ToListAsync());
        Assert.Null((await db.PurchaseInvoice.SingleAsync()).GLVoucherId);
    }

    [Fact] public async Task AnOlderPostedPurchaseInvoice_KeepsItsSupplierCreditWhenEdited()
    {
        using var db = Db(); var buy = Buy(db, gl: false); Assert.IsType<OkObjectResult>(await buy.Save(Invoice()));
        var invoice = await db.PurchaseInvoice.SingleAsync();
        // What an invoice saved before the switch looks like.
        db.AccountLedger.Add(new AccountLedger { PartyId = 950, EntryDate = From.AddDays(1), TransactionType = TransactionTypes.PurchaseInvoice, ReferenceId = invoice.PurchaseId, Credit = 1200, BranchId = 1, CreatedDate = DateTime.Now });
        await db.SaveChangesAsync();
        var edit = Invoice(); edit.PurchaseId = invoice.PurchaseId; edit.Items[0].Quantity = 15;
        Assert.IsType<OkObjectResult>(await buy.Update(edit));
        Assert.Equal(1800, Assert.Single(await Rows(db, TransactionTypes.PurchaseInvoice)).Credit);
    }

    [Fact] public async Task TheStatement_ShowsTheInwardPassOnTheSupplierSide()
    {
        using var db = Db(); Assert.IsType<OkObjectResult>(await Gate(db).Save(Pass()));
        var statement = await new AccountService(db).GetPartyStatementAsync(950, null, null);
        var sheet = await new PartySheetService(db).RowsAsync(statement, supplier: true);
        Assert.Equal(15000, sheet.Sum(r => r.Credit)); Assert.Equal(0, sheet.Sum(r => r.Debit));
    }

    [Fact] public async Task PostToAccounts_ListsOldInwardPasses_AndWarnsAboutPostedPurchaseInvoices()
    {
        using var db = Db(); var c = Gate(db);
        Assert.IsType<OkObjectResult>(await Buy(db).Save(Invoice(price: 120)));
        var invoice = await db.PurchaseInvoice.SingleAsync();
        db.AccountLedger.Add(new AccountLedger { PartyId = 950, EntryDate = From.AddDays(1), TransactionType = TransactionTypes.PurchaseInvoice, ReferenceId = invoice.PurchaseId, Credit = 1200, BranchId = 1, CreatedDate = DateTime.Now });
        // Old passes, saved straight to the database so nothing posted.
        var covered = Pass(price: null); var noSupplier = Pass(partyId: null); noSupplier.PartyName = "Walk In";
        var outward = Pass(); outward.Direction = "Outward";
        db.GatePasses.AddRange(covered, noSupplier, outward); await db.SaveChangesAsync();
        var rows = JsonSerializer.SerializeToElement(((JsonResult)await c.MissingFromAccounts(From, "Inward")).Value).GetProperty("passes").EnumerateArray().ToList();
        Assert.Equal(2, rows.Count);
        var check = rows.Single(r => r.GetProperty("Id").GetInt32() == covered.Id);
        Assert.Equal("check", check.GetProperty("Status").GetString()); Assert.Contains("purchase invoice #" + invoice.PurchaseId, check.GetProperty("Note").GetString());
        Assert.Contains("No supplier", rows.Single(r => r.GetProperty("Id").GetInt32() == noSupplier.Id).GetProperty("Note").GetString());
        Assert.IsType<BadRequestObjectResult>(await c.PostToAccounts(new() { From = From, Direction = "Inward", Ids = [covered.Id, noSupplier.Id] }));
        Assert.IsType<OkObjectResult>(await c.PostToAccounts(new() { From = From, Direction = "Inward", Ids = [covered.Id] }));
        var row = Assert.Single(await Rows(db, TransactionTypes.GatePass)); Assert.Equal(12000, row.Credit); Assert.Equal(950, row.PartyId);
        Assert.Equal(120, (await db.GatePassLines.SingleAsync(l => l.GatePassId == covered.Id)).UnitPrice);
        Assert.IsType<BadRequestObjectResult>(await c.MissingFromAccounts(From, "Sideways"));
    }
}
