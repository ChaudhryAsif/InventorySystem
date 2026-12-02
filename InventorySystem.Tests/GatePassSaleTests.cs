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

    [Fact] public async Task OnlyAnOutwardLivePass_CanBeInvoiced()
    {
        var f = await Setup(0); var c = AsBoss(f);
        var inward = await AddPass(f.Db, "Inward"); var cancelled = await AddPass(f.Db, cancelled: true);
        Assert.Contains("Outward", Message(await c.Save(Invoice(inward.Id, 5)))); Assert.Contains("cancelled", Message(await c.Save(Invoice(cancelled.Id, 5)))); Assert.Contains("not found", Message(await c.Save(Invoice(99999, 5))));
        Assert.Empty(await f.Db.SaleInvoice.ToListAsync()); Assert.Equal(0, await StockOf(f.Db));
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
    [Fact] public async Task ThePickerLists_OnlyFreeOutwardPassesOfThatCustomer_WithPrices()
    {
        var f = await Setup(0); var c = AsBoss(f);
        var free = await AddPass(f.Db, price: 52); var withoutPrice = await AddPass(f.Db, itemId: 901, qty: 3); var taken = await AddPass(f.Db);
        await AddPass(f.Db, "Inward"); await AddPass(f.Db, cancelled: true);
        var other = await AddPass(f.Db, party: "Dup Name", partyId: 901); var unlinked = await AddPass(f.Db, party: "Acme Traders", partyId: null);
        Assert.True(Ok(await c.Save(Invoice(taken.Id, 5))));
        var passes = Data(await c.GetGatePasses("900")).GetProperty("passes").EnumerateArray().ToList();
        Assert.Equal(new[] { free.Id, withoutPrice.Id, taken.Id }.OrderBy(i => i), passes.Select(p => p.GetProperty("id").GetInt32()).OrderBy(i => i));   // an invoiced pass stays listed; not another customer's pass, not one with no customer link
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
