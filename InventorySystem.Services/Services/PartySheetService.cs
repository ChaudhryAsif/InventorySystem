using InventorySystem.Core.Models;
using InventorySystem.Data;
using Microsoft.EntityFrameworkCore;

namespace InventorySystem.Core.Services;

// One statement line in the client's sheet layout: payments sit under Debit, goods under Credit.
public sealed record PartySheetRow(DateTime? Date, string Description, decimal? Quantity, decimal? Rate,
    decimal Debit, decimal Credit, string GatePass)
{
    public decimal Balance { get; set; }
}

// Splits customer statement rows into one line per item. Reads documents only; stored accounts are untouched.
public sealed class PartySheetService(ApplicationDbContext db)
{
    private sealed record Item(string Name, decimal Quantity, decimal? Rate, decimal Amount);

    public async Task<List<PartySheetRow>> RowsAsync(IReadOnlyList<PartyStatementRow> statement)
    {
        List<int> Ids(string type) => statement.Where(r => r.TransactionType == type)
            .Select(r => int.TryParse(r.VoucherNo, out var id) ? id : 0).Where(id => id > 0).Distinct().ToList();
        var passIds = Ids(TransactionTypes.GatePass);
        var saleIds = Ids(TransactionTypes.SaleInvoice);
        var returnIds = Ids(TransactionTypes.CreditNote);

        var passes = await db.GatePasses.IgnoreQueryFilters().AsNoTracking().Include(g => g.Lines)
            .Where(g => passIds.Contains(g.Id)).ToDictionaryAsync(g => g.Id);
        var sales = await db.SaleInvoiceBody.IgnoreQueryFilters().AsNoTracking().Where(b => saleIds.Contains(b.SaleId)).OrderBy(b => b.Srno).ToListAsync();
        var returns = await db.SaleReturnBody.IgnoreQueryFilters().AsNoTracking().Where(b => returnIds.Contains(b.SaleReturnId)).OrderBy(b => b.Srno).ToListAsync();
        var links = await db.SaleInvoiceGatePasses.IgnoreQueryFilters().AsNoTracking().Where(k => saleIds.Contains(k.SaleId))
            .Select(k => new { k.SaleId, k.GatePassId }).ToListAsync();
        var linkIds = links.Select(k => k.GatePassId).ToList();
        var headers = await db.SaleInvoice.IgnoreQueryFilters().AsNoTracking().Where(s => saleIds.Contains(s.SaleId) && s.GatePassId != null)
            .Select(s => new { s.SaleId, GatePassId = s.GatePassId!.Value }).ToListAsync();
        linkIds.AddRange(headers.Select(h => h.GatePassId));
        var linked = await db.GatePasses.IgnoreQueryFilters().AsNoTracking().Where(g => linkIds.Contains(g.Id)).ToDictionaryAsync(g => g.Id);

        var itemIds = sales.Where(b => string.IsNullOrWhiteSpace(b.Descr) && b.ItemId != null).Select(b => (long)b.ItemId!)
            .Concat(returns.Where(b => string.IsNullOrWhiteSpace(b.Descr) && b.ItemId != null).Select(b => (long)b.ItemId!)).Distinct().ToList();
        var names = (await db.Items.IgnoreQueryFilters().AsNoTracking().Select(i => new { Id = (long)i.ItemID, i.ItemName })
            .Where(i => itemIds.Contains(i.Id)).ToListAsync()).ToDictionary(i => i.Id, i => i.ItemName);
        string Name(string? text, long? itemId) => !string.IsNullOrWhiteSpace(text) ? text
            : itemId != null && names.TryGetValue(itemId.Value, out var name) ? name ?? "Item" : "Item";

        var result = new List<PartySheetRow>();
        decimal running = 0;
        void Add(PartySheetRow row) { running += row.Credit - row.Debit; row.Balance = running; result.Add(row); }

        foreach (var row in statement)
        {
            var id = int.TryParse(row.VoucherNo, out var parsed) ? parsed : 0;
            DateTime? date = row.VoucherNo == "OPENING" && row.Date == new DateTime(2000, 1, 1) ? null : row.Date;
            var gatePass = "";
            var items = new List<Item>();
            var prefix = "";
            var goodsOut = true;

            if (row.TransactionType == TransactionTypes.GatePass && passes.TryGetValue(id, out var pass))
            {
                gatePass = pass.PassNumber;
                items = pass.Lines.OrderBy(l => l.SerialNo).ThenBy(l => l.Id)
                    .Select(l => new Item(l.Description, l.TotalQuantity, l.UnitPrice, Math.Round(l.TotalQuantity * (l.UnitPrice ?? 0), 2))).ToList();
                var difference = row.Debit - items.Sum(i => i.Amount);
                // Only rounding is absorbed; lines that no longer match the posted amount are shown as one posted row.
                if (items.Count == 0 || Math.Abs(difference) > 0.01m * items.Count) items = [];
                else items[^1] = items[^1] with { Amount = items[^1].Amount + difference };
            }
            else if (row.TransactionType == TransactionTypes.SaleInvoice)
            {
                gatePass = string.Join(", ", links.Where(k => k.SaleId == id).Select(k => k.GatePassId)
                    .Concat(headers.Where(h => h.SaleId == id).Select(h => h.GatePassId)).Distinct()
                    .Where(linked.ContainsKey).Select(k => linked[k].PassNumber));
                items = sales.Where(b => b.SaleId == id)
                    .Select(b => new Item(Name(b.Descr, b.ItemId), b.Quantity ?? 0, b.SalePrice, b.Total ?? Math.Round((b.Quantity ?? 0) * (b.SalePrice ?? 0), 2))).ToList();
                var difference = row.Debit - items.Sum(i => i.Amount);
                if (items.Count > 0 && difference != 0) items.Add(new Item("Invoice charges / discount", 0, null, difference));
            }
            else if (row.TransactionType == TransactionTypes.CreditNote && row.Description.StartsWith("Sale Return #"))
            {
                goodsOut = false;
                prefix = $"Sale Return #{id}: ";
                items = returns.Where(b => b.SaleReturnId == id)
                    .Select(b => new Item(Name(b.Descr, b.ItemId), b.Quantity ?? 0, b.SalePrice, b.Total ?? Math.Round((b.Quantity ?? 0) * (b.SalePrice ?? 0), 2))).ToList();
                var difference = row.Credit - items.Sum(i => i.Amount);
                if (items.Count > 0 && difference != 0) items.Add(new Item("Return charges / discount", 0, null, difference));
            }

            if (items.Count == 0)
            {
                Add(new PartySheetRow(date, Label(row), null, null, row.Credit, row.Debit, gatePass));
                continue;
            }
            foreach (var item in items)
                Add(new PartySheetRow(date, prefix + item.Name, item.Quantity == 0 ? null : item.Quantity, item.Rate,
                    goodsOut ? 0 : item.Amount, goodsOut ? item.Amount : 0, gatePass));
        }
        return result;
    }

    // A payment saved with a note shows the note, as the client writes it in their sheet.
    private static string Label(PartyStatementRow row)
    {
        var text = row.Description;
        var at = text.IndexOf(" | ", StringComparison.Ordinal);
        if (at >= 0 && (text.StartsWith("Customer collection") || text.StartsWith("Supplier payment"))) return text[(at + 3)..];
        return text;
    }
}
