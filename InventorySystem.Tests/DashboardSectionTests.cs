using System.Security.Claims;
using InventorySystem.Controllers;
using InventorySystem.Core.Models;
using InventorySystem.Core.Options;
using InventorySystem.Core.Services;
using InventorySystem.Data;
using InventorySystem.Models;
using InventorySystem.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.EntityFrameworkCore;
namespace InventorySystem.Tests;

// Which dashboard sections each role sees, who may change that, and that the page only loads what is allowed.
public class DashboardSectionTests
{
    private sealed class MemoryTempData : ITempDataProvider
    {
        private Dictionary<string, object?> data = [];
        public IDictionary<string, object?> LoadTempData(HttpContext context) => new Dictionary<string, object?>(data);
        public void SaveTempData(HttpContext context, IDictionary<string, object?> values) => data = new(values);
    }

    private static async Task<ApplicationDbContext> SeededDb()
    {
        var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning)).Options);
        await db.Database.EnsureCreatedAsync();
        await DefaultMenuSeeder.ApplyAsync(db); await ClientWorkflowMenuSeeder.ApplyAsync(db); await AccountsFolderSeeder.ApplyAsync(db);
        await AccessPermissionSeeder.ApplyAsync(db); await OwnerViewRoleSeeder.ApplyAsync(db);
        foreach (var name in new[] { "SuperAdmin", "Admin" })
            if (!await db.Roles.AnyAsync(r => r.Name == name)) { db.Roles.Add(new Role { Name = name, Description = name, IsActive = true, CreatedAt = DateTime.UtcNow }); await db.SaveChangesAsync(); }
        return db;
    }
    private static async Task<AppUser> AddUser(ApplicationDbContext db, string name, params string[] roles)
    {
        var user = new AppUser { Username = name, FullName = name, IsActive = true, BranchIds = "1", CreatedAt = DateTime.UtcNow, PasswordHash = "x", Role = "" };
        db.AppUsers.Add(user); await db.SaveChangesAsync();
        foreach (var role in roles) db.UserRoles.Add(new() { UserId = user.Id, RoleId = (await db.Roles.SingleAsync(r => r.Name == role)).Id, AssignedAt = DateTime.UtcNow });
        await db.SaveChangesAsync(); return user;
    }
    private static async Task<Role> AddRole(ApplicationDbContext db, string name, params string[] codes)
    {
        var role = new Role { Name = name, Description = "test", IsActive = true, CreatedAt = DateTime.UtcNow }; db.Roles.Add(role); await db.SaveChangesAsync();
        foreach (var code in codes) db.RolePermissions.Add(new() { RoleId = role.Id, PermissionId = (await db.Permissions.SingleAsync(p => p.Code == code)).Id, CreatedAt = DateTime.UtcNow });
        await db.SaveChangesAsync(); return role;
    }
    private static async Task Save(ApplicationDbContext db, Role role, params string[] sections)
    {
        db.RoleDashboardSections.Add(new() { RoleId = role.Id, SectionCode = DashboardSections.ConfiguredMarker });
        foreach (var s in sections) db.RoleDashboardSections.Add(new() { RoleId = role.Id, SectionCode = s });
        await db.SaveChangesAsync();
    }
    private static ClaimsPrincipal Principal(AppUser user, params string[] roles) =>
        new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()), new Claim(ClaimTypes.Name, user.Username), .. roles.Select(r => new Claim(ClaimTypes.Role, r))], "Test"));
    private static HomeController Home(ApplicationDbContext db, AppUser user, params string[] roles) =>
        new(db, new PermissionService(db)) { ControllerContext = new() { HttpContext = new DefaultHttpContext { User = Principal(user, roles) } } };
    private static AdminController Admin(ApplicationDbContext db, AppUser actor, string role = "SuperAdmin")
    {
        var http = new DefaultHttpContext { User = Principal(actor, role) };
        return new AdminController(db, new PermissionService(db), Microsoft.Extensions.Options.Options.Create(new BranchOptions())) { ControllerContext = new() { HttpContext = http }, TempData = new TempDataDictionary(http, new MemoryTempData()) };
    }
    private static string Msg(Controller c, string key) => c.TempData[key]?.ToString() ?? "";
    private static async Task<List<string>> Stored(ApplicationDbContext db, int roleId) => await db.RoleDashboardSections.Where(s => s.RoleId == roleId).Select(s => s.SectionCode).OrderBy(c => c).ToListAsync();
    private static async Task SeedSaleToday(ApplicationDbContext db)
    {
        db.SaleInvoice.Add(new SaleInvoice { SaleId = 900, CustomerID = "900", BranchID = 1, TotalAmount = 500, NetAmount = 500, SaleDate = DateTime.Now });
        await db.SaveChangesAsync();
    }

    // ---- the rule itself ----
    [Fact] public void SuperAdmin_AlwaysSeesEverything_EvenWithAStoredChoice()
        => Assert.Equal(DashboardSections.Codes, DashboardSections.ForUser(true, [("SuperAdmin", new[] { "StatSales" })]));

    [Fact] public void AnAdminRoleNeverSetUp_KeepsTheFullDashboard_OtherRolesGetNone()
    {
        Assert.Equal(DashboardSections.Codes, DashboardSections.ForUser(false, [("Admin", null)]));
        Assert.Empty(DashboardSections.ForUser(false, [("Manager", null)]));
        Assert.Empty(DashboardSections.ForUser(false, [("CostSheetUser", null)]));
    }

    [Fact] public void ARoleWithChoices_ShowsExactlyThose_AndAdminIsNoException()
    {
        Assert.Equal(new HashSet<string> { "StatSales", "TopItems" }, DashboardSections.ForUser(false, [("Manager", new[] { "StatSales", "TopItems" })]));
        Assert.Equal(new HashSet<string> { "StatSales" }, DashboardSections.ForUser(false, [("Admin", new[] { "StatSales" })]));
        Assert.Empty(DashboardSections.ForUser(false, [("Admin", Array.Empty<string>())]));
    }

    [Fact] public void SeveralRoles_ShowTheUnion_AndUnknownCodesAreIgnored()
    {
        var shown = DashboardSections.ForUser(false, [("A", new[] { "StatSales" }), ("B", new[] { "LowStock", "Nonsense" }), ("C", null)]);
        Assert.Equal(new HashSet<string> { "StatSales", "LowStock" }, shown);
        // An Admin never set up beside a limited role still widens to everything, as the Admin role always did.
        Assert.Equal(DashboardSections.Codes, DashboardSections.ForUser(false, [("A", new[] { "StatSales" }), ("Admin", null)]));
    }

    [Fact] public void EverySectionHasATitle_AndEveryQuickLinkAPermission()
    {
        Assert.Equal(11, DashboardSections.All.Count);
        Assert.All(DashboardSections.All, s => { Assert.False(string.IsNullOrWhiteSpace(s.Title)); Assert.False(string.IsNullOrWhiteSpace(s.Description)); });
        Assert.Equal(DashboardSections.All.Count, DashboardSections.All.Select(s => s.Code).Distinct().Count());
        Assert.All(DashboardSections.SimplePageLinks, l => Assert.Contains('.', l.Permission));
    }

    [Fact] public async Task EveryQuickLinkPermission_ExistsInThePermissionList()
    {
        using var db = await SeededDb();
        var codes = await db.Permissions.Select(p => p.Code).ToListAsync();
        foreach (var l in DashboardSections.SimplePageLinks) Assert.Contains(l.Permission, codes);
    }

    // ---- the page ----
    [Fact] public async Task ARoleNeverSetUp_GetsTheSimplePage_AsBefore()
    {
        using var db = await SeededDb(); await AddRole(db, "Manager", "Sale.View"); var u = await AddUser(db, "m", "Manager");
        var view = Assert.IsType<ViewResult>(await Home(db, u, "Manager").Index());
        Assert.Equal("GenericDashboard", view.ViewName); Assert.IsType<List<DashboardSections.QuickLink>>(view.Model);
    }

    [Fact] public async Task AdminNeverSetUp_StillGetsTheFullDashboard_AndSuperAdminToo()
    {
        using var db = await SeededDb(); var a = await AddUser(db, "a", "Admin"); var s = await AddUser(db, "s", "SuperAdmin");
        foreach (var (user, role) in new[] { (a, "Admin"), (s, "SuperAdmin") })
        {
            var vm = Assert.IsType<DashboardViewModel>(Assert.IsType<ViewResult>(await Home(db, user, role).Index()).Model);
            Assert.Equal(DashboardSections.Codes, vm.Sections);
        }
    }

    [Fact] public async Task AConfiguredRole_SeesOnlyItsSections_AndOnlyThoseAreLoaded()
    {
        using var db = await SeededDb(); await SeedSaleToday(db);
        var role = await AddRole(db, "Manager", "Sale.View", "Sale.Create"); await Save(db, role, "StatSales", "QuickActions"); var u = await AddUser(db, "m", "Manager");
        var view = Assert.IsType<ViewResult>(await Home(db, u, "Manager").Index());
        var vm = Assert.IsType<DashboardViewModel>(view.Model);
        Assert.Equal(new HashSet<string> { "StatSales", "QuickActions" }, vm.Sections);
        Assert.Equal(500m, vm.TodaySales);
        Assert.Equal(0m, vm.TodayPurchases); Assert.Equal(0, vm.TotalItems); Assert.Equal(0, vm.PendingOrders);
        Assert.Empty(vm.ChartLabels); Assert.Empty(vm.RecentActivities); Assert.Empty(vm.TopSellingItems); Assert.Empty(vm.LowStockAlerts); Assert.Empty(vm.TopCustomers); Assert.Empty(vm.TopSuppliers);
    }

    [Fact] public async Task ASectionNotAllowed_IsNotLoaded_ForTheSectionsThatNeedData()
    {
        using var db = await SeededDb(); await SeedSaleToday(db);
        var role = await AddRole(db, "Manager", "Sale.View"); await Save(db, role, "StatPurchases", "TopCustomers"); var u = await AddUser(db, "m", "Manager");
        var vm = Assert.IsType<DashboardViewModel>(Assert.IsType<ViewResult>(await Home(db, u, "Manager").Index()).Model);
        Assert.Equal(0m, vm.TodaySales);          // sales were not allowed, so not even read
        Assert.Single(vm.TopCustomers);           // the allowed one is loaded
    }

    [Fact] public async Task ARoleSavedWithNothingTicked_GetsTheSimplePage()
    {
        using var db = await SeededDb(); var role = await AddRole(db, "Manager", "Sale.View"); await Save(db, role); var u = await AddUser(db, "m", "Manager");
        Assert.Equal("GenericDashboard", Assert.IsType<ViewResult>(await Home(db, u, "Manager").Index()).ViewName);
    }

    [Fact] public async Task AnAdminRoleSavedWithChoices_NoLongerSeesEverything()
    {
        using var db = await SeededDb(); var admin = await db.Roles.SingleAsync(r => r.Name == "Admin"); await Save(db, admin, "LowStock"); var u = await AddUser(db, "a", "Admin");
        var vm = Assert.IsType<DashboardViewModel>(Assert.IsType<ViewResult>(await Home(db, u, "Admin").Index()).Model);
        Assert.Equal(new HashSet<string> { "LowStock" }, vm.Sections);
    }

    [Fact] public async Task AUserWithTwoRoles_SeesBothRolesSections()
    {
        using var db = await SeededDb(); var r1 = await AddRole(db, "R1"); var r2 = await AddRole(db, "R2");
        await Save(db, r1, "StatSales"); await Save(db, r2, "StatOrders"); var u = await AddUser(db, "m", "R1", "R2");
        var vm = Assert.IsType<DashboardViewModel>(Assert.IsType<ViewResult>(await Home(db, u, "R1", "R2").Index()).Model);
        Assert.Equal(new HashSet<string> { "StatSales", "StatOrders" }, vm.Sections);
    }

    [Fact] public async Task AnInactiveOrUnknownRole_ContributesNothing()
    {
        using var db = await SeededDb(); var u = await AddUser(db, "m");
        Assert.Equal("GenericDashboard", Assert.IsType<ViewResult>(await Home(db, u, "Ghost").Index()).ViewName);
    }

    // ---- shortcuts ----
    [Fact] public async Task QuickActions_ShowOnlyTheButtonsThePersonMayUse()
    {
        using var db = await SeededDb();
        var role = await AddRole(db, "Manager", "Sale.View", "Sale.Create", "Report.View"); await Save(db, role, "QuickActions"); var u = await AddUser(db, "m", "Manager");
        var vm = Assert.IsType<DashboardViewModel>(Assert.IsType<ViewResult>(await Home(db, u, "Manager").Index()).Model);
        Assert.Equal(["New Sale", "Reports"], vm.QuickLinks.Select(l => l.Label).ToArray());
    }

    [Fact] public async Task QuickActions_AreNotBuilt_WhenTheSectionIsOff()
    {
        using var db = await SeededDb();
        var role = await AddRole(db, "Manager", "Sale.Create"); await Save(db, role, "StatSales"); var u = await AddUser(db, "m", "Manager");
        Assert.Empty(Assert.IsType<DashboardViewModel>(Assert.IsType<ViewResult>(await Home(db, u, "Manager").Index()).Model).QuickLinks);
    }

    [Fact] public async Task TheSimplePage_ListsOnlyPermittedShortcuts()
    {
        using var db = await SeededDb(); var u = await AddUser(db, "c", "CostSheetUser");
        var links = Assert.IsType<List<DashboardSections.QuickLink>>(Assert.IsType<ViewResult>(await Home(db, u, "CostSheetUser").Index()).Model);
        Assert.Equal(["Cost Sheet"], links.Select(l => l.Label).ToArray());
    }

    [Fact] public async Task SuperAdmin_SeesEveryShortcut()
    {
        using var db = await SeededDb(); var u = await AddUser(db, "s", "SuperAdmin");
        var vm = Assert.IsType<DashboardViewModel>(Assert.IsType<ViewResult>(await Home(db, u, "SuperAdmin").Index()).Model);
        Assert.Equal(DashboardSections.QuickLinks.Count, vm.QuickLinks.Count);
    }

    // ---- the chart endpoint ----
    [Fact] public async Task TheChartData_NeedsTheChartSection()
    {
        using var db = await SeededDb();
        var no = await AddRole(db, "NoChart"); await Save(db, no, "StatSales"); var yes = await AddRole(db, "WithChart"); await Save(db, yes, "SalesChart");
        var a = await AddUser(db, "a", "NoChart"); var b = await AddUser(db, "b", "WithChart");
        Assert.IsType<ForbidResult>(await Home(db, a, "NoChart").GetChartData());
        Assert.IsType<JsonResult>(await Home(db, b, "WithChart").GetChartData());
    }

    [Fact] public async Task TheChartData_IsRefusedForARoleNeverSetUp_ButOpenToAdmin()
    {
        using var db = await SeededDb(); await AddRole(db, "Manager"); var m = await AddUser(db, "m", "Manager"); var a = await AddUser(db, "a", "Admin");
        Assert.IsType<ForbidResult>(await Home(db, m, "Manager").GetChartData());
        Assert.IsType<JsonResult>(await Home(db, a, "Admin").GetChartData());
    }

    // ---- the admin screen ----
    [Fact] public async Task Saving_StoresTheChoicesAndTheMarker_AndIsLogged()
    {
        using var db = await SeededDb(); var boss = await AddUser(db, "boss", "SuperAdmin"); var role = await AddRole(db, "Manager"); var c = Admin(db, boss);
        Assert.IsType<RedirectToActionResult>(await c.SaveRoleDashboard(role.Id, ["StatSales", "TopItems", "StatSales"]));
        Assert.Equal(["*", "StatSales", "TopItems"], await Stored(db, role.Id));
        var log = await db.AdminAuditLogs.SingleAsync(l => l.Action == "Dashboard changed");
        Assert.Equal("Manager", log.Target); Assert.Contains("Sales today", log.Detail); Assert.Contains("First setup", log.Detail);
    }

    [Fact] public async Task Saving_WithNothingTicked_KeepsTheRoleSetUp_WithNoSections()
    {
        using var db = await SeededDb(); var boss = await AddUser(db, "boss", "SuperAdmin"); var role = await AddRole(db, "Manager"); var c = Admin(db, boss);
        await c.SaveRoleDashboard(role.Id, ["StatSales"]); await c.SaveRoleDashboard(role.Id, []);
        Assert.Equal(["*"], await Stored(db, role.Id));
        var page = Assert.IsType<AdminController.RoleDashboardPage>(Assert.IsType<ViewResult>(await c.RoleDashboard(role.Id)).Model);
        Assert.True(page.Configured); Assert.Empty(page.Selected);
    }

    [Fact] public async Task Saving_TheSameAgain_ChangesNothing_AndWritesNoLog()
    {
        using var db = await SeededDb(); var boss = await AddUser(db, "boss", "SuperAdmin"); var role = await AddRole(db, "Manager"); var c = Admin(db, boss);
        await c.SaveRoleDashboard(role.Id, ["StatSales"]); var logs = await db.AdminAuditLogs.CountAsync();
        await c.SaveRoleDashboard(role.Id, ["StatSales"]);
        Assert.Contains("No changes", Msg(c, "Success")); Assert.Equal(logs, await db.AdminAuditLogs.CountAsync()); Assert.Equal(["*", "StatSales"], await Stored(db, role.Id));
    }

    [Fact] public async Task ChangingChoices_RecordsWhatWasAddedAndRemoved_AndReplacesTheOldRows()
    {
        using var db = await SeededDb(); var boss = await AddUser(db, "boss", "SuperAdmin"); var role = await AddRole(db, "Manager"); var c = Admin(db, boss);
        await c.SaveRoleDashboard(role.Id, ["StatSales", "LowStock"]); await c.SaveRoleDashboard(role.Id, ["LowStock", "TopSuppliers"]);
        Assert.Equal(["*", "LowStock", "TopSuppliers"], await Stored(db, role.Id));
        var last = (await db.AdminAuditLogs.Where(l => l.Action == "Dashboard changed").OrderBy(l => l.Id).ToListAsync()).Last();
        Assert.Contains("Added: Top suppliers", last.Detail); Assert.Contains("Removed: Sales today", last.Detail);
    }

    [Fact] public async Task UnknownSectionCodes_AreNotStored()
    {
        using var db = await SeededDb(); var boss = await AddUser(db, "boss", "SuperAdmin"); var role = await AddRole(db, "Manager"); var c = Admin(db, boss);
        await c.SaveRoleDashboard(role.Id, ["StatSales", "Hack", "*"]);
        Assert.Equal(["*", "StatSales"], await Stored(db, role.Id));
    }

    [Fact] public async Task TheScreen_ShowsAdminFullAndOthersEmpty_UntilSaved()
    {
        using var db = await SeededDb(); var boss = await AddUser(db, "boss", "SuperAdmin"); var role = await AddRole(db, "Manager"); var c = Admin(db, boss);
        var admin = await db.Roles.SingleAsync(r => r.Name == "Admin");
        var a = Assert.IsType<AdminController.RoleDashboardPage>(Assert.IsType<ViewResult>(await c.RoleDashboard(admin.Id)).Model);
        Assert.False(a.Configured); Assert.Equal(DashboardSections.Codes, a.Selected);
        var m = Assert.IsType<AdminController.RoleDashboardPage>(Assert.IsType<ViewResult>(await c.RoleDashboard(role.Id)).Model);
        Assert.False(m.Configured); Assert.Empty(m.Selected);
    }

    [Fact] public async Task TheSuperAdminRole_CannotBeConfigured()
    {
        using var db = await SeededDb(); var boss = await AddUser(db, "boss", "SuperAdmin"); var c = Admin(db, boss); var sa = await db.Roles.SingleAsync(r => r.Name == "SuperAdmin");
        Assert.IsType<RedirectToActionResult>(await c.RoleDashboard(sa.Id)); Assert.IsType<RedirectToActionResult>(await c.SaveRoleDashboard(sa.Id, ["StatSales"]));
        Assert.Empty(await Stored(db, sa.Id));
    }

    [Fact] public async Task OnlyASuperAdmin_CanOpenOrSaveTheScreen()
    {
        using var db = await SeededDb(); var role = await AddRole(db, "Manager"); var m = await AddUser(db, "m", "Manager"); var c = Admin(db, m, "Manager");
        Assert.IsType<ForbidResult>(await c.RoleDashboard(role.Id)); Assert.IsType<ForbidResult>(await c.SaveRoleDashboard(role.Id, ["StatSales"]));
        Assert.Empty(await Stored(db, role.Id));
    }

    [Fact] public async Task AnUnknownRole_IsNotFound()
    {
        using var db = await SeededDb(); var boss = await AddUser(db, "boss", "SuperAdmin"); var c = Admin(db, boss);
        Assert.IsType<NotFoundResult>(await c.RoleDashboard(99999)); Assert.IsType<NotFoundResult>(await c.SaveRoleDashboard(99999, []));
    }

    [Fact] public async Task SavingOneRole_DoesNotTouchAnother()
    {
        using var db = await SeededDb(); var boss = await AddUser(db, "boss", "SuperAdmin"); var r1 = await AddRole(db, "R1"); var r2 = await AddRole(db, "R2"); var c = Admin(db, boss);
        await c.SaveRoleDashboard(r1.Id, ["StatSales"]); await c.SaveRoleDashboard(r2.Id, ["LowStock"]); await c.SaveRoleDashboard(r1.Id, []);
        Assert.Equal(["*", "LowStock"], await Stored(db, r2.Id));
    }

    [Fact] public async Task DeletingARole_RemovesItsDashboardRows()
    {
        using var db = await SeededDb(); var boss = await AddUser(db, "boss", "SuperAdmin"); var role = await AddRole(db, "Temp"); var c = Admin(db, boss);
        await c.SaveRoleDashboard(role.Id, ["StatSales"]);
        await c.DeleteRole(role.Id);
        Assert.Empty(await Stored(db, role.Id));
    }

    // ---- the views ----
    private static string Source(string relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "InventorySystem", "Views", "Home", "Index.cshtml"))) dir = dir.Parent;
        return File.ReadAllText(Path.Combine(dir!.FullName, "InventorySystem", relative));
    }

    [Fact] public void EverySectionIsGuardedInTheDashboardView()
    {
        var view = Source(Path.Combine("Views", "Home", "Index.cshtml"));
        foreach (var s in DashboardSections.All) Assert.Contains($"Model.Show(\"{s.Code}\")", view);
    }

    [Fact] public void TheRolesPage_LinksToTheDashboardScreen()
        => Assert.Contains("RoleDashboard", Source(Path.Combine("Views", "Admin", "Roles.cshtml")));
}
