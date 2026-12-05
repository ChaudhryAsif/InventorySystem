using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using InventorySystem.Controllers;
using InventorySystem.Core.Models;
using InventorySystem.Core.Options;
using InventorySystem.Data;
using InventorySystem.Services.Services;
using InventorySystem.Core.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Options;
namespace InventorySystem.Tests;

// SuperAdmin "Post to accounts": Outward passes saved before accounts moved to the gate pass.
public class GatePassCatchUpTests
{
    private static readonly DateTime From = new(2026, 12, 1);

    private static ApplicationDbContext Db()
    {
        var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)).Options);
        db.Database.EnsureCreated();
        db.ItemCategory.AddRange(new ItemCategory { CategoryId = 5, CategoryName = "Hi Sun", GroupType = "FinishedGoods", IsActive = true }, new ItemCategory { CategoryId = 6, CategoryName = "Reels", GroupType = "RawMaterial", IsActive = true });
        db.Parties.AddRange(new Party { PartyId = 901, PartyName = "Plain Co", PartyType = "customer", Status = "active" });
        db.Items.AddRange(new Items { ItemID = 902, CategoryID = 5, ItemName = "Boxes", IsActive = true, StockUnit = "pcs", SalePrice = 150 },
            new Items { ItemID = 903, CategoryID = 6, ItemName = "Reel", IsActive = true, StockUnit = "kg", ItemType = "RawMaterial", SalePrice = 200 });
        db.SaveChanges(); return db;
    }
    private static GatePassController Gate(ApplicationDbContext db)
        => new(db, null, new LedgerPostingService(db, new AccountService(db)), Options.Create(new AccountingOptions { PostToGeneralLedger = true }))
        { ControllerContext = new() { HttpContext = new DefaultHttpContext { User = new(new ClaimsIdentity([new Claim(ClaimTypes.Name, "boss"), new Claim(ClaimTypes.Role, "SuperAdmin")], "QA")) } } };
    // Saved straight to the database, so nothing is posted: what an old pass looks like.
    private static async Task<GatePass> Old(ApplicationDbContext db, int? partyId = 901, int? groupId = null, decimal? price = 150, long? itemId = 902, string direction = "Outward", bool cancelled = false, DateTime? date = null, string name = "Plain Co")
    {
        var pass = new GatePass { Direction = direction, PartyId = partyId, GroupId = groupId, PartyName = name, BranchId = 1, PassDate = date ?? From.AddDays(1), IsCancelled = cancelled, Lines = [new() { SerialNo = 1, ItemId = itemId, Description = "Goods", Unit = "pcs", UnitPrice = price, TotalQuantity = 10 }] };
        db.GatePasses.Add(pass); await db.SaveChangesAsync(); return pass;
    }
    private static async Task OldInvoice(ApplicationDbContext db, int id, int? gatePassId, long itemId = 902)
    {
        db.SaleInvoice.Add(new SaleInvoice { SaleId = id, CustomerID = "901", BranchID = 1, GatePassId = gatePassId, SaleDate = From.AddDays(1), NetAmount = 1500 });
        db.SaleInvoiceBody.Add(new SaleInvoiceBody { SaleId = id, ItemId = (int)itemId, Quantity = 10, SalePrice = 150 });
        db.AccountLedger.Add(new AccountLedger { PartyId = 901, EntryDate = From.AddDays(1), TransactionType = TransactionTypes.SaleInvoice, ReferenceId = id, Debit = 1500, BranchId = 1, CreatedDate = DateTime.Now });
        await db.SaveChangesAsync();
    }
    private static async Task<List<JsonElement>> Missing(GatePassController c)
        => JsonSerializer.SerializeToElement(((JsonResult)await c.MissingFromAccounts(From)).Value).GetProperty("passes").EnumerateArray().ToList();
    private static JsonElement Of(List<JsonElement> rows, GatePass pass) => rows.Single(r => r.GetProperty("Id").GetInt32() == pass.Id);
    private static Task<IActionResult> Post(GatePassController c, params GatePass[] passes) => c.PostToAccounts(new() { From = From, Ids = passes.Select(p => p.Id).ToList() });
    private static Task<int> Rows(ApplicationDbContext db) => db.AccountLedger.CountAsync(l => l.TransactionType == TransactionTypes.GatePass);

    [Fact] public async Task TheList_HasOnlyLiveOutwardPassesFromTheDate_ThatAreNotInAccounts()
    {
        using var db = Db(); var c = Gate(db);
        var old = await Old(db); await Old(db, direction: "Inward"); await Old(db, cancelled: true); await Old(db, date: From.AddDays(-1));
        Assert.IsType<OkObjectResult>(await c.Save(new GatePass { Direction = "Outward", PartyId = 901, PartyName = "Plain Co", BranchId = 1, PassDate = From, Lines = [new() { Description = "Boxes", Unit = "pcs", UnitPrice = 5, TotalQuantity = 1 }] }));
        var row = (await Missing(c)).Single(); Assert.Equal(old.Id, row.GetProperty("Id").GetInt32()); Assert.Equal("ready", row.GetProperty("Status").GetString()); Assert.Equal(1500, row.GetProperty("Amount").GetDecimal());
    }

    [Fact] public async Task EachPass_SaysWhyItCannotBePosted_OrNeedsALook()
    {
        using var db = Db(); var c = Gate(db);
        var noCustomer = await Old(db, partyId: null, name: "Walk In"); var noPrice = await Old(db, price: null, itemId: null);
        var billed = await Old(db); await OldInvoice(db, 70, billed.Id);
        var maybe = await Old(db); await OldInvoice(db, 71, null);
        var rows = await Missing(c);
        Assert.Contains("No customer", Of(rows, noCustomer).GetProperty("Note").GetString());
        Assert.Contains("No price", Of(rows, noPrice).GetProperty("Note").GetString());
        Assert.Contains("sale invoice #70", Of(rows, billed).GetProperty("Note").GetString()); Assert.Equal("blocked", Of(rows, billed).GetProperty("Status").GetString());
        Assert.Equal("check", Of(rows, maybe).GetProperty("Status").GetString()); Assert.Contains("#71", Of(rows, maybe).GetProperty("Note").GetString());
        foreach (var blocked in new[] { noCustomer, noPrice, billed }) Assert.IsType<BadRequestObjectResult>(await Post(c, maybe, blocked));
        Assert.Equal(0, await Rows(db));
    }

    [Fact] public async Task TickedPasses_ArePostedOnce_OnThePassDate_WithTheVoucher()
    {
        using var db = Db(); var c = Gate(db);
        var priced = await Old(db); var unpriced = await Old(db, price: null); var left = await Old(db);
        Assert.IsType<OkObjectResult>(await Post(c, priced, unpriced));
        Assert.Equal(2, await Rows(db)); Assert.All(await db.AccountLedger.ToListAsync(), l => { Assert.Equal(901, l.PartyId); Assert.Equal(1500, l.Debit); Assert.Equal(From.AddDays(1), l.EntryDate); });
        Assert.All(await db.GatePasses.Where(g => g.Id != left.Id).ToListAsync(), g => Assert.NotNull(g.GLVoucherId));
        Assert.Equal(150, (await db.GatePassLines.SingleAsync(l => l.GatePassId == unpriced.Id)).UnitPrice);
        Assert.IsType<BadRequestObjectResult>(await Post(c, priced)); Assert.Equal(2, await Rows(db));
        Assert.Equal(left.Id, (await Missing(c)).Single().GetProperty("Id").GetInt32());
    }

    [Fact] public async Task APassToARawMaterialGroup_ReachesThatGroupsSupplierAccount()
    {
        using var db = Db(); var c = Gate(db);
        var old = await Old(db, partyId: null, groupId: 6, itemId: 903, price: 20, name: "Reels");
        Assert.Equal("ready", (await Missing(c)).Single().GetProperty("Status").GetString());
        Assert.IsType<OkObjectResult>(await Post(c, old));
        var account = await db.Parties.SingleAsync(p => p.PartyCode == "RAW-GROUP:6"); Assert.Equal("supplier", account.PartyType);
        Assert.Equal(account.PartyId, (await db.AccountLedger.SingleAsync()).PartyId);
        // A new pass saved to the same group uses the same account.
        Assert.IsType<OkObjectResult>(await c.Save(new GatePass { Direction = "Outward", GroupId = 6, PartyName = "Reels", BranchId = 1, PassDate = From, Lines = [new() { ItemId = 903, Description = "Reel", Unit = "kg", UnitPrice = 30, TotalQuantity = 2 }] }));
        Assert.Equal(1, await db.Parties.CountAsync(p => p.PartyCode == "RAW-GROUP:6")); Assert.Equal(2, await Rows(db));
        var statement = await new AccountService(db).GetPartyStatementAsync(account.PartyId, null, null);
        var sheet = await new PartySheetService(db).RowsAsync(statement, supplier: true);
        Assert.Equal(260, sheet.Sum(r => r.Debit));
    }

    [Fact] public void OnlyASuperAdmin_CanSeeOrUseIt()
    {
        foreach (var name in new[] { nameof(GatePassController.MissingFromAccounts), nameof(GatePassController.PostToAccounts) })
            Assert.Equal("SuperAdmin", typeof(GatePassController).GetMethod(name)!.GetCustomAttribute<AuthorizeAttribute>()!.Roles);
        var dir = new DirectoryInfo(AppContext.BaseDirectory); while (dir != null && !File.Exists(Path.Combine(dir.FullName, "InventorySystem", "Views", "GatePass", "Index.cshtml"))) dir = dir.Parent;
        var view = File.ReadAllText(Path.Combine(dir!.FullName, "InventorySystem", "Views", "GatePass", "Index.cshtml"));
        Assert.Contains("direction == \"Outward\" && User.IsInRole(\"SuperAdmin\")", view);
    }
}
