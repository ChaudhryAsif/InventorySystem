using InventorySystem.Core.Models;
using InventorySystem.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace InventorySystem.Controllers;

// SuperAdmin catch-up: gate passes that never reached accounts are listed, then posted one by one on request.
public partial class GatePassController
{
    // Status is "ready", "check" (can be posted after a look) or "blocked".
    public sealed record MissingPass(int Id, string PassNumber, string PassDate, string Party, decimal Amount, string Status, string Note);
    public sealed class PostPassesRequest { public DateTime From { get; set; } public string Direction { get; set; } = "Outward"; public List<int>? Ids { get; set; } }

    [HttpGet, Authorize(Roles = "SuperAdmin")]
    public async Task<IActionResult> MissingFromAccounts(DateTime from, string direction = "Outward")
        => from.Year < 2000 || !DirectionValid(direction) ? BadRequest(new { success = false, message = "Choose the starting date." })
            : Json(new { success = true, passes = await FindMissingAsync(from.Date, direction) });

    [HttpPost, Authorize(Roles = "SuperAdmin")]
    public async Task<IActionResult> PostToAccounts([FromBody] PostPassesRequest? request)
    {
        if (request?.Ids is not { Count: > 0 } || request.From.Year < 2000 || !DirectionValid(request.Direction)) return BadRequest(new { success = false, message = "Tick the gate passes to post." });
        var ids = request.Ids.Distinct().ToList();
        await using var tx = await db.Database.BeginAtomicTransactionAsync();
        var current = "";
        try
        {
            var open = (await FindMissingAsync(request.From.Date, request.Direction)).Where(p => p.Status != "blocked").Select(p => p.Id).ToHashSet();
            if (!ids.All(open.Contains)) return BadRequest(new { success = false, message = "Some gate passes changed or are already in accounts. Reload the list." });
            var passes = await db.GatePasses.Include(g => g.Lines).Where(g => ids.Contains(g.Id)).OrderBy(g => g.PassDate).ThenBy(g => g.Id).ToListAsync();
            var prices = await DefaultPricesAsync(passes, request.Direction);
            foreach (var pass in passes)
            {
                current = pass.PassNumber;
                // The same rule as saving the pass: a line without a price takes the sale (Outward) or last purchase (Inward) price.
                foreach (var line in pass.Lines.Where(l => l.UnitPrice == null && l.ItemId != null))
                    if (prices.TryGetValue(line.ItemId!.Value, out var price)) line.UnitPrice = price;
                await PostPassAsync(pass);
                if (!await db.AccountLedger.AnyAsync(l => l.TransactionType == TransactionTypes.GatePass && l.ReferenceId == pass.Id && !l.IsVoid))
                    throw new InvalidOperationException("It could not be posted.");
            }
            await tx.CommitAsync();
            logger?.LogInformation("Gate passes {Ids} posted to accounts by {User}", string.Join(",", ids), User.Identity?.Name);
            return Ok(new { success = true, message = $"{passes.Count} gate pass(es) posted to accounts." });
        }
        catch (InvalidOperationException ex)
        {
            await tx.RollbackAsync();
            return BadRequest(new { success = false, message = $"{current}: {ex.Message} Nothing was posted.".TrimStart(':', ' ') });
        }
    }

    private async Task<Dictionary<long, decimal>> DefaultPricesAsync(List<GatePass> passes, string direction)
    {
        var itemIds = passes.SelectMany(g => g.Lines).Where(l => l.ItemId != null).Select(l => l.ItemId!.Value).Distinct().ToList();
        if (direction == "Inward") return await InventorySystem.Models.InwardParties.PurchasePricesAsync(db, itemIds);
        return await db.Items.AsNoTracking().Where(i => itemIds.Contains(i.ItemID) && i.SalePrice != null).ToDictionaryAsync(i => (long)i.ItemID, i => i.SalePrice!.Value);
    }

