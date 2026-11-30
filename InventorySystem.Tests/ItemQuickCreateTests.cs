using System.Security.Claims;
using System.Text.Json;
using InventorySystem.Authorization;
using InventorySystem.Controllers;
using InventorySystem.Core.Models;
using InventorySystem.Core.Options;
using InventorySystem.Core.Services;
using InventorySystem.Data;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
namespace InventorySystem.Tests;

// Creating an item from inside an item picker (Gate Pass, Sale, Purchase, returns, stock adjustment, cost sheet).
public class ItemQuickCreateTests
{
    private static async Task<ApplicationDbContext> Db()
    {
        var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning)).Options);
        await db.Database.EnsureCreatedAsync();
        db.ItemCategory.AddRange(
            new ItemCategory { CategoryId = 801, CategoryName = "Hi Sun", GroupType = "FinishedGoods", IsActive = true },
            new ItemCategory { CategoryId = 802, CategoryName = "Paper", GroupType = "RawMaterial", IsActive = true },
            new ItemCategory { CategoryId = 803, CategoryName = "Old Group", GroupType = "RawMaterial", IsActive = false },
            new ItemCategory { CategoryId = 804, CategoryName = "No Type", GroupType = null, IsActive = true });
        await db.SaveChangesAsync(); return db;
    }
    private static ItemController Controller(ApplicationDbContext db) => new(db) { ControllerContext = new() { HttpContext = new DefaultHttpContext() } };
    private static JsonElement Data(IActionResult result) => JsonSerializer.SerializeToElement(result switch { ObjectResult o => o.Value, JsonResult j => j.Value, _ => null });
    private static string Message(IActionResult result) => Data(result).GetProperty("message").GetString() ?? "";

    [Fact] public async Task TheGroupList_HasActiveTypedGroupsOnly_AndCanBeFilteredByType()
    {
        using var db = await Db(); var c = Controller(db);
        var all = Data(await c.GetQuickCreateOptions()).GetProperty("groups").EnumerateArray().Select(g => g.GetProperty("name").GetString()).ToList();
        Assert.Equal(["Hi Sun", "Paper"], all);                                                                 // inactive and untyped groups are left out
        Assert.Equal(["Paper"], Data(await c.GetQuickCreateOptions("RawMaterial")).GetProperty("groups").EnumerateArray().Select(g => g.GetProperty("name").GetString()).ToList());
        Assert.Equal("FinishedGoods", Data(await c.GetQuickCreateOptions("FinishedGoods")).GetProperty("groups")[0].GetProperty("type").GetString());
        Assert.IsType<BadRequestObjectResult>(await c.GetQuickCreateOptions("Nonsense"));
    }
    [Fact] public async Task QuickCreate_MakesAnActiveItemInTheGroup_WithTheGroupsType()
    {
        using var db = await Db(); var c = Controller(db);
        var result = await c.QuickCreate(new() { Name = "  Hi Sun Carton 7-Ply  ", CategoryId = 801, StockUnit = "pcs", SalePrice = 12.5m, ReorderLevel = 20 });
        var data = Data(Assert.IsType<OkObjectResult>(result)); Assert.True(data.GetProperty("success").GetBoolean());
        var item = await db.Items.SingleAsync();
        Assert.Equal("Hi Sun Carton 7-Ply", item.ItemName); Assert.Equal(801, item.CategoryID); Assert.Equal("FinishedGoods", item.ItemType); Assert.Equal("pcs", item.StockUnit);
        Assert.Equal(12.5m, item.SalePrice); Assert.Equal(20, item.ReorderLevel); Assert.True(item.IsActive);
        var created = data.GetProperty("item");
        Assert.Equal(item.ItemID, created.GetProperty("itemId").GetInt64()); Assert.Equal(801, created.GetProperty("groupId").GetInt32()); Assert.Equal("Hi Sun", created.GetProperty("groupName").GetString());
        Assert.Equal("FinishedGoods", created.GetProperty("type").GetString()); Assert.Equal("pcs", created.GetProperty("unit").GetString()); Assert.Equal("Hi Sun Carton 7-Ply", created.GetProperty("name").GetString());
        Assert.Empty(await db.Stock.ToListAsync());                                                              // a new item starts with no stock
    }
    [Fact] public async Task QuickCreate_DefaultsThePriceAndReorderLevelToZero_AndTakesTheTypeFromTheGroup()
    {
        using var db = await Db(); var c = Controller(db);
        await c.QuickCreate(new() { Name = "Kraft reel", CategoryId = 802, StockUnit = "kg" });
        var item = await db.Items.SingleAsync(); Assert.Equal(0m, item.SalePrice); Assert.Equal(0, item.ReorderLevel); Assert.Equal("RawMaterial", item.ItemType);
    }
    [Fact] public async Task TheNewItem_IsFoundByTheGatePassPicker_AndTheCostSheetList()
    {
        using var db = await Db(); var c = Controller(db);
        await c.QuickCreate(new() { Name = "Fresh carton", CategoryId = 801, StockUnit = "pcs" });
        var gate = new GatePassController(db) { ControllerContext = new() { HttpContext = new DefaultHttpContext() } };
        var options = Data(await gate.GetItemOptions(search: "Fresh", groupId: 801)).GetProperty("data"); Assert.Equal("Fresh carton", Assert.Single(options.EnumerateArray()).GetProperty("Name").GetString());
        await c.QuickCreate(new() { Name = "Fresh reel", CategoryId = 802, StockUnit = "kg" });
        var sheet = new CostSheetController(db, new PermissionService(db)) { ControllerContext = new() { HttpContext = new DefaultHttpContext() } };
        Assert.Contains("Fresh reel", Data(await sheet.GetItemsForPly()).GetProperty("items").EnumerateArray().Select(i => i.GetProperty("itemName").GetString()));
    }
    [Theory]
    [InlineData(null, 801, "pcs")] [InlineData("", 801, "pcs")] [InlineData("   ", 801, "pcs")]                    // no name
    [InlineData("Thing", 0, "pcs")] [InlineData("Thing", 999, "pcs")] [InlineData("Thing", 803, "kg")]             // no group, unknown group, inactive group
    [InlineData("Thing", 804, "kg")]                                                                              // group without a type
    [InlineData("Thing", 801, "")] [InlineData("Thing", 801, "boxes")] [InlineData("Thing", 801, null)]           // unit must be kg, pcs or in
    public async Task QuickCreate_RefusesWhatTheItemsPageWouldRefuse(string? name, int groupId, string? unit)
    {
        using var db = await Db(); var c = Controller(db);
        var result = await c.QuickCreate(new() { Name = name, CategoryId = groupId, StockUnit = unit });
        Assert.IsAssignableFrom<IActionResult>(result); Assert.NotEqual(200, (result as ObjectResult)?.StatusCode ?? (result is OkObjectResult ? 200 : 400));
        Assert.Empty(await db.Items.ToListAsync());
    }
    [Fact] public async Task QuickCreate_RefusesANegativePriceOrReorderLevel_WithTheItemsPageMessage()
    {
        using var db = await Db(); var c = Controller(db);
        Assert.Contains("valid", Message(await c.QuickCreate(new() { Name = "X", CategoryId = 801, StockUnit = "pcs", SalePrice = -1 })));
        Assert.Contains("valid", Message(await c.QuickCreate(new() { Name = "X", CategoryId = 801, StockUnit = "pcs", ReorderLevel = -5 })));
        Assert.Contains("KG, PCS or Inches", Message(await c.QuickCreate(new() { Name = "X", CategoryId = 801, StockUnit = "boxes" })));
        Assert.IsType<BadRequestObjectResult>(await c.QuickCreate(null)); Assert.Empty(await db.Items.ToListAsync());
    }
    [Fact] public async Task TheItemsPageSave_StillAnswersSuccessOnly_AndItsPagesAreUnchanged()
    {
        using var db = await Db(); var c = Controller(db);
        var result = await c.Save(new() { ItemID = 0, CategoryID = 802, ItemName = "Paper", ItemType = "RawMaterial", StockUnit = "kg", IsActive = true }, null);
        var json = Assert.IsType<JsonResult>(result); Assert.True(Data(json).GetProperty("success").GetBoolean()); Assert.Single(await db.Items.ToListAsync());
    }

    // ---- who may use it ----
    private static async Task<(bool Ran, IActionResult? Result)> Run(ApplicationDbContext db, int userId, string action, string method)
    {
        var http = new DefaultHttpContext { User = new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, userId.ToString())], "QA")) }; http.Request.Method = method;
        var route = new RouteData(); route.Values["controller"] = "Item"; route.Values["action"] = action;
        var context = new ActionExecutingContext(new ActionContext(http, route, new ActionDescriptor(), new ModelStateDictionary()), [], new Dictionary<string, object>(), new object());
        var ran = false;
        await new OperationFilter(db, new PermissionService(db), NullLogger<OperationFilter>.Instance, Microsoft.Extensions.Options.Options.Create(new BranchOptions())).OnActionExecutionAsync(context, () => { ran = true; return Task.FromResult(new ActionExecutedContext(context, [], context.Controller) { Result = new OkObjectResult(new { success = true }) }); });
        return (ran, context.Result);
    }
    private static async Task<int> UserWith(ApplicationDbContext db, int id, params string[] codes)
    {
        var role = new Role { Name = "R" + id, Description = "t", IsActive = true, CreatedAt = DateTime.UtcNow }; db.Roles.Add(role); await db.SaveChangesAsync();
        foreach (var code in codes) db.RolePermissions.Add(new() { RoleId = role.Id, PermissionId = (await db.Permissions.SingleAsync(p => p.Code == code)).Id, CreatedAt = DateTime.UtcNow });
        db.AppUsers.Add(new() { Id = id, Username = "u" + id, FullName = "U", IsActive = true, BranchIds = "1" }); db.UserRoles.Add(new() { UserId = id, RoleId = role.Id }); await db.SaveChangesAsync(); return id;
    }
    [Fact] public async Task OnlyAUserWhoMayCreateItems_CanCreateOne_ButAnyPickerUserCanSeeTheGroups()
    {
        using var db = await Db(); await DefaultMenuSeeder.ApplyAsync(db); await ClientWorkflowMenuSeeder.ApplyAsync(db);
        var viewer = await UserWith(db, 901, "Item.View", "Sale.View"); var creator = await UserWith(db, 902, "Item.View", "Item.Create"); var picker = await UserWith(db, 903, "Sale.View");
        Assert.False((await Run(db, viewer, "QuickCreate", "POST")).Ran); Assert.IsType<ForbidResult>((await Run(db, viewer, "QuickCreate", "POST")).Result);
        Assert.False((await Run(db, picker, "QuickCreate", "POST")).Ran);
        Assert.True((await Run(db, creator, "QuickCreate", "POST")).Ran);
        Assert.True((await Run(db, picker, "GetQuickCreateOptions", "GET")).Ran);              // the group list is a lookup like the item lists
    }
}
