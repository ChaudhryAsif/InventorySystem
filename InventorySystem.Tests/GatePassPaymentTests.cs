using System.Security.Claims;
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

// Payment Mode on the gate pass: anything but Credit records the full amount as received (Outward) or paid (Inward).
public class GatePassPaymentTests
{
    private static ApplicationDbContext Db()
    {
        var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)).Options);
        db.Database.EnsureCreated();
        db.Parties.AddRange(new Party { PartyId = 901, PartyName = "Plain Co", PartyType = "customer", Status = "active" },
            new Party { PartyId = 950, PartyName = "Paper Mill", PartyType = "supplier", Status = "active" });
        db.SaveChanges(); return db;
    }
    private static GatePassController Gate(ApplicationDbContext db)
        => new(db, null, new LedgerPostingService(db, new AccountService(db)), Options.Create(new AccountingOptions { PostToGeneralLedger = true }))
        { ControllerContext = new() { HttpContext = new DefaultHttpContext { User = new(new ClaimsIdentity([new Claim(ClaimTypes.Name, "QA")], "QA")) } } };
    private static GatePass Pass(string direction, int mode, decimal qty = 100) => new()
    {
        Direction = direction, PartyId = direction == "Inward" ? 950 : 901, PartyName = "Party", BranchId = 1, PassDate = new DateTime(2026, 12, 2), PaymentMode = mode,
        Lines = [new() { Description = "Goods", Unit = "pcs", UnitPrice = 150, TotalQuantity = qty }]
    };
    private static string Type(string direction) => direction == "Inward" ? "supplier" : "customer";
    private static int Head(ApplicationDbContext db, string code) => db.AccountHeads.Single(a => a.AccountCode == code).AccountHeadId;

    [Theory]
    [InlineData("Outward", 1, "Cash", "1101")][InlineData("Outward", 2, "Cheque", "1102")][InlineData("Outward", 3, "Bank Transfer", "1102")]
    [InlineData("Inward", 1, "Cash", "1101")][InlineData("Inward", 2, "Cheque", "1102")][InlineData("Inward", 3, "Bank Transfer", "1102")]
    public async Task APaidPass_ChargesAndRecordsThePayment_SoNothingIsLeftOwing(string direction, int mode, string label, string cashCode)
    {
        using var db = Db(); Assert.IsType<OkObjectResult>(await Gate(db).Save(Pass(direction, mode)));
        var inward = direction == "Inward"; var party = inward ? 950 : 901;
        var pass = await db.GatePasses.SingleAsync(); Assert.Equal(mode, pass.PaymentMode);
        var voucher = await db.PaymentVoucher.SingleAsync();
        Assert.Equal(pass.Id, voucher.GatePassId); Assert.Equal(inward ? "Payment" : "Receipt", voucher.VoucherType); Assert.Equal(label, voucher.PaymentMode); Assert.Equal(15000, voucher.Amount);
        Assert.Equal(pass.PassDate, voucher.VoucherDate); Assert.Equal(party, voucher.PartyId);
        var paid = await db.AccountLedger.SingleAsync(l => l.TransactionType == (inward ? TransactionTypes.Payment : TransactionTypes.Receipt));
        Assert.Equal(voucher.VoucherId, paid.ReferenceId); Assert.Equal(15000, inward ? paid.Debit : paid.Credit); Assert.Contains(pass.PassNumber!, paid.Description);
        Assert.Empty(await new AccountService(db).GetOutstandingReportAsync(Type(direction)));
        // One voucher in the general ledger: the charge and the payment, balanced.
        var gl = await db.GeneralLedger.Where(g => g.VoucherId == pass.GLVoucherId).ToListAsync();
        Assert.Equal(4, gl.Count); Assert.Equal(gl.Sum(g => g.Debit), gl.Sum(g => g.Credit));
        var cash = gl.Single(g => g.AccountHeadId == Head(db, cashCode)); Assert.Equal(15000, inward ? cash.Credit : cash.Debit);
    }

    [Theory][InlineData("Outward")][InlineData("Inward")]
    public async Task ACreditPass_RecordsNoPayment(string direction)
    {
        using var db = Db(); Assert.IsType<OkObjectResult>(await Gate(db).Save(Pass(direction, 0)));
        Assert.Empty(await db.PaymentVoucher.ToListAsync()); Assert.Single(await db.AccountLedger.ToListAsync());
        Assert.Equal(15000, (await new AccountService(db).GetOutstandingReportAsync(Type(direction))).Single().Balance);
        Assert.Equal(2, await db.GeneralLedger.CountAsync(g => g.VoucherId == db.GatePasses.Single().GLVoucherId));
    }

    [Theory][InlineData("Outward")][InlineData("Inward")]
    public async Task EditingChangesThePayment_AndCancellingRemovesIt(string direction)
    {
        using var db = Db(); var c = Gate(db); var model = Pass(direction, 1); Assert.IsType<OkObjectResult>(await c.Save(model));
        var saved = await db.GatePasses.SingleAsync();
        // Cash to Credit: the payment goes, the amount is owed again.
        model.Id = saved.Id; model.Revision = saved.Revision; model.PaymentMode = 0;
        Assert.IsType<OkObjectResult>(await c.Save(model));
        Assert.Empty(await db.PaymentVoucher.Where(v => !v.IsVoid).ToListAsync()); Assert.True((await db.PaymentVoucher.IgnoreQueryFilters().SingleAsync()).IsVoid);
        Assert.Equal(15000, (await new AccountService(db).GetOutstandingReportAsync(Type(direction))).Single().Balance);
        // Credit to Cheque with a new quantity: paid again for the new amount.
        model.Revision = saved.Revision; model.PaymentMode = 2; model.Lines[0].TotalQuantity = 40;
        Assert.IsType<OkObjectResult>(await c.Save(model));
        var live = await db.PaymentVoucher.SingleAsync(v => !v.IsVoid); Assert.Equal(6000, live.Amount); Assert.Equal("Cheque", live.PaymentMode);
        Assert.Empty(await new AccountService(db).GetOutstandingReportAsync(Type(direction)));
        var current = await db.GatePasses.SingleAsync();
        Assert.IsType<OkObjectResult>(await c.Cancel(new GatePassController.CancelRequest { Id = current.Id, Revision = current.Revision, Reason = "Entered twice" }));
        Assert.Empty(await db.AccountLedger.ToListAsync()); Assert.All(await db.PaymentVoucher.IgnoreQueryFilters().ToListAsync(), v => Assert.True(v.IsVoid));
        Assert.Null((await db.GatePasses.SingleAsync()).GLVoucherId);
    }

    [Fact] public async Task AnUnknownPaymentMode_IsRefused()
    {
        using var db = Db(); Assert.IsType<BadRequestObjectResult>(await Gate(db).Save(Pass("Outward", 7))); Assert.Empty(db.GatePasses);
    }

    [Fact] public async Task TheStatement_ShowsTheChargeAndTheReceipt()
    {
        using var db = Db(); Assert.IsType<OkObjectResult>(await Gate(db).Save(Pass("Outward", 1)));
        var rows = await new AccountService(db).GetPartyStatementAsync(901, null, null);
        Assert.Contains(rows, r => r.TransactionType == TransactionTypes.GatePass && r.Debit == 15000);
        Assert.Contains(rows, r => r.TransactionType == TransactionTypes.Receipt && r.Credit == 15000);
        Assert.Equal(0, rows.Last().Balance);
    }
}