    private async Task<List<MissingPass>> FindMissingAsync(DateTime from, string direction)
    {
        var inward = direction == "Inward";
        var passes = await db.GatePasses.AsNoTracking().Include(g => g.Lines)
            .Where(g => g.Direction == direction && !g.IsCancelled && g.PassDate >= from
                && !db.AccountLedger.Any(l => l.TransactionType == TransactionTypes.GatePass && l.ReferenceId == g.Id && !l.IsVoid))
            .OrderBy(g => g.PassDate).ThenBy(g => g.Id).ToListAsync();
        var passIds = passes.Select(g => g.Id).ToList();
        var prices = await DefaultPricesAsync(passes, direction);
        var groupIds = passes.Where(g => g.GroupId != null).Select(g => g.GroupId!.Value).Distinct().ToList();
        var groups = await db.ItemCategory.AsNoTracking().Where(g => groupIds.Contains(g.CategoryId)).ToDictionaryAsync(g => g.CategoryId);
        var parties = await db.Parties.AsNoTracking().Select(p => new { p.PartyId, p.PartyName, p.PartyCode }).ToListAsync();

        // Sale invoices that charged an account themselves, with the gate passes and items on each (Outward only).
        var posted = await db.SaleInvoice.AsNoTracking().Where(s => !inward).Where(s => s.GLVoucherId != null
            || db.AccountLedger.Any(l => l.TransactionType == TransactionTypes.SaleInvoice && l.ReferenceId == s.SaleId && !l.IsVoid))
            .Where(s => s.SaleDate >= from || s.GatePassId != null && passIds.Contains(s.GatePassId.Value)
                || db.SaleInvoiceGatePasses.Any(k => k.SaleId == s.SaleId && passIds.Contains(k.GatePassId)))
            .Select(s => new { s.SaleId, s.CustomerID, s.GatePassId, s.SaleDate }).ToListAsync();
        var saleIds = posted.Select(s => s.SaleId).ToList();
        var links = await db.SaleInvoiceGatePasses.AsNoTracking().Where(k => saleIds.Contains(k.SaleId)).Select(k => new { k.SaleId, k.GatePassId }).ToListAsync();
        // Purchase invoices that credited the supplier themselves, with their items (Inward only).
        var purchases = await db.PurchaseInvoice.AsNoTracking().Where(p => inward && p.PurchaseDate >= from
                && db.AccountLedger.Any(l => l.TransactionType == TransactionTypes.PurchaseInvoice && l.ReferenceId == p.PurchaseId && !l.IsVoid))
            .Select(p => new { p.PurchaseId, p.VendorID }).ToListAsync();
        var purchaseIds = purchases.Select(p => p.PurchaseId).ToList();
        var bought = await db.PurchaseInvoiceBody.AsNoTracking().Where(b => purchaseIds.Contains(b.PurchaseId) && b.Itemid != null).Select(b => new { b.PurchaseId, ItemId = b.Itemid!.Value }).ToListAsync();
        var sold = await db.SaleInvoiceBody.AsNoTracking().Where(b => saleIds.Contains(b.SaleId) && b.ItemId != null).Select(b => new { b.SaleId, ItemId = (long)b.ItemId!.Value }).ToListAsync();

        return passes.Select(pass =>
        {
            var group = pass.PartyId == null && pass.GroupId != null && groups.TryGetValue(pass.GroupId.Value, out var found) ? found : null;
            var prefix = group?.GroupType == "RawMaterial" ? "RAW-GROUP:" : "FG-GROUP:";
            var account = pass.PartyId ?? (group == null ? null : parties.FirstOrDefault(p => p.PartyCode == prefix + group.CategoryId)?.PartyId);
            var name = pass.PartyId != null ? parties.FirstOrDefault(p => p.PartyId == pass.PartyId)?.PartyName ?? pass.PartyName : group?.CategoryName ?? pass.PartyName;
            var lines = pass.Lines.Where(l => l.TotalQuantity > 0)
                .Select(l => (l.TotalQuantity, Price: l.UnitPrice ?? (l.ItemId != null && prices.TryGetValue(l.ItemId.Value, out var p) ? p : 0))).ToList();
            var amount = Math.Round(lines.Sum(l => l.TotalQuantity * l.Price), 2);
            var unpriced = lines.Count(l => l.Price <= 0);

            MissingPass Row(string status, string note) => new(pass.Id, pass.PassNumber, pass.PassDate.ToString("yyyy-MM-dd"), name, amount, status, note);
            var billed = posted.FirstOrDefault(s => s.GatePassId == pass.Id || links.Any(k => k.SaleId == s.SaleId && k.GatePassId == pass.Id));
            if (billed != null) return Row("blocked", $"Already charged by sale invoice #{billed.SaleId}.");
            var usable = pass.PartyId != null || group is { GroupType: "RawMaterial" } || group is { GroupType: "FinishedGoods", IsActive: true };
            if (!usable) return Row("blocked", group == null ? (inward ? "No supplier. Edit the pass and select one." : "No customer. Edit the pass and select one.") : "The customer group is inactive.");
            if (amount <= 0) return Row("blocked", "No price. Edit the pass and enter unit prices.");

            var checks = new List<string>();
            // An invoice made without choosing any pass may already have charged the same goods.
            var items = pass.Lines.Where(l => l.ItemId != null).Select(l => l.ItemId!.Value).ToHashSet();
            var similar = account == null ? [] : posted.Where(s => s.SaleDate >= from && s.GatePassId == null && s.CustomerID == account.Value.ToString()
                && !links.Any(k => k.SaleId == s.SaleId) && (items.Count == 0 || sold.Any(b => b.SaleId == s.SaleId && items.Contains(b.ItemId)))).Select(s => "#" + s.SaleId).ToList();
            if (similar.Count > 0) checks.Add($"Possible double charge: sale invoice {string.Join(", ", similar)} may cover these goods.");
            // A purchase invoice posted before the Inward gate pass took over may already have credited the supplier.
            var purchased = account == null ? [] : purchases.Where(p => p.VendorID == account.Value.ToString()
                && (items.Count == 0 || bought.Any(b => b.PurchaseId == p.PurchaseId && items.Contains(b.ItemId)))).Select(p => "#" + p.PurchaseId).ToList();
            if (purchased.Count > 0) checks.Add($"Possible double charge: purchase invoice {string.Join(", ", purchased)} may cover these goods.");
            if (unpriced > 0) checks.Add($"{unpriced} line(s) have no price and will not be charged.");
            return checks.Count > 0 ? Row("check", string.Join(" ", checks)) : Row("ready", "Ready to post.");
        }).ToList();
    }
}
