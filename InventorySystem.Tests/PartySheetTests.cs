using System.Security.Claims;
using System.Text.Json;
using InventorySystem.Controllers;
using InventorySystem.Core.Models;
using InventorySystem.Core.Options;
using InventorySystem.Core.Services;
using InventorySystem.Data;
using InventorySystem.Services.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Options;
namespace InventorySystem.Tests;

// The party statement follows the client's sheet: one line per item, goods under Credit, payments under Debit.
public class PartySheetTests
{
    private static ApplicationDbContext Db()
    {
        var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)).Options);
        db.Database.EnsureCreated();
        db.Parties.AddRange(new Party { PartyId = 901, PartyName = "Khadija", PartyType = "customer", Status = "active", OpeningBalance = 1000 },
            new Party { PartyId = 902, PartyName = "Vendor", PartyType = "supplier", Status = "active" });
        db.SaveChanges(); return db;
    }
    private static ControllerContext Http() => new() { HttpContext = new DefaultHttpContext { User = new(new ClaimsIdentity([new Claim(ClaimTypes.Name, "QA")], "QA")) } };
    private static GatePassController Gate(ApplicationDbContext db)
    {
        var accounts = new AccountService(db);
        return new GatePassController(db, null, new LedgerPostingService(db, accounts), Options.Create(new AccountingOptions { PostToGeneralLedger = true })) { ControllerContext = Http() };
    }
    private static AccountsController Accounts(ApplicationDbContext db) => new(db, new AccountService(db)) { ControllerContext = Http() };
    private static async Task<JsonElement> Ledger(ApplicationDbContext db, int party) =>
        JsonSerializer.SerializeToElement(Assert.IsType<JsonResult>(await Accounts(db).GetLedger(party)).Value);
    private static GatePass Pass(params (string name, decimal qty, decimal price)[] lines) => new()
    {
        Direction = "Outward", PartyId = 901, PartyName = "Khadija", BranchId = 1, PassDate = DateTime.Today,
        Lines = lines.Select((l, i) => new GatePassLine { SerialNo = i + 1, Description = l.name, Unit = "pcs", TotalQuantity = l.qty, UnitPrice = l.price }).ToList()
    };

    [Fact] public async Task EachGatePassItemIsALine_AndAPaymentShowsItsNoteUnderDebit()
    {
        using var db = Db();
        Assert.IsType<OkObjectResult>(await Gate(db).Save(Pass(("Cup", 463, 134.5m), ("Plate", 460, 113))));
        Assert.IsType<OkObjectResult>(await Accounts(db).SavePayment(new() { PartyId = 901, Direction = "Receipt", Amount = 49900, Date = DateTime.Today, Reference = "Paper payment" }));

        var result = await Ledger(db, 901);
        var sheet = result.GetProperty("sheet").EnumerateArray().ToList();
        var number = (await db.GatePasses.SingleAsync()).PassNumber;

        Assert.Equal(4, sheet.Count);
        Assert.Equal(1000, sheet[0].GetProperty("credit").GetDecimal());
        Assert.Equal("Cup", sheet[1].GetProperty("description").GetString());
        Assert.Equal(463, sheet[1].GetProperty("quantity").GetDecimal());
        Assert.Equal(134.5m, sheet[1].GetProperty("rate").GetDecimal());
        Assert.Equal(62273.5m, sheet[1].GetProperty("credit").GetDecimal());
        Assert.Equal(63273.5m, sheet[1].GetProperty("balance").GetDecimal());
        Assert.Equal(51980, sheet[2].GetProperty("credit").GetDecimal());
        Assert.All(sheet.Skip(1).Take(2), r => Assert.Equal(number, r.GetProperty("reference").GetString()));
        Assert.Equal("Paper payment", sheet[3].GetProperty("description").GetString());
        Assert.Equal(49900, sheet[3].GetProperty("debit").GetDecimal());
        var summary = result.GetProperty("summary");
        Assert.Equal(summary.GetProperty("signedBalance").GetDecimal(), sheet[3].GetProperty("balance").GetDecimal());
        Assert.Equal(summary.GetProperty("totalDebit").GetDecimal(), sheet.Sum(r => r.GetProperty("credit").GetDecimal()));
        Assert.Equal(summary.GetProperty("totalCredit").GetDecimal(), sheet.Sum(r => r.GetProperty("debit").GetDecimal()));
        // The accounting rows behind the sheet are unchanged: one per gate pass.
        Assert.Equal(3, result.GetProperty("data").GetArrayLength());
    }

    [Fact] public async Task RoundingStaysOnTheLastLine_SoTheSheetMatchesTheAccounts()
    {
        using var db = Db();
        Assert.IsType<OkObjectResult>(await Gate(db).Save(Pass(("A", 1, 0.333m), ("B", 1, 0.333m), ("C", 1, 0.333m))));
        var rows = await new PartySheetService(db).RowsAsync(await new PartyBalanceService(db).StatementAsync(901));
        Assert.Equal(4, rows.Count);
        Assert.Equal(1001, rows[^1].Balance);
    }

    [Fact] public async Task ARowThatNoLongerMatchesItsDocument_IsShownAsPosted()
    {
        using var db = Db();
        Assert.IsType<OkObjectResult>(await Gate(db).Save(Pass(("Cup", 10, 100))));
        (await db.AccountLedger.SingleAsync()).Debit = 700; await db.SaveChangesAsync();
        var row = (await new PartySheetService(db).RowsAsync(await new PartyBalanceService(db).StatementAsync(901)))[^1];
        Assert.Equal(700, row.Credit); Assert.Null(row.Quantity); Assert.StartsWith("Gate Pass ", row.Description);
    }

    [Fact] public async Task OlderInvoicesAndReturns_AreItemised()
    {
        using var db = Db();
        db.SaleInvoiceBody.AddRange(new SaleInvoiceBody { SaleId = 7, Srno = 1, Descr = "Cup", Quantity = 10, SalePrice = 100, Total = 1000 });
        db.SaleReturnBody.Add(new SaleReturnBody { SaleReturnId = 3, Srno = 2, Descr = "Cup", Quantity = 2, SalePrice = 100, Total = 200 });
        db.AccountLedger.AddRange(
            new AccountLedger { PartyId = 901, EntryDate = DateTime.Today, TransactionType = TransactionTypes.SaleInvoice, ReferenceId = 7, Description = "Sale #7", Debit = 1050 },
            new AccountLedger { PartyId = 901, EntryDate = DateTime.Today.AddHours(1), TransactionType = TransactionTypes.CreditNote, ReferenceId = 3, Description = "Sale Return #3", Credit = 200 });
        await db.SaveChangesAsync();
        var rows = await new PartySheetService(db).RowsAsync(await new PartyBalanceService(db).StatementAsync(901));
        Assert.Equal(["Party opening balance", "Cup", "Invoice charges / discount", "Sale Return #3: Cup"], rows.Select(r => r.Description));
        Assert.Equal(50, rows[2].Credit);
        Assert.Equal(200, rows[3].Debit);
        Assert.Equal(1850, rows[3].Balance);
        Assert.Null(rows[0].Date);
    }

    [Fact] public async Task SupplierPurchasesAreItemisedUnderCredit_AndPaymentsAndReturnsUnderDebit()
    {
        using var db = Db();
        db.PurchaseInvoice.Add(new PurchaseInvoice { PurchaseId = 5, VendorID = "902", BillNo = "B-77", AmountPaid = 1530, PurchaseDate = DateTime.Today });
        db.PurchaseInvoiceBody.AddRange(new PurchaseInvoiceBody { PurchaseId = 5, Descr = "Reel", Quantity = 10, PurPrice = 100 },
            new PurchaseInvoiceBody { PurchaseId = 5, Descr = "Ink", Quantity = 5, PurPrice = 100, DiscAmt = 20 });
        db.PurchaseReturnBody.Add(new PurchaseReturnBody { PurchaseReturnId = 4, Descr = "Ink", Quantity = 1, PurPrice = 100, Total = 100 });
        db.AccountLedger.AddRange(
            new AccountLedger { PartyId = 902, EntryDate = DateTime.Today, TransactionType = TransactionTypes.PurchaseInvoice, ReferenceId = 5, Description = "Purchase Invoice #5 | Bill: B-77", Credit = 1530 },
            new AccountLedger { PartyId = 902, EntryDate = DateTime.Today.AddHours(1), TransactionType = TransactionTypes.DebitNote, ReferenceId = 4, Description = "Purchase Return #4", Debit = 100 },
            new AccountLedger { PartyId = 902, EntryDate = DateTime.Today.AddHours(2), TransactionType = TransactionTypes.Payment, ReferenceId = 1, Description = "Cash Payment | Invoice #5", Debit = 400 });
        await db.SaveChangesAsync();

        var result = await Ledger(db, 902);
        var sheet = result.GetProperty("sheet").EnumerateArray().ToList();
        Assert.Equal(["Reel", "Ink", "Invoice charges / discount", "Purchase Return #4: Ink", "Cash Payment | Invoice #5"], sheet.Select(r => r.GetProperty("description").GetString()));
        Assert.Equal([1000m, 480m, 50m, 0m, 0m], sheet.Select(r => r.GetProperty("credit").GetDecimal()));
        Assert.Equal([0m, 0m, 0m, 100m, 400m], sheet.Select(r => r.GetProperty("debit").GetDecimal()));
        Assert.All(sheet.Take(3), r => Assert.Equal("B-77", r.GetProperty("reference").GetString()));
        Assert.Equal(1030, sheet[^1].GetProperty("balance").GetDecimal());
        Assert.Equal(1030, result.GetProperty("summary").GetProperty("signedBalance").GetDecimal());
    }
}
