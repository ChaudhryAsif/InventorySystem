using System.Security.Claims;
using System.Text.Json;
using InventorySystem.Controllers;
using InventorySystem.Core.Models;
using InventorySystem.Core.Options;
using InventorySystem.Core.Services;
using InventorySystem.Data;
using InventorySystem.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
namespace InventorySystem.Tests;

// Sale invoices made from an Outward gate pass: the link, one live invoice per pass, short stock allowed, permission.
public class GatePassSaleTests
{
    private sealed record Fixture(ApplicationDbContext Db, AppUser Super, AppUser Limited);

    private static async Task<Fixture> Setup(decimal stock = 0)
    {
        var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)).Options);
        await db.Database.EnsureCreatedAsync();
        await DefaultMenuSeeder.ApplyAsync(db); await ClientWorkflowMenuSeeder.ApplyAsync(db); await AccountsFolderSeeder.ApplyAsync(db); await AccessPermissionSeeder.ApplyAsync(db);
        db.Parties.Add(new Party { PartyId = 900, PartyName = "Acme Traders", PartyType = "customer", Status = "active" });
        db.Parties.Add(new Party { PartyId = 901, PartyName = "Dup Name", PartyType = "customer", Status = "active" });
        db.Parties.Add(new Party { PartyId = 902, PartyName = "dup name", PartyType = "customer", Status = "active" });
        db.ItemCategory.Add(new ItemCategory { CategoryId = 1, CategoryName = "Cat", IsActive = true });
        db.Items.Add(new Items { ItemID = 900, ItemName = "Boxes", CategoryID = 1, IsActive = true, StockUnit = "pcs", SalePrice = 45 });
        db.Items.Add(new Items { ItemID = 901, ItemName = "Cartons", CategoryID = 1, IsActive = true, StockUnit = "pcs", SalePrice = 10 });
        if (stock > 0) db.Stock.Add(new Stock { ItemId = 900, BranchId = 1, Quantity = stock });
        var super = new AppUser { Username = "boss", FullName = "Boss", IsActive = true, BranchIds = "1", CreatedAt = DateTime.UtcNow, PasswordHash = "x", Role = "" };
        var limited = new AppUser { Username = "clerk", FullName = "Clerk", IsActive = true, BranchIds = "1", CreatedAt = DateTime.UtcNow, PasswordHash = "x", Role = "" };
        var superRole = new Role { Name = "SuperAdmin", Description = "x", IsActive = true, CreatedAt = DateTime.UtcNow };
        var clerkRole = new Role { Name = "Clerk", Description = "x", IsActive = true, CreatedAt = DateTime.UtcNow };
        db.AppUsers.AddRange(super, limited); db.Roles.AddRange(superRole, clerkRole); await db.SaveChangesAsync();
        db.UserRoles.Add(new() { UserId = super.Id, RoleId = superRole.Id, AssignedAt = DateTime.UtcNow });
        db.UserRoles.Add(new() { UserId = limited.Id, RoleId = clerkRole.Id, AssignedAt = DateTime.UtcNow });
        foreach (var code in new[] { "Sale.View", "Sale.Create", "Sale.Edit", "Sale.EditSaved" })
            db.RolePermissions.Add(new() { RoleId = clerkRole.Id, PermissionId = (await db.Permissions.SingleAsync(p => p.Code == code)).Id, CreatedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
        return new Fixture(db, super, limited);
    }

    private static SaleController Sale(ApplicationDbContext db, AppUser user, string role)
    {
        var http = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddSingleton<IPermissionService>(new PermissionService(db)).BuildServiceProvider(),
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()), new Claim(ClaimTypes.Name, user.Username), new Claim(ClaimTypes.Role, role)], "Test"))
        };
        http.Request.Headers["X-Operation-Reason"] = "Test cancellation";
        return new SaleController(db, new LedgerPostingService(db, new AccountService(db)), Options.Create(new AccountingOptions()), new StockService(db)) { ControllerContext = new() { HttpContext = http } };
    }
    private static SaleController AsBoss(Fixture f) => Sale(f.Db, f.Super, "SuperAdmin");
    private static SaleController AsClerk(Fixture f) => Sale(f.Db, f.Limited, "Clerk");

    private static async Task<GatePass> AddPass(ApplicationDbContext db, string direction = "Outward", bool cancelled = false, string party = "Acme Traders", long? itemId = 900, decimal qty = 40, decimal? price = null, int? partyId = 900, int? groupId = null)
    {
        var pass = new GatePass { Direction = direction, PartyName = party, PartyId = partyId, GroupId = groupId, IsCancelled = cancelled, BranchId = 1, CreatedUtc = DateTime.UtcNow, Lines = [new() { ItemId = itemId, Description = "Boxes", TotalQuantity = qty, Unit = "pcs", UnitPrice = price, SerialNo = 1 }] };
        db.GatePasses.Add(pass); await db.SaveChangesAsync(); return pass;
    }
    private static SaleInvoiceViewModel Invoice(int? passId, decimal qty = 40, int? order = null, string customer = "900") => new()
    {
        CustomerID = customer, BranchID = 1, PaymentMode = 0, SaleDate = DateTime.Today, GatePassId = passId, ProductionOrderId = order,
        Items = [new() { ItemId = 900, Desc = "Boxes", Quantity = qty, SalePrice = 45 }]
    };
    private static JsonElement Data(IActionResult result) => JsonSerializer.SerializeToElement(result switch { ObjectResult o => o.Value, JsonResult j => j.Value, _ => throw new Exception("Unexpected result " + result.GetType().Name) });
    private static bool Ok(IActionResult r) => r is not BadRequestObjectResult && Data(r).GetProperty("success").GetBoolean();
    private static string Message(IActionResult r) => Data(r).TryGetProperty("message", out var m) ? m.GetString() ?? "" : "";
    private static async Task<decimal> StockOf(ApplicationDbContext db, long item = 900) => await db.Stock.Where(s => s.ItemId == item && s.BranchId == 1).Select(s => s.Quantity).FirstOrDefaultAsync();

    // ---- short stock ----
    [Fact] public async Task ASaleFromAGatePass_IsSavedEvenWithNoStock_AndStockGoesNegative()
    {
        var f = await Setup(0); var pass = await AddPass(f.Db); var c = AsBoss(f);
        var r = await c.Save(Invoice(pass.Id, 40)); Assert.True(Ok(r), Message(r));
        var sale = await f.Db.SaleInvoice.SingleAsync(); Assert.Equal(pass.Id, sale.GatePassId);
        Assert.Equal(-40, await StockOf(f.Db));
    }

    [Fact] public async Task ANormalSale_AlsoMayTakeStockBelowZero()
    {
        var f = await Setup(10); var c = AsBoss(f);
        var r = await c.Save(Invoice(null, 40)); Assert.True(Ok(r), Message(r));
        Assert.Null((await f.Db.SaleInvoice.SingleAsync()).GatePassId); Assert.Equal(-30, await StockOf(f.Db));
    }

    [Fact] public async Task ASaleFromAGatePass_WithSomeStock_TakesItBelowZero()
    {
        var f = await Setup(15); var pass = await AddPass(f.Db); var c = AsBoss(f);
        Assert.True(Ok(await c.Save(Invoice(pass.Id, 40)))); Assert.Equal(-25, await StockOf(f.Db));
    }

    [Fact] public async Task CancellingTheInvoice_PutsTheStockBack_AndFreesThePass()
    {
        var f = await Setup(0); var pass = await AddPass(f.Db); var c = AsBoss(f);
        Assert.True(Ok(await c.Save(Invoice(pass.Id, 40)))); var id = (await f.Db.SaleInvoice.SingleAsync()).SaleId;
        Assert.True(Ok(await c.Delete(id))); Assert.Equal(0, await StockOf(f.Db));
        var again = await c.Save(Invoice(pass.Id, 40)); Assert.True(Ok(again), Message(again));
        Assert.Equal(2, await f.Db.SaleInvoice.IgnoreQueryFilters().CountAsync(s => s.GatePassId == pass.Id));
    }

    // ---- no limit on invoices per pass or passes per invoice ----
    [Fact] public async Task APassCanBeInvoicedMoreThanOnce_AndThePickerStillOffersIt()
    {
        var f = await Setup(0); var pass = await AddPass(f.Db); var c = AsBoss(f);
        Assert.True(Ok(await c.Save(Invoice(pass.Id, 10))));
        var second = await c.Save(Invoice(pass.Id, 10)); Assert.True(Ok(second), Message(second));
        Assert.Equal(2, await f.Db.SaleInvoice.CountAsync()); Assert.Equal(-20, await StockOf(f.Db));
        var offered = Data(await c.GetGatePasses("900")).GetProperty("passes").EnumerateArray().Single(); Assert.Equal(2, offered.GetProperty("invoiceCount").GetInt32());
    }

    [Fact] public async Task OneInvoiceCanUseSeveralPasses_OfThatCustomerOnly()
    {
        var f = await Setup(0); var a = await AddPass(f.Db); var b = await AddPass(f.Db); var foreign = await AddPass(f.Db, party: "Dup Name", partyId: 901); var c = AsBoss(f);
        var model = Invoice(null, 80); model.GatePassIds = [a.Id, b.Id];
        var r = await c.Save(model); Assert.True(Ok(r), Message(r));
        var sale = await f.Db.SaleInvoice.SingleAsync(); Assert.Equal(a.Id, sale.GatePassId);
        Assert.Equal(new[] { a.Id, b.Id }, await f.Db.SaleInvoiceGatePasses.Where(l => l.SaleId == sale.SaleId).OrderBy(l => l.GatePassId).Select(l => l.GatePassId).ToListAsync());
        var loaded = Data(c.GetSaleById(sale.SaleId)).GetProperty("GatePasses"); Assert.Equal(2, loaded.GetArrayLength());
        var shown = Data(c.GetSales(null, null, null)).GetProperty("data")[0].GetProperty("GatePassNumber").GetString(); Assert.Contains("OGP-" + a.Id.ToString("D6"), shown); Assert.Contains("OGP-" + b.Id.ToString("D6"), shown);
        var mixed = Invoice(null, 5); mixed.GatePassIds = [a.Id, foreign.Id]; var bad = await c.Save(mixed); Assert.False(Ok(bad)); Assert.Contains("different customer", Message(bad));
        Assert.Equal(1, await f.Db.SaleInvoice.CountAsync());
        var edit = Invoice(null, 80); edit.SaleId = sale.SaleId; edit.GatePassIds = [b.Id]; Assert.True(Ok(await c.Update(edit)));
        Assert.Equal(new[] { b.Id }, await f.Db.SaleInvoiceGatePasses.Where(l => l.SaleId == sale.SaleId).Select(l => l.GatePassId).ToListAsync());
    }

    [Fact] public async Task ACancelledOrMissingPass_CannotBeInvoiced()
    {
        var f = await Setup(0); var c = AsBoss(f);
        var cancelled = await AddPass(f.Db, cancelled: true);
        Assert.Contains("cancelled", Message(await c.Save(Invoice(cancelled.Id, 5)))); Assert.Contains("not found", Message(await c.Save(Invoice(99999, 5))));
        Assert.Empty(await f.Db.SaleInvoice.ToListAsync()); Assert.Equal(0, await StockOf(f.Db));
    }

    // ---- Inward invoices: no stock, no accounts, not a sale; the gate pass is optional ----
    private static SaleInvoiceViewModel Inward(int? passId, decimal qty = 40, string customer = "900") { var m = Invoice(passId, qty, customer: customer); m.IsInward = true; return m; }

    [Theory]
    [InlineData("Outward")]
    [InlineData("Inward")]
    public async Task PeriodPickerTotalsPassesAndSubtractsOnlyActiveLinkedInvoiceQuantities(string direction)
    {
        var f = await Setup();
        var start = new DateTime(2026, 12, 1);
        var before = await AddPass(f.Db, direction, qty: 10);
        var first = await AddPass(f.Db, direction, qty: 30);
        var last = await AddPass(f.Db, direction, qty: 40);
        before.PassDate = start.AddDays(-1);
        first.PassDate = start;
        last.PassDate = start.AddDays(1).AddHours(18);
        (await AddPass(f.Db, direction, cancelled: true)).PassDate = start;
        (await AddPass(f.Db, direction == "Inward" ? "Outward" : "Inward")).PassDate = start;
        (await AddPass(f.Db, direction, party: "Dup Name", partyId: 901)).PassDate = start;
        await f.Db.SaveChangesAsync();

        var controller = AsBoss(f);
        var invoice = direction == "Inward" ? Inward(before.Id, 25) : Invoice(before.Id, 25);
        invoice.GatePassIds = [before.Id, first.Id];
        var saved = await controller.Save(invoice);
        Assert.True(Ok(saved), Message(saved));
        var id = (await f.Db.SaleInvoice.SingleAsync()).SaleId;

        async Task<decimal> Quantity(bool remaining, int? editId = null)
        {
            var result = await controller.GetGatePassItemQuantities("900", start, start.AddDays(1), direction, remaining, editId);
            return Data(result).GetProperty("items").EnumerateArray().Single().GetProperty("quantity").GetDecimal();
        }

        Assert.Equal(70m, await Quantity(false));
        Assert.Equal(55m, await Quantity(true));
        Assert.Equal(70m, await Quantity(true, id));
        Assert.True(Ok(await controller.Delete(id)));
        Assert.Equal(70m, await Quantity(true));
    }

    private static async Task<JsonElement> PeriodItem(SaleController c, string direction, DateTime from, DateTime to, bool remaining = true, int? editId = null)
        => Data(await c.GetGatePassItemQuantities("900", from, to, direction, remaining, editId)).GetProperty("items").EnumerateArray().Single();

    [Fact] public async Task PeriodPicker_PricesFromTheGatePasses_NotTheItemList()
    {
        var f = await Setup(); var start = new DateTime(2026, 12, 1);
        (await AddPass(f.Db, qty: 30, price: 100)).PassDate = start;
        (await AddPass(f.Db, qty: 10, price: null)).PassDate = start.AddDays(1);   // no price: item sale price 45, as on save
        await f.Db.SaveChangesAsync();
        var item = await PeriodItem(AsBoss(f), "Outward", start, start.AddDays(1), remaining: false);
        Assert.Equal(40m, item.GetProperty("quantity").GetDecimal());
        Assert.Equal(3450m, item.GetProperty("value").GetDecimal());   // 30 x 100 + 10 x 45
        Assert.Equal(100m, item.GetProperty("passes")[0].GetProperty("price").GetDecimal());
    }

    [Theory][InlineData("Outward")][InlineData("Inward")]
    public async Task PeriodPicker_TakesOffInvoicesWithoutAGatePass_OnlyFromEarlierPasses(string direction)
    {
        var f = await Setup(1000); var c = AsBoss(f); var start = new DateTime(2026, 12, 1);
        (await AddPass(f.Db, direction, qty: 30, price: 50)).PassDate = start;
        (await AddPass(f.Db, direction, qty: 40, price: 60)).PassDate = start.AddDays(2);
        await f.Db.SaveChangesAsync();
        async Task<int> Bill(DateTime date, decimal qty)
        {
            var m = direction == "Inward" ? Inward(null, qty) : Invoice(null, qty); m.SaleDate = date;
            var r = await c.Save(m); Assert.True(Ok(r), Message(r));
            return await f.Db.SaleInvoice.MaxAsync(s => s.SaleId);
        }
        await Bill(start.AddDays(-5), 25);   // before any pass: uses nothing
        Assert.Equal(70m, (await PeriodItem(c, direction, start, start.AddDays(2))).GetProperty("quantity").GetDecimal());
        var mid = await Bill(start.AddDays(1), 50);   // only the first pass is dated before it
        var item = await PeriodItem(c, direction, start, start.AddDays(2));
        Assert.Equal(40m, item.GetProperty("quantity").GetDecimal()); Assert.Equal(2400m, item.GetProperty("value").GetDecimal());
        await Bill(start.AddDays(3), 15);
        Assert.Equal(25m, (await PeriodItem(c, direction, start, start.AddDays(2))).GetProperty("quantity").GetDecimal());
        Assert.Equal(55m, (await PeriodItem(c, direction, start, start.AddDays(2), editId: mid)).GetProperty("quantity").GetDecimal());   // editing that invoice: its own quantity is not taken off
        Assert.Equal(70m, (await PeriodItem(c, direction, start, start.AddDays(2), remaining: false)).GetProperty("quantity").GetDecimal());
    }

    [Fact] public void PeriodPicker_DefaultsToUninvoicedQuantities()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory); while (dir != null && !File.Exists(Path.Combine(dir.FullName, "InventorySystem", "Views", "Sale", "Index.cshtml"))) dir = dir.Parent;
        var view = File.ReadAllText(Path.Combine(dir!.FullName, "InventorySystem", "Views", "Sale", "Index.cshtml"));
        Assert.True(view.IndexOf("value=\"uninvoiced\"") < view.IndexOf("value=\"all\">All gate pass"));
    }

    private static async Task AddInwardParties(ApplicationDbContext db)
    {
        db.Parties.Add(new Party { PartyId = 950, PartyName = "Reel Supplier", PartyType = "supplier", Status = "active" });
        db.ItemCategory.Add(new ItemCategory { CategoryId = 20, CategoryName = "Reels", GroupType = "RawMaterial", IsActive = true });
        db.Items.Add(new Items { ItemID = 950, ItemName = "Kraft reel", CategoryID = 20, IsActive = true, StockUnit = "kg", ItemType = "RawMaterial", SalePrice = 200 });
        await db.SaveChangesAsync();
    }

    [Fact] public async Task AnInwardInvoice_ChangesNoStockOrAccounts_OnSaveEditAndCancel()
    {
        var f = await Setup(100); var inward = await AddPass(f.Db, "Inward"); var c = AsBoss(f);
        var r = await c.Save(Inward(inward.Id, 40)); Assert.True(Ok(r), Message(r));
        var sale = await f.Db.SaleInvoice.SingleAsync(); Assert.True(sale.IsInward); Assert.Equal(100, await StockOf(f.Db));
        var edit = Inward(inward.Id, 25); edit.SaleId = sale.SaleId; var e = await c.Update(edit); Assert.True(Ok(e), Message(e));
        Assert.Equal(100, await StockOf(f.Db));
        Assert.True(Ok(await c.Delete(sale.SaleId))); Assert.Equal(100, await StockOf(f.Db));
        Assert.Empty(await f.Db.AccountLedger.ToListAsync()); Assert.Empty(await f.Db.GeneralLedger.ToListAsync());
    }

    [Theory] [InlineData("950", "Reel Supplier")] [InlineData("group:20", "Reels")] [InlineData("name:Walk In Mills", "Walk In Mills")]
    public async Task AnInwardInvoice_NeedsNoGatePass_ForASupplierGroupOrTypedName(string key, string name)
    {
        var f = await Setup(100); await AddInwardParties(f.Db); var c = AsBoss(f);
        var model = Inward(null, 5, key); model.Items = [new() { ItemId = 950, Desc = "Kraft reel", Quantity = 5.5m, SalePrice = 150 }];
        var r = await c.Save(model); Assert.True(Ok(r), Message(r));
        var sale = await f.Db.SaleInvoice.SingleAsync(); Assert.True(sale.IsInward); Assert.Null(sale.GatePassId); Assert.Equal(name, sale.InwardPartyName);
        Assert.Equal(0, await StockOf(f.Db, 950)); Assert.Empty(await f.Db.AccountLedger.ToListAsync());
        var loaded = Data(c.GetSaleById(sale.SaleId)); Assert.True(loaded.GetProperty("IsInward").GetBoolean()); Assert.Equal(key, loaded.GetProperty("CustomerID").GetString()); Assert.Equal(name, loaded.GetProperty("CustomerName").GetString());
        var edit = Inward(null, 5, key); edit.SaleId = sale.SaleId; edit.Items = model.Items; var e = await c.Update(edit); Assert.True(Ok(e), Message(e));
        var row = Data(c.GetSales(name, null, null)).GetProperty("data").EnumerateArray().Single(); Assert.Equal(name, row.GetProperty("CustomerName").GetString()); Assert.True(row.GetProperty("IsInward").GetBoolean());
        var filter = Data(c.GetSaleFilterOptions()).GetProperty("customers").EnumerateArray().Single(); Assert.Equal(key, filter.GetProperty("id").GetString());
        Assert.Single(Data(c.GetSales(null, null, null, customerId: key)).GetProperty("data").EnumerateArray());
    }

    [Fact] public async Task TheInwardPartyList_HasSuppliersRawGroupsAndEveryoneNamedOnAnInwardPass()
    {
        var f = await Setup(0); await AddInwardParties(f.Db); var c = AsBoss(f);
        await AddPass(f.Db, "Inward"); await AddPass(f.Db, "Inward", party: "Walk In Mills", partyId: null); await AddPass(f.Db, "Inward", party: "Reels", partyId: null, groupId: 20);
        await AddPass(f.Db, party: "Dup Name", partyId: 901); await AddPass(f.Db, "Inward", cancelled: true, party: "Gone", partyId: null);
        var keys = Data(await c.GetInwardParties()).GetProperty("customers").EnumerateArray().Select(p => p.GetProperty("partyId").GetString()!).OrderBy(k => k).ToList();
        Assert.Equal(new[] { "900", "950", "group:20", "name:Walk In Mills" }.OrderBy(k => k), keys);
    }

    // A purchase from a raw material group creates a supplier account with the same name.
    [Fact] public async Task EachInwardParty_IsListedOnce_EvenWhenItsGroupHasAnAccount()
    {
        var f = await Setup(100); await AddInwardParties(f.Db);
        f.Db.ItemCategory.Add(new ItemCategory { CategoryId = 21, CategoryName = "Besco", GroupType = "RawMaterial", IsActive = true });
        f.Db.ItemCategory.Add(new ItemCategory { CategoryId = 30, CategoryName = "Acme Group", GroupType = "FinishedGoods", IsActive = true });
        f.Db.Parties.Add(new Party { PartyId = 960, PartyCode = "RAW-GROUP:20", PartyName = "Reels", PartyType = "supplier", Status = "active" });
        f.Db.Parties.Add(new Party { PartyId = 961, PartyName = " besco ", PartyType = "supplier", Status = "active" });
        f.Db.Parties.Add(new Party { PartyId = 962, PartyCode = "FG-GROUP:30", PartyName = "Acme Group", PartyType = "customer", Status = "active" });
        await f.Db.SaveChangesAsync(); var c = AsBoss(f);
        var onAccount = await AddPass(f.Db, "Inward", party: "Reels", partyId: 960, itemId: 950); var onGroup = await AddPass(f.Db, "Inward", party: "Reels", partyId: null, groupId: 20, itemId: 950);
        await AddPass(f.Db, "Inward", party: "Acme Group", partyId: 962); await AddPass(f.Db, "Inward", party: "Acme Group", partyId: null, groupId: 30);
        var list = Data(await c.GetInwardParties()).GetProperty("customers").EnumerateArray().ToList();
        Assert.Equal(new[] { "950", "group:20", "group:21", "group:30" }, list.Select(p => p.GetProperty("partyId").GetString()!).OrderBy(k => k));
        Assert.Equal(list.Count, list.Select(p => p.GetProperty("partyName").GetString()!.Trim().ToLowerInvariant()).Distinct().Count());
        var passes = Data(await c.GetGatePasses("group:20", invoiceType: "Inward")).GetProperty("passes").EnumerateArray().Select(p => p.GetProperty("id").GetInt32());
        Assert.Equal(new[] { onGroup.Id, onAccount.Id }, passes);
    }

    // Invoices saved on the account row before it was hidden open under the group.
    [Fact] public async Task AnInwardInvoiceSavedOnAGroupAccount_OpensAsTheGroup_AndFiltersAsOneParty()
    {
        var f = await Setup(100); await AddInwardParties(f.Db);
        f.Db.Parties.Add(new Party { PartyId = 960, PartyCode = "RAW-GROUP:20", PartyName = "Reels", PartyType = "supplier", Status = "active" });
        f.Db.SaleInvoice.Add(new SaleInvoice { SaleId = 500, CustomerID = "960", InwardPartyName = "Reels", IsInward = true, BranchID = 1, SaleDate = DateTime.Today, NetAmount = 5 });
        await f.Db.SaveChangesAsync(); var c = AsBoss(f);
        var model = Inward(null, 5, "group:20"); model.Items = [new() { ItemId = 950, Desc = "Kraft reel", Quantity = 1, SalePrice = 150 }];
        Assert.True(Ok(await c.Save(model)));
        Assert.Equal("group:20", Data(c.GetSaleById(500)).GetProperty("CustomerID").GetString());
        var only = Data(c.GetSaleFilterOptions()).GetProperty("customers").EnumerateArray().Single().GetProperty("id").GetString();
        Assert.Equal(2, Data(c.GetSales(null, null, null, customerId: only)).GetProperty("totalCount").GetInt32());
        Assert.Equal(2, Data(c.GetSales(null, null, null, customerId: "group:20")).GetProperty("totalCount").GetInt32());
        var edit = Inward(null, 5, "group:20"); edit.SaleId = 500; edit.Items = model.Items; var r = await c.Update(edit); Assert.True(Ok(r), Message(r));
        Assert.Equal("group:20", (await f.Db.SaleInvoice.SingleAsync(s => s.SaleId == 500)).CustomerID);
    }

    [Fact] public async Task InwardItemsAndPasses_FollowTheChosenParty()
    {
        var f = await Setup(0); await AddInwardParties(f.Db); var c = AsBoss(f);
        f.Db.PurchaseInvoice.Add(new PurchaseInvoice { PurchaseId = 1, VendorID = "950", BranchID = 1, PurchaseDate = DateTime.Today });
        f.Db.PurchaseInvoiceBody.Add(new PurchaseInvoiceBody { PurchaseId = 1, Itemid = 950, Quantity = 1, PurPrice = 140 }); await f.Db.SaveChangesAsync();
        var mine = await AddPass(f.Db, "Inward", party: "Reel Supplier", partyId: 950, itemId: 950, price: 132); var noPrice = await AddPass(f.Db, "Inward", party: "Reel Supplier", partyId: 950, itemId: 950);
        await AddPass(f.Db, party: "Reel Supplier", partyId: 950); await AddPass(f.Db, "Inward");
        var passes = Data(await c.GetGatePasses("950", invoiceType: "Inward")).GetProperty("passes").EnumerateArray().ToList();
        Assert.Equal(new[] { noPrice.Id, mine.Id }, passes.Select(p => p.GetProperty("id").GetInt32()));
        Assert.Equal(140, passes[0].GetProperty("lines")[0].GetProperty("price").GetDecimal());   // no price on the pass: last purchase price
        Assert.Equal(132, passes[1].GetProperty("lines")[0].GetProperty("price").GetDecimal());
        var items = Data(await c.GetItemOptions("950", invoiceType: "Inward")).GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(140, items.Single(i => i.GetProperty("itemID").GetInt64() == 950).GetProperty("salePrice").GetDecimal());   // a supplier is offered raw materials
        Assert.Equal(950, Data(await c.GetItemOptions("group:20", invoiceType: "Inward")).GetProperty("items").EnumerateArray().Single().GetProperty("itemID").GetInt64());
        Assert.IsType<BadRequestObjectResult>(await c.GetItemOptions("950"));   // a supplier is not an Outward customer
    }

    [Fact] public async Task AnInwardInvoice_IsMarkedInTheList_AndLeftOutOfSalesTotals()
    {
        var f = await Setup(100); var inward = await AddPass(f.Db, "Inward"); var outward = await AddPass(f.Db); var c = AsBoss(f);
        Assert.True(Ok(await c.Save(Inward(inward.Id, 40)))); Assert.True(Ok(await c.Save(Invoice(outward.Id, 10)))); Assert.True(Ok(await c.Save(Invoice(null, 2))));
        var list = Data(c.GetSales(null, null, null));
        Assert.Equal(3, list.GetProperty("totalCount").GetInt32()); Assert.Equal(12 * 45, list.GetProperty("totalNet").GetDecimal());
        var marked = list.GetProperty("data").EnumerateArray().Single(x => x.GetProperty("IsInward").GetBoolean());
        Assert.Equal("IGP-" + inward.Id.ToString("D6"), marked.GetProperty("GatePassNumber").GetString());
        Assert.Equal(2, await f.Db.SaleInvoice.Counted().CountAsync());
    }

    [Fact] public async Task AGatePass_MustMatchTheInvoiceType()
    {
        var f = await Setup(100); var inward = await AddPass(f.Db, "Inward"); var outward = await AddPass(f.Db); var c = AsBoss(f);
        var mixed = Invoice(null, 5); mixed.GatePassIds = [outward.Id, inward.Id];
        var r = await c.Save(mixed); Assert.False(Ok(r)); Assert.Contains("Outward gate pass", Message(r));
        var wrong = await c.Save(Inward(outward.Id, 5)); Assert.False(Ok(wrong)); Assert.Contains("Inward gate pass", Message(wrong));
        Assert.Empty(await f.Db.SaleInvoice.ToListAsync()); Assert.Equal(100, await StockOf(f.Db));
    }

    [Fact] public async Task TheTypeOfASavedInvoice_CannotChange()
    {
        var f = await Setup(100); var c = AsBoss(f);
        Assert.True(Ok(await c.Save(Invoice(null, 10)))); var id = (await f.Db.SaleInvoice.SingleAsync()).SaleId;
        var edit = Inward(null, 10); edit.SaleId = id; var r = await c.Update(edit);
        Assert.False(Ok(r)); Assert.Contains("type cannot be changed", Message(r)); Assert.Equal(90, await StockOf(f.Db)); Assert.False((await f.Db.SaleInvoice.SingleAsync()).IsInward);
    }

    [Fact] public async Task AnInwardInvoice_CannotBeReturned()
    {
        var f = await Setup(100); var c = AsBoss(f);
        Assert.True(Ok(await c.Save(Inward(null, 10)))); var id = (await f.Db.SaleInvoice.SingleAsync()).SaleId;
        var back = new SaleReturnViewModel { CustomerID = "900", BranchID = 1, PaymentMode = 0, ReturnDate = DateTime.Today, OriginalSaleId = id, Items = [new() { ItemId = 900, Quantity = 1, SalePrice = 45 }] };
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => InvoiceValidation.Validate(f.Db, back));
        Assert.Contains("Inward invoice", error.Message);
    }

    [Fact] public async Task EditingAnOutwardInvoice_MayPickTheCustomerGroupAgain()
    {
        var f = await Setup(100); f.Db.ItemCategory.Add(new ItemCategory { CategoryId = 7, CategoryName = "Hi Sun", GroupType = "FinishedGoods", IsActive = true });
        f.Db.Items.Add(new Items { ItemID = 970, ItemName = "Hi Sun box", CategoryID = 7, IsActive = true, StockUnit = "pcs", ItemType = "FinishedGoods" }); await f.Db.SaveChangesAsync();
        SaleInvoiceViewModel Model() { var m = Invoice(null, 5, customer: "group:7"); m.Items = [new() { ItemId = 970, Desc = "Hi Sun box", Quantity = 5, SalePrice = 10 }]; return m; }
        var c = AsBoss(f); var saved = await c.Save(Model()); Assert.True(Ok(saved), Message(saved));
        var edit = Model(); edit.SaleId = (await f.Db.SaleInvoice.SingleAsync()).SaleId; var r = await c.Update(edit); Assert.True(Ok(r), Message(r));
    }

    [Fact] public void AGatePass_LeavesTheInvoiceWithItsRows_NotThroughASeparateButton()
    {
        Assert.DoesNotContain("Remove gate pass", Source(Path.Combine("Views", "Sale", "Index.cshtml")));
        var js = Source(Path.Combine("wwwroot", "js", "saleinvoice.js")); Assert.DoesNotContain("unlinkGatePass", js); Assert.Contains("dropUnusedPasses();", js);
    }

    [Fact] public void TheSaleScreen_HasTheTypeChoice_AndShowsNoIdColumnInItsPopups()
    {
        var view = Source(Path.Combine("Views", "Sale", "Index.cshtml"));
        Assert.Contains("value=\"Outward\"", view); Assert.Contains("value=\"Inward\"", view); Assert.DoesNotContain(">ID</th>", view); Assert.DoesNotContain(">Item ID</th>", view);
        var js = Source(Path.Combine("wwwroot", "js", "saleinvoice.js")); Assert.Contains("/Sale/GetInwardParties", js); Assert.Contains("IsInward", js); Assert.DoesNotContain("printing only", js);
        foreach (var page in new[] { "Purchase", "PurchaseReturn", "SaleReturn" }) { var other = Source(Path.Combine("Views", page, "Index.cshtml")); Assert.DoesNotContain(">ID</th>", other); Assert.DoesNotContain(">Item ID</th>", other); }
        foreach (var script in new[] { "saleinvoice.js", "salereturn.js", "purchasereturn.js", "purchaseinvoice.js", "costsheet.js" })
        {
            var text = Source(Path.Combine("wwwroot", "js", script));
            Assert.DoesNotContain("<td>${item.itemId}</td>", text); Assert.DoesNotContain("<td>${item.itemID}</td>", text); Assert.DoesNotContain("partyId}</td>", text); Assert.DoesNotContain("groupId}</td>", text);
        }
    }

    [Fact] public async Task ProductionOrderAndGatePass_CannotBeCombined()
    {
        var f = await Setup(0); var pass = await AddPass(f.Db); var c = AsBoss(f);
        var r = await c.Save(Invoice(pass.Id, 5, order: 1)); Assert.False(Ok(r)); Assert.Contains("not both", Message(r)); Assert.Empty(await f.Db.SaleInvoice.ToListAsync());
    }

    // ---- permission ----
    [Fact] public async Task WithoutGatePassView_TheListAndTheLinkAreRefused()
    {
        var f = await Setup(0); var pass = await AddPass(f.Db); var c = AsClerk(f);
        Assert.IsType<ForbidResult>(await c.GetGatePasses("900"));
        var r = await c.Save(Invoice(pass.Id, 5)); Assert.False(Ok(r)); Assert.Contains("permission", Message(r));
        Assert.Empty(await f.Db.SaleInvoice.ToListAsync());
    }

    [Fact] public async Task WithGatePassView_TheClerkCanUseAPass()
    {
        var f = await Setup(0); var pass = await AddPass(f.Db);
        var clerkRole = await f.Db.Roles.SingleAsync(r => r.Name == "Clerk");
        f.Db.RolePermissions.Add(new() { RoleId = clerkRole.Id, PermissionId = (await f.Db.Permissions.SingleAsync(p => p.Code == "GatePass.View")).Id, CreatedAt = DateTime.UtcNow }); await f.Db.SaveChangesAsync();
        var c = AsClerk(f); Assert.IsType<JsonResult>(await c.GetGatePasses("900")); Assert.True(Ok(await c.Save(Invoice(pass.Id, 5))));
    }

    [Fact] public async Task ANormalSale_NeedsNoGatePassPermission()
    {
        var f = await Setup(50); var c = AsClerk(f); Assert.True(Ok(await c.Save(Invoice(null, 5)))); Assert.Equal(45, await StockOf(f.Db));
    }

    // ---- edit ----
    [Fact] public async Task EditingKeepsTheLink_AndShortStockStillWorks_AndStockStaysRight()
    {
        var f = await Setup(0); var pass = await AddPass(f.Db); var c = AsBoss(f);
        Assert.True(Ok(await c.Save(Invoice(pass.Id, 40)))); var sale = await f.Db.SaleInvoice.SingleAsync();
        var edit = Invoice(pass.Id, 60); edit.SaleId = sale.SaleId;
        var r = await c.Update(edit); Assert.True(Ok(r), Message(r));
        Assert.Equal(pass.Id, (await f.Db.SaleInvoice.SingleAsync()).GatePassId); Assert.Equal(-60, await StockOf(f.Db));
    }

    [Fact] public async Task ARestrictedUser_CanStillEditAnInvoiceThatAlreadyHasThePass()
    {
        var f = await Setup(0); var pass = await AddPass(f.Db); Assert.True(Ok(await AsBoss(f).Save(Invoice(pass.Id, 40))));
        var edit = Invoice(pass.Id, 30); edit.SaleId = (await f.Db.SaleInvoice.SingleAsync()).SaleId;
        var r = await AsClerk(f).Update(edit); Assert.True(Ok(r), Message(r)); Assert.Equal(-30, await StockOf(f.Db));
    }

    [Fact] public async Task AnInvoice_CanBeEditedEvenIfItsPassWasCancelledLater()
    {
        var f = await Setup(0); var pass = await AddPass(f.Db); var c = AsBoss(f); Assert.True(Ok(await c.Save(Invoice(pass.Id, 40))));
        pass.IsCancelled = true; await f.Db.SaveChangesAsync();
        var edit = Invoice(pass.Id, 20); edit.SaleId = (await f.Db.SaleInvoice.SingleAsync()).SaleId;
        Assert.True(Ok(await c.Update(edit)));
    }

    [Fact] public async Task EditingMayMoveAnInvoiceOntoAPassAnotherInvoiceAlreadyUsed()
    {
        var f = await Setup(0); var a = await AddPass(f.Db); var b = await AddPass(f.Db); var c = AsBoss(f);
        Assert.True(Ok(await c.Save(Invoice(a.Id, 10)))); Assert.True(Ok(await c.Save(Invoice(b.Id, 10))));
        var second = await f.Db.SaleInvoice.OrderBy(s => s.SaleId).LastAsync(); var edit = Invoice(a.Id, 10); edit.SaleId = second.SaleId;
        var r = await c.Update(edit); Assert.True(Ok(r), Message(r));   // stock is already below zero here; editing must still work
        Assert.Equal(a.Id, (await f.Db.SaleInvoice.SingleAsync(s => s.SaleId == second.SaleId)).GatePassId);
        Assert.Equal(-20, await StockOf(f.Db)); Assert.True(Ok(await c.Delete(second.SaleId))); Assert.Equal(-10, await StockOf(f.Db));
    }

    [Fact] public async Task TakingTheLinkOffAnInvoice_FreesThePass_AndStockStillMayGoBelowZero()
    {
        var f = await Setup(100); var pass = await AddPass(f.Db); var c = AsBoss(f); Assert.True(Ok(await c.Save(Invoice(pass.Id, 40))));
        var edit = Invoice(null, 200); edit.SaleId = (await f.Db.SaleInvoice.SingleAsync()).SaleId;
        var r = await c.Update(edit); Assert.True(Ok(r), Message(r));
        Assert.Null((await f.Db.SaleInvoice.SingleAsync()).GatePassId); Assert.Equal(-100, await StockOf(f.Db));
        Assert.True(Ok(await c.Save(Invoice(pass.Id, 5))));   // the pass is free again
    }

    // ---- the picker ----
    [Fact] public async Task ThePickerLists_ThatCustomersLivePasses_WithPrices()
    {
        var f = await Setup(0); var c = AsBoss(f);
        var free = await AddPass(f.Db, price: 52); var withoutPrice = await AddPass(f.Db, itemId: 901, qty: 3); var taken = await AddPass(f.Db);
        await AddPass(f.Db, "Inward", price: 30); await AddPass(f.Db, cancelled: true);
        var other = await AddPass(f.Db, party: "Dup Name", partyId: 901); var unlinked = await AddPass(f.Db, party: "Acme Traders", partyId: null);
        Assert.True(Ok(await c.Save(Invoice(taken.Id, 5))));
        var passes = Data(await c.GetGatePasses("900")).GetProperty("passes").EnumerateArray().ToList();
        Assert.Equal(new[] { free.Id, withoutPrice.Id, taken.Id }.OrderBy(i => i), passes.Select(p => p.GetProperty("id").GetInt32()).OrderBy(i => i));   // an invoiced pass stays listed; not an Inward pass, not another customer's pass, not one with no customer link
        Assert.Equal(52, passes.Single(p => p.GetProperty("id").GetInt32() == free.Id).GetProperty("lines")[0].GetProperty("price").GetDecimal());
        Assert.Equal(10, passes.Single(p => p.GetProperty("id").GetInt32() == withoutPrice.Id).GetProperty("lines")[0].GetProperty("price").GetDecimal());   // falls back to the item's sale price
        Assert.Equal(new[] { other.Id }, Data(await c.GetGatePasses("901")).GetProperty("passes").EnumerateArray().Select(p => p.GetProperty("id").GetInt32()));
        Assert.NotNull(unlinked);
    }

    [Fact] public async Task ThePicker_NeedsACustomer()
    {
        var f = await Setup(0); var c = AsBoss(f); Assert.IsType<BadRequestObjectResult>(await c.GetGatePasses(null)); Assert.IsType<BadRequestObjectResult>(await c.GetGatePasses(" "));
    }

    [Fact] public async Task ACustomerGroupMatchesPassesSavedWithThatGroup()
    {
        var f = await Setup(0); f.Db.ItemCategory.Add(new ItemCategory { CategoryId = 7, CategoryName = "Hi Sun", GroupType = "FinishedGoods", IsActive = true }); await f.Db.SaveChangesAsync();
        var c = AsBoss(f); var mine = await AddPass(f.Db, party: "Hi Sun", partyId: null, groupId: 7); await AddPass(f.Db, party: "Hi Sun", partyId: null, groupId: 8);
        Assert.Equal(new[] { mine.Id }, Data(await c.GetGatePasses("group:7")).GetProperty("passes").EnumerateArray().Select(p => p.GetProperty("id").GetInt32()));
        Assert.Empty(Data(await c.GetGatePasses("900")).GetProperty("passes").EnumerateArray());
    }

    [Fact] public async Task APass_CannotBeInvoicedForAnotherCustomer()
    {
        var f = await Setup(0); var pass = await AddPass(f.Db, party: "Dup Name", partyId: 901); var c = AsBoss(f);
        var r = await c.Save(Invoice(pass.Id, 5, customer: "900")); Assert.False(Ok(r)); Assert.Contains("different customer", Message(r));
        var unlinked = await AddPass(f.Db, partyId: null); var r2 = await c.Save(Invoice(unlinked.Id, 5)); Assert.False(Ok(r2)); Assert.Contains("different customer", Message(r2));
        Assert.Empty(await f.Db.SaleInvoice.ToListAsync());
    }

    [Fact] public async Task TheGatePassSave_StoresTheCustomerLink_AndRefusesAnUnknownParty()
    {
        var f = await Setup(0); var gate = new GatePassController(f.Db) { ControllerContext = new() { HttpContext = new DefaultHttpContext { User = new(new ClaimsIdentity([new Claim(ClaimTypes.Name, "QA")], "QA")) } } };
        GatePass Model(int? party) => new() { Direction = "Outward", PartyName = "Acme Traders", PartyId = party, PassDate = DateTime.Today, BranchId = 1, Lines = [new() { ItemId = 900, Description = "Boxes", TotalQuantity = 5, Unit = "pcs" }] };
        Assert.IsType<OkObjectResult>(await gate.Save(Model(900))); Assert.Equal(900, (await f.Db.GatePasses.SingleAsync()).PartyId);
        var bad = await gate.Save(Model(12345)); Assert.IsType<BadRequestObjectResult>(bad); Assert.Equal(1, await f.Db.GatePasses.CountAsync());
        var js = Source(Path.Combine("wwwroot", "js", "gatepass.js")); Assert.Contains("partyId:selectedPartyId", js); Assert.Contains("startsWith('party-')", js);
    }

    [Fact] public async Task WhenEditing_ThePickerAlsoOffersThePassOnThatInvoice()
    {
        var f = await Setup(0); var pass = await AddPass(f.Db); var c = AsBoss(f); Assert.True(Ok(await c.Save(Invoice(pass.Id, 5)))); var saleId = (await f.Db.SaleInvoice.SingleAsync()).SaleId;
        Assert.Equal(1, Data(await c.GetGatePasses("900")).GetProperty("passes")[0].GetProperty("invoiceCount").GetInt32());
        Assert.Equal(0, Data(await c.GetGatePasses("900", saleId)).GetProperty("passes")[0].GetProperty("invoiceCount").GetInt32());   // the invoice being edited does not count
    }

    [Fact] public async Task ALineWithoutAnItem_IsOfferedWithItsDescription()
    {
        var f = await Setup(0); await AddPass(f.Db, itemId: null); var c = AsBoss(f);
        var line = Data(await c.GetGatePasses("900")).GetProperty("passes")[0].GetProperty("lines")[0];
        Assert.Equal(JsonValueKind.Null, line.GetProperty("itemId").ValueKind); Assert.Equal("Boxes", line.GetProperty("description").GetString());
    }

    // ---- list ----
    [Fact] public async Task TheSaleList_ShowsThePassNumber_AndFiltersByPass()
    {
        var f = await Setup(0); var a = await AddPass(f.Db); var b = await AddPass(f.Db); var c = AsBoss(f);
        Assert.True(Ok(await c.Save(Invoice(a.Id, 5)))); Assert.True(Ok(await c.Save(Invoice(b.Id, 5))));
        var all = Data(c.GetSales(null, null, null)).GetProperty("data").EnumerateArray().ToList();
        Assert.Contains(all, s => s.GetProperty("GatePassNumber").GetString() == a.PassNumber);
        var only = Data(c.GetSales(null, null, null, gatePassId: a.Id)).GetProperty("data").EnumerateArray().ToList();
        Assert.Single(only); Assert.Equal(a.PassNumber, only[0].GetProperty("GatePassNumber").GetString());
        var options = Data(c.GetSaleGatePasses()).GetProperty("passes").EnumerateArray().Select(p => p.GetProperty("id").GetInt32()).ToList();
        Assert.Equal(new[] { a.Id, b.Id }.OrderBy(i => i), options.OrderBy(i => i));
    }

    [Fact] public async Task GetSaleById_ReturnsTheLinkedPass()
    {
        var f = await Setup(0); var pass = await AddPass(f.Db); var c = AsBoss(f); Assert.True(Ok(await c.Save(Invoice(pass.Id, 5))));
        var sale = Data(c.GetSaleById((await f.Db.SaleInvoice.SingleAsync()).SaleId)); Assert.Equal(pass.Id, sale.GetProperty("GatePassId").GetInt32()); Assert.Equal(pass.PassNumber, sale.GetProperty("GatePassNumber").GetString());
    }

    // ---- stock service ----
    [Fact] public async Task TheStockService_RefusesNegativeStockUnlessAskedTo()
    {
        var f = await Setup(0); var svc = new StockService(f.Db);
        await Assert.ThrowsAsync<InvalidOperationException>(() => svc.AdjustAsync(900, 1, -5));
        await svc.AdjustAsync(900, 1, -5, allowNegative: true); await f.Db.SaveChangesAsync(); Assert.Equal(-5, await StockOf(f.Db));
        await svc.AdjustAsync(900, 1, 5); await f.Db.SaveChangesAsync(); Assert.Equal(0, await StockOf(f.Db));
    }

    // ---- screens ----
    private static string Source(string relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "InventorySystem", "Views", "Sale", "Index.cshtml"))) dir = dir.Parent;
        return File.ReadAllText(Path.Combine(dir!.FullName, "InventorySystem", relative));
    }
    [Fact] public void TheSaleScreen_PicksTheGatePassInsideTheItemPopup_AndSendsTheLink()
    {
        var view = Source(Path.Combine("Views", "Sale", "Index.cshtml"));
        Assert.DoesNotContain("gatePassSelect", view); Assert.DoesNotContain("Gate Pass (optional)", view); Assert.DoesNotContain("Production Order", view); Assert.DoesNotContain("productionOrderSelect", view);
        Assert.DoesNotContain("pickedBody", view); Assert.Contains("<tbody id=\"itemTableBody\"></tbody>", view); Assert.Contains("onclick=\"confirmPicked()\"", view);   // the popup table starts empty; picks wait there until Select Item
        Assert.Contains("onGatePassPick()", view); Assert.Contains("onItemPick()", view); Assert.Contains("itemPopupStatus", view); Assert.DoesNotContain("stockFilter", view); Assert.DoesNotContain("In Stock", view);
        var js = Source(Path.Combine("wwwroot", "js", "saleinvoice.js")); Assert.Contains("GatePassId", js); Assert.Contains("/Sale/GetGatePasses?customer=", js); Assert.Contains("gatePassMode", js);
        Assert.Contains("Select the customer account first.", js);
    }
    [Fact] public void TheProductionScreens_NoLongerLinkToTheSaleScreen()
    {
        Assert.DoesNotContain("Sale/Index?productionOrderId", Source(Path.Combine("Views", "Production", "Index.cshtml")));
        Assert.DoesNotContain("Sale/Index?productionOrderId", Source(Path.Combine("Views", "Production", "Consume.cshtml")));
    }
    [Fact] public void TheSaleList_HasTheGatePassFilter() => Assert.Contains("fGate", Source(Path.Combine("Views", "Sale", "List.cshtml")));
}
