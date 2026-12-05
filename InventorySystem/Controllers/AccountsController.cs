using InventorySystem.Core.Models;
using InventorySystem.Core.Services;
using InventorySystem.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace InventorySystem.Controllers
{
    [Authorize]
    public partial class AccountsController : Controller
    {
        private readonly ApplicationDbContext _db;
        private readonly IAccountService _accounts;

        public AccountsController(ApplicationDbContext db, IAccountService accounts)
        {
            _db = db;
            _accounts = accounts;
        }

        // ═══════════════════════════════════════════════════════════════════════
        // CHART OF ACCOUNTS
        // ═══════════════════════════════════════════════════════════════════════

        [HttpGet]
        public IActionResult ChartOfAccounts() => View();

        [HttpGet]
        public async Task<IActionResult> GetChartOfAccounts()
        {
            var list = await _accounts.GetChartOfAccountsAsync();
            return Json(new
            {
                success = true,
                data = list.Select(a => new {
                    a.AccountHeadId,
                    a.AccountCode,
                    a.AccountName,
                    a.AccountType,
                    a.Level,
                    a.NormalBalance,
                    a.IsPostable,
                    a.IsSystem,
                    a.IsActive,
                    a.OpeningBalance,
                    a.OpeningBalanceType,
                    a.ParentId,
                    parentName = a.Parent?.AccountName ?? ""
                })
            });
        }

        [HttpPost]
        public async Task<IActionResult> SaveAccountHead([FromBody] AccountHead model)
        {
            var result = await _accounts.SaveAccountHeadAsync(model);
            return Json(new { result.success, result.message });
        }

        [HttpPost]
        public async Task<IActionResult> DeleteAccountHead([FromBody] int id)
        {
            var result = await _accounts.DeleteAccountHeadAsync(id);
            return Json(new { result.success, result.message });
        }

        // ═══════════════════════════════════════════════════════════════════════
        // VOUCHERS
        // ═══════════════════════════════════════════════════════════════════════

        [HttpGet] public IActionResult PaymentVoucher() => View("Settlement", "Payment");
        [HttpGet] public IActionResult ReceiptVoucher() => View("Settlement", "Receipt");
        [HttpGet] public IActionResult JournalVoucher() => View("Voucher", "JV");
        [HttpGet] public IActionResult ContraVoucher() => View("Voucher", "CV");
        [HttpGet] public IActionResult VoucherList() => View();

        [HttpGet]
        public async Task<IActionResult> GetVouchers(string? type, DateTime? from, DateTime? to, int page = 1, int pageSize = 200)
        {
            var (paged, totalCount) = await _accounts.GetVoucherPageAsync(type, from, to, page, pageSize);
            return Json(new
            {
                success = true,
                totalCount,
                page,
                pageSize,
                data = paged.Select(v => new {
                    isSystem = v.CreatedBy == "system",
                    v.VoucherId,
                    v.VoucherNo,
                    v.VoucherType,
                    v.TotalAmount,
                    voucherDate = v.VoucherDate.ToString("yyyy-MM-dd"),
                    partyName = v.Party?.PartyName ?? "-",
                    v.PaymentMode,
                    v.ReferenceNo,
                    v.Narration,
                    v.Status
                })
            });
        }

        [HttpGet]
        public async Task<IActionResult> GetVoucher(int id)
        {
            var v = await _accounts.GetVoucherAsync(id);
            if (v == null) return Json(new { success = false, message = "Not found." });
            // Return the screen's fields, not EF navigation graphs with back references.
            return Json(new { success = true, data = new {
                v.VoucherId, v.VoucherNo, v.VoucherType, v.VoucherDate, v.TotalAmount,
                v.PartyId, partyName = v.Party?.PartyName, v.PaymentMode, v.ReferenceNo,
                v.Narration, v.Status, v.BranchId, v.IsVoid, v.CreatedBy, v.CreatedDate,
                details = v.Details.Select(d => new {
                    d.VoucherDetailId, d.VoucherId, d.AccountHeadId,
                    accountCode = d.AccountHead?.AccountCode, accountName = d.AccountHead?.AccountName,
                    d.PartyId, partyName = d.Party?.PartyName, d.Debit, d.Credit, d.Narration
                })
            } });
        }

        [HttpPost]
        public async Task<IActionResult> SaveVoucher([FromBody] Voucher model)
        {
            model.CreatedBy = User.Identity?.Name ?? "system";
            var result = await _accounts.SaveVoucherAsync(model);
            return Json(new { result.success, result.message, result.voucherId });
        }

        [HttpPost]
        public async Task<IActionResult> VoidVoucher([FromBody] int id)
        {
            // Purchase and sale entries follow their invoice; cancel the invoice instead.
            if (await _db.Vouchers.AnyAsync(v => v.VoucherId == id && v.CreatedBy == "system"))
                return Json(new { success = false, message = "This entry was made by a purchase or sale. Cancel the invoice instead." });
            var result = await _accounts.VoidVoucherAsync(id);
            return Json(new { result.success, result.message });
        }

        [HttpPost]
        public async Task<IActionResult> ApproveVoucher([FromBody] int id)
        {
            var result = await _accounts.ApproveVoucherAsync(id);
            return Json(new { result.success, result.message });
        }

        [HttpPost]
        public async Task<IActionResult> PostVoucher([FromBody] int id)
        {
            var result = await _accounts.PostVoucherAsync(id);
            return Json(new { result.success, result.message });
        }

        [HttpGet]
        public async Task<IActionResult> GetNextVoucherNo(string type, DateTime? date = null)
        {
            var no = await _accounts.GenerateVoucherNoAsync(type, date ?? DateTime.Today);
            return Json(new { success = true, voucherNo = no });
        }

        // ═══════════════════════════════════════════════════════════════════════
        // LEDGER VIEW
        // ═══════════════════════════════════════════════════════════════════════

        [HttpGet] public IActionResult GeneralLedgerView() => View();
        [HttpGet] public IActionResult PartyLedger() => View();

        [HttpGet]
        public async Task<IActionResult> GetGeneralLedger(int accountHeadId, DateTime? from, DateTime? to)
        {
            var account = await _db.AccountHeads.AsNoTracking().SingleOrDefaultAsync(a => a.AccountHeadId == accountHeadId);
            if (account == null) return NotFound(new { success = false, message = "Account not found." });

            // Opening = the account's saved opening balance + every entry before the From date, so the running balance carries forward.
            var opening = account.OpeningBalanceType == "Credit" ? -account.OpeningBalance : account.OpeningBalance;
            if (from.HasValue)
                opening += await _db.GeneralLedger.Where(g => !g.IsVoid && g.AccountHeadId == accountHeadId && g.VoucherDate < from.Value.Date)
                    .SumAsync(g => (decimal?)(g.Debit - g.Credit)) ?? 0;

            var entries = await _accounts.GetAccountLedgerAsync(accountHeadId, from, to);
            decimal running = opening;
            var rows = entries.Select(e => {
                running += e.Debit - e.Credit;
                return new
                {
                    date = e.VoucherDate.ToString("yyyy-MM-dd"),
                    e.VoucherNo,
                    e.VoucherType,
                    narration = e.Narration,
                    partyName = e.Party?.PartyName ?? "",
                    e.Debit,
                    e.Credit,
                    balance = running
                };
            }).ToList();

            return Json(new
            {
                success = true,
                data = rows,
                summary = new { opening, totalDebit = entries.Sum(e => e.Debit), totalCredit = entries.Sum(e => e.Credit), closing = running }
            });
        }

        // Accounts worth opening in the ledger: they have entries or an opening balance.
        [HttpGet]
        public async Task<IActionResult> GetLedgerAccounts()
        {
            var accounts = await _db.AccountHeads.AsNoTracking()
                .Where(a => a.Level == 3 && a.IsActive
                    && (a.OpeningBalance != 0 || _db.GeneralLedger.Any(g => g.AccountHeadId == a.AccountHeadId && !g.IsVoid)))
                .OrderBy(a => a.AccountCode)
                .Select(a => new { a.AccountHeadId, a.AccountCode, a.AccountName })
                .ToListAsync();
            return Json(new { success = true, data = accounts });
        }

        [HttpGet]
        public async Task<IActionResult> GetPartyStatement(int partyId, DateTime? from, DateTime? to)
        {
            var rows = await _accounts.GetPartyStatementAsync(partyId, from, to);
            return Json(new { success = true, data = rows });
        }

        [HttpPost]
        public async Task<IActionResult> SavePayment([FromBody] InventorySystem.Models.PartyPaymentRequest model)
        {
            if (model.Direction is not ("Receipt" or "Payment") || model.Mode is not ("Cash" or "Bank Transfer") || model.Amount <= 0 || model.Amount > 100000000 || model.Amount != decimal.Round(model.Amount, 2) || model.Reference?.Length > 100 || model.Date.Year < 2000 || model.Date.Date > DateTime.Today.AddDays(1))
                return BadRequest(new { success = false, message = "Enter a valid payment, amount and date." });
            var party = await _db.Parties.SingleOrDefaultAsync(p => p.PartyId == model.PartyId && p.Status != "inactive");
            if (party == null || party.PartyType is not ("supplier" or "customer" or "both"))
                return BadRequest(new { success = false, message = "Select an active customer or supplier for this payment." });
            var statement = await _accounts.GetPartyStatementAsync(party.PartyId, null, null);
            var balance = statement.LastOrDefault()?.Balance ?? 0;
            var position = PartyBalanceService.Position(party.PartyType, balance);
            // More than the balance (or any amount for a cleared party) is kept as an advance, so only the wrong direction is refused.
            if (position.Amount != 0 && (model.Direction == "Receipt") != (position.BalanceType == "Receivable"))
                return BadRequest(new { success = false, message = position.BalanceType == "Receivable" ? "Use Receive Money for this balance." : "Use Pay Money for this balance." });
            var advance = model.Amount - position.Amount;
            var cash = await _db.AccountHeads.SingleAsync(a => a.AccountCode == (model.Mode == "Cash" ? "1101" : "1102"));
            var control = await _db.AccountHeads.SingleAsync(a => a.AccountCode == position.ControlCode);
            var receipt = model.Direction == "Receipt";
            var voucher = new Voucher { VoucherType = receipt ? "RV" : "PV", VoucherDate = model.Date, PartyId = model.PartyId,
                PaymentMode = model.Mode, ReferenceNo = model.Reference, BranchId = model.BranchId,
                Narration = (position.IsRefund ? receipt ? "Supplier refund received" : "Customer refund paid" : receipt ? "Customer collection" : "Supplier payment") + (advance > 0 ? $" (includes advance of {advance:N2})" : "") + (string.IsNullOrWhiteSpace(model.Reference) ? "" : " | " + model.Reference),
                CreatedBy = User.Identity?.Name,
                Details = [new() { AccountHeadId = cash.AccountHeadId, Debit = receipt ? model.Amount : 0, Credit = receipt ? 0 : model.Amount },
                    new() { AccountHeadId = control.AccountHeadId, PartyId = model.PartyId, Debit = receipt ? 0 : model.Amount, Credit = receipt ? model.Amount : 0 }] };
            var result = await _accounts.SaveVoucherAsync(voucher);
            return result.success ? Ok(new { success = true, message = "Payment recorded.", id = result.voucherId })
                : BadRequest(new { success = false, message = result.message });
        }

        // ── Party Ledger (used by PartyLedger.cshtml) ─────────────────
        [HttpGet]
        public async Task<IActionResult> GetLedger(int partyId, DateTime? from = null, DateTime? to = null)
        {
            var party = await _db.Parties.FindAsync(partyId);
            if (party == null) return Json(new { success = false, message = "Party not found." });

            var fromDate = from ?? DateTime.MinValue;
            var toDate   = to.HasValue ? to.Value.Date.AddDays(1).AddTicks(-1) : DateTime.MaxValue;

            var entries = await _accounts.GetPartyStatementAsync(partyId, from, to);
            var runningBalance = entries.LastOrDefault()?.Balance ?? 0;
            var position = PartyBalanceService.Position(party.PartyType, runningBalance);
            var rows = entries.Select(e => new { date = e.Date.ToString("yyyy-MM-dd"), description = e.Description,
                transactionType = e.TransactionType, debit = e.Debit, credit = e.Credit, balance = e.Balance, refNo = e.VoucherNo }).ToList();
            var totalDebit = entries.Sum(e => e.Debit); var totalCredit = entries.Sum(e => e.Credit);
            // The statement is shown as the client's own sheet, one line per item.
            var sheet = (await new PartySheetService(_db).RowsAsync(entries, party.PartyType == "supplier"))
                .Select(r => new { date = r.Date?.ToString("yyyy-MM-dd"), description = r.Description, quantity = r.Quantity, rate = r.Rate,
                    debit = r.Debit, credit = r.Credit, balance = r.Balance, reference = r.Reference }).ToList();

            return Json(new
            {
                success = true,
                data    = rows,
                sheet,
                summary = new
                {
                    totalDebit,
                    totalCredit,
                    balance     = position.Amount,
                    signedBalance = runningBalance,
                    balanceType = position.BalanceType,
                    isRefund = position.IsRefund,
                    balanceDescription = position.Description,
                    status = position.Amount == 0 ? "Cleared" : position.IsRefund ? "Refund due" : "Outstanding",
                    partyName   = party.PartyName,
                    partyType   = party.PartyType,
                    phone       = party.Phone,
                    address     = party.Address
                }
            });
        }

        // ═══════════════════════════════════════════════════════════════════════
        // REPORTS
        // ═══════════════════════════════════════════════════════════════════════

        [HttpGet] public IActionResult TrialBalance() => View();
        [HttpGet] public IActionResult ProfitAndLoss() => View();
        [HttpGet] public IActionResult BalanceSheet() => View();

        [HttpGet]
        public async Task<IActionResult> GetTrialBalance(DateTime? asOf)
        {
            var result = await _accounts.GetTrialBalanceAsync(asOf ?? DateTime.Today);
            return Json(new { success = true, data = result });
        }

        [HttpGet]
        public async Task<IActionResult> GetProfitLoss(DateTime? from, DateTime? to)
        {
            var result = await _accounts.GetProfitLossAsync(
                from ?? new DateTime(DateTime.Today.Year, 1, 1),
                to ?? DateTime.Today);
            return Json(new { success = true, data = result });
        }

        [HttpGet]
        public async Task<IActionResult> GetBalanceSheet(DateTime? asOf)
        {
            var result = await _accounts.GetBalanceSheetAsync(asOf ?? DateTime.Today);
            return Json(new { success = true, data = result });
        }

        // ═══════════════════════════════════════════════════════════════════════
        // HELPERS (kept from original)
        // ═══════════════════════════════════════════════════════════════════════

        [HttpGet]
        public async Task<IActionResult> GetParties(string? type = null)
        {
            var query = _db.Parties.AsQueryable();
            if (!string.IsNullOrEmpty(type))
                query = query.Where(p => p.PartyType == type || p.PartyType == "both");

            var parties = await query
                .Where(p => p.Status != "inactive")
                .Select(p => new { value = p.PartyId, text = p.PartyName, p.PartyType, phone = p.Phone ?? "" })
                .OrderBy(p => p.text)
                .ToListAsync();

            return Json(new { success = true, data = parties });
        }

        // Parties with an amount to settle in one direction, for the Pay Money / Receive Money picker.
        // Uses the same statement balance and rule as SavePayment, so the list always agrees with what can be saved.
        // all=true also lists the other active parties (cleared, or due the other way) so they can be found and checked, never saved here.
        [HttpGet]
        public async Task<IActionResult> GetSettlementParties(string direction, bool all = false)
        {
            if (direction is not ("Receipt" or "Payment"))
                return BadRequest(new { success = false, message = "Direction must be Receipt or Payment." });
            var wanted = direction == "Receipt" ? "Receivable" : "Payable";
            var parties = await _db.Parties
                .Where(p => p.Status != "inactive" && (p.PartyType == "supplier" || p.PartyType == "customer" || p.PartyType == "both"))
                .OrderBy(p => p.PartyName)
                .Select(p => new { p.PartyId, p.PartyName, p.PartyType, p.Phone })
                .ToListAsync();
            var due = new List<object>(); var rest = new List<object>();
            foreach (var party in parties)
            {
                var statement = await _accounts.GetPartyStatementAsync(party.PartyId, null, null);
                var position = PartyBalanceService.Position(party.PartyType, statement.LastOrDefault()?.Balance ?? 0);
                var status = position.Amount == 0 ? "cleared" : position.BalanceType == wanted ? "due" : "other";
                if (status != "due" && !all) continue;
                (status == "due" ? due : rest).Add(new { id = party.PartyId, name = party.PartyName, partyType = party.PartyType, phone = party.Phone ?? "",
                    amount = position.Amount, isRefund = position.IsRefund, description = position.Description, status });
            }
            // Parties that can be settled here come first; the rest follow in name order.
            return Json(new { success = true, data = due.Concat(rest) });
        }

        [HttpGet]
        public async Task<IActionResult> GetPostableAccounts()
        {
            var accounts = await _db.AccountHeads
                .Where(a => a.Level == 3 && a.IsActive)
                .OrderBy(a => a.AccountCode)
                .Select(a => new { a.AccountHeadId, a.AccountCode, a.AccountName, a.AccountType })
                .ToListAsync();
            return Json(new { success = true, data = accounts });
        }

        // ═══════════════════════════════════════════════════════════════════════
        // CASH BOOK
        // ═══════════════════════════════════════════════════════════════════════

        [HttpGet] public IActionResult CashBook() => View();

        [HttpGet]
        public async Task<IActionResult> GetCashBook(DateTime? from, DateTime? to)
        {
            var result = await _accounts.GetCashBookAsync(
                from ?? new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1),
                to ?? DateTime.Today);
            return Json(new { success = true, data = result });
        }

        // ═══════════════════════════════════════════════════════════════════════
        // AGING REPORT
        // ═══════════════════════════════════════════════════════════════════════

        [HttpGet] public IActionResult AgingReport() => View();

        [HttpGet]
        public async Task<IActionResult> GetAgingReport(string partyType = "all", DateTime? asOf = null)
        {
            var result = await _accounts.GetAgingReportAsync(partyType, asOf ?? DateTime.Today);
            return Json(new { success = true, data = result });
        }

        // ═══════════════════════════════════════════════════════════════════════
        // CASH FLOW STATEMENT
        // ═══════════════════════════════════════════════════════════════════════

        [HttpGet] public IActionResult CashFlow() => View();

        [HttpGet]
        public async Task<IActionResult> GetCashFlow(DateTime? from, DateTime? to)
        {
            var result = await _accounts.GetCashFlowAsync(
                from ?? new DateTime(DateTime.Today.Year, 1, 1),
                to ?? DateTime.Today);
            return Json(new { success = true, data = result });
        }

        // ═══════════════════════════════════════════════════════════════════════
        // OUTSTANDING REPORT
        // ═══════════════════════════════════════════════════════════════════════

        [HttpGet] public IActionResult OutstandingReport() => View();

        [HttpGet]
        public async Task<IActionResult> GetOutstandingReport(string partyType = "all")
        {
            var rows = await _accounts.GetOutstandingReportAsync(partyType);
            return Json(new { success = true, data = rows });
        }

        // ═══════════════════════════════════════════════════════════════════════
        // PRINT VOUCHER
        // ═══════════════════════════════════════════════════════════════════════

        [HttpGet]
        public async Task<IActionResult> PrintVoucher(int id)
        {
            var voucher = await _accounts.GetVoucherAsync(id);
            if (voucher == null) return NotFound("Voucher not found.");
            return View(voucher);
        }


        // ═══════════════════════════════════════════════════════════════════════
        // DAY BOOK
        // ═══════════════════════════════════════════════════════════════════════

        [HttpGet] public IActionResult DayBook() => View();

        [HttpGet]
        public async Task<IActionResult> GetDayBook(DateTime? from, DateTime? to)
        {
            var result = await _accounts.GetDayBookAsync(
                from ?? DateTime.Today,
                to ?? DateTime.Today);
            return Json(new { success = true, data = result });
        }

        // ═══════════════════════════════════════════════════════════════════════
        // BANK RECONCILIATION
        // ═══════════════════════════════════════════════════════════════════════

        [HttpGet] public IActionResult BankReconciliation() => View();

        [HttpGet]
        public async Task<IActionResult> GetBankRecon(int accountHeadId, DateTime? from, DateTime? to)
        {
            var result = await _accounts.GetBankReconAsync(accountHeadId, from, to);
            return Json(new { success = true, data = result });
        }

        [HttpPost]
        public async Task<IActionResult> MarkCleared([FromBody] MarkClearedRequest req)
        {
            var result = await _accounts.MarkClearedAsync(req.GlId, req.Cleared);
            return Json(new { result.success, result.message });
        }

        // ═══════════════════════════════════════════════════════════════════════
        // DEBIT NOTE / CREDIT NOTE  (re-use Voucher view with DN / CN type)
        // ═══════════════════════════════════════════════════════════════════════

        [HttpGet] public IActionResult DebitNote() => View("Voucher", "DN");
        [HttpGet] public IActionResult CreditNote() => View("Voucher", "CN");

        // ═══════════════════════════════════════════════════════════════════════
        // OPENING BALANCE
        // ═══════════════════════════════════════════════════════════════════════

        [HttpGet] public IActionResult OpeningBalance() => View();

        [HttpPost]
        public async Task<IActionResult> SaveOpeningBalances([FromBody] List<OpeningBalanceRequest> accounts)
        {
            var result = await _accounts.SaveOpeningBalancesAsync(accounts.Select(a => new AccountHead {
                AccountHeadId = a.AccountHeadId, OpeningBalance = a.OpeningBalance,
                OpeningBalanceType = a.OpeningBalanceType
            }).ToList());
            return Json(new { result.success, result.message });
        }
    }

    public class OpeningBalanceRequest
    {
        public int AccountHeadId { get; set; }
        public decimal OpeningBalance { get; set; }
        public string OpeningBalanceType { get; set; } = "Debit";
    }

    public class MarkClearedRequest
    {
        public long GlId { get; set; }
        public bool Cleared { get; set; }
    }
}