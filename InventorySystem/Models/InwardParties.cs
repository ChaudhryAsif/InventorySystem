using InventorySystem.Core.Models;
using InventorySystem.Data;
using Microsoft.EntityFrameworkCore;

namespace InventorySystem.Models;

// Who an Inward invoice can be for. Key is a party id, "group:7" for an item group, or "name:..." for a name typed on a gate pass.
public sealed record InwardParty(string Key, string? CustomerId, string Name, string Type, int? PartyId, int? GroupId, string? Phone, string? Address);

public static class InwardParties
{
    private const string Invalid = "Select a valid party for this Inward invoice.";

    private static string Text(int id) => id.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static InwardParty FromParty(Party p) => new(Text(p.PartyId), Text(p.PartyId), p.PartyName, p.PartyType, p.PartyId, null, p.Phone, p.Address);

    private static IQueryable<ItemCategory> Groups(ApplicationDbContext db)
        => db.ItemCategory.AsNoTracking().Where(g => g.IsActive != false && (g.GroupType == "RawMaterial" || g.GroupType == "FinishedGoods"));

    // The group a party account stands for: the account made for a group, or a party carrying the group's name.
    private static ItemCategory? GroupFor(List<ItemCategory> groups, Party p)
    {
        foreach (var prefix in new[] { "RAW-GROUP:", "FG-GROUP:" })
            if (p.PartyCode?.StartsWith(prefix, StringComparison.Ordinal) == true)
                return int.TryParse(p.PartyCode[prefix.Length..], out var id) ? groups.FirstOrDefault(g => g.CategoryId == id) : null;
        return groups.Where(g => string.Equals(g.CategoryName?.Trim(), p.PartyName?.Trim(), StringComparison.OrdinalIgnoreCase))
            .OrderBy(g => g.GroupType == "RawMaterial" ? 0 : 1).ThenBy(g => g.CategoryId).FirstOrDefault();
    }

    private static List<int> AccountIds(ApplicationDbContext db, int groupId)
    {
        var groups = Groups(db).ToList();
        return db.Parties.AsNoTracking().ToList().Where(p => GroupFor(groups, p)?.CategoryId == groupId).Select(p => p.PartyId).ToList();
    }

    // The group key behind a stored customer value; any other value is returned unchanged.
    public static string KeyOf(ApplicationDbContext db, string customer)
    {
        if (!int.TryParse(customer, out var id)) return customer;
        var party = db.Parties.AsNoTracking().FirstOrDefault(p => p.PartyId == id);
        var group = party == null ? null : GroupFor(Groups(db).ToList(), party);
        return group == null ? customer : "group:" + Text(group.CategoryId);
    }

    // Every stored customer value that means the same party, for filtering saved invoices.
    public static List<string> SameParty(ApplicationDbContext db, string customer)
    {
        var key = KeyOf(db, customer);
        return key.StartsWith("group:", StringComparison.Ordinal) && int.TryParse(key[6..], out var groupId)
            ? AccountIds(db, groupId).Select(Text).Append(key).ToList() : [customer];
    }

    private static InwardParty FromGroup(ItemCategory g)
        => new("group:" + g.CategoryId, "group:" + g.CategoryId, g.CategoryName, g.GroupType == "RawMaterial" ? "rawgroup" : "fggroup", null, g.CategoryId, g.ContactNumber, g.Address);

    // Suppliers and raw material groups, plus everyone named on an Inward gate pass; each listed once.
    public static async Task<List<InwardParty>> ListAsync(ApplicationDbContext db)
    {
        var passes = await db.GatePasses.AsNoTracking().Where(g => g.Direction == "Inward" && !g.IsCancelled)
            .OrderByDescending(g => g.Id).Select(g => new { g.PartyId, g.GroupId, g.PartyName, g.PartyPhone, g.PartyAddress }).ToListAsync();
        var partyIds = passes.Where(p => p.PartyId != null).Select(p => p.PartyId!.Value).Distinct().ToList();
        var groupIds = passes.Where(p => p.PartyId == null && p.GroupId != null).Select(p => p.GroupId!.Value).ToHashSet();
        var active = await Groups(db).ToListAsync();
        var accounts = (await db.Parties.AsNoTracking().Where(p => p.Status == "active" && (p.PartyType == "supplier" || p.PartyType == "both" || partyIds.Contains(p.PartyId))).ToListAsync())
            .Select(p => (Party: p, Group: GroupFor(active, p))).ToList();
        // A party that is really a group is shown as that group only.
        groupIds.UnionWith(accounts.Where(a => a.Group != null).Select(a => a.Group!.CategoryId));
        var parties = accounts.Where(a => a.Group == null).Select(a => FromParty(a.Party)).ToList();
        var groups = active.Where(g => g.GroupType == "RawMaterial" || groupIds.Contains(g.CategoryId)).Select(FromGroup).ToList();
        var listed = parties.Concat(groups).ToList();
        var known = listed.Select(p => p.Name.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var typed = passes.Where(p => p.PartyId == null && !string.IsNullOrWhiteSpace(p.PartyName) && !known.Contains(p.PartyName.Trim()))
            .GroupBy(p => p.PartyName.Trim(), StringComparer.OrdinalIgnoreCase)
            .Select(g => new InwardParty("name:" + g.Key, null, g.Key, "passname", null, null, g.First().PartyPhone, g.First().PartyAddress));
        return listed.Concat(typed).OrderBy(p => p.Name).ToList();
    }

    public static async Task<InwardParty> ResolveAsync(ApplicationDbContext db, string? key)
    {
        if (key?.StartsWith("name:", StringComparison.Ordinal) == true)
        {
            var name = key[5..].Trim();
            if (name.Length is 0 or > 200) throw new InvalidOperationException(Invalid);
            return new("name:" + name, null, name, "passname", null, null, null, null);
        }
        if (key?.StartsWith("group:", StringComparison.Ordinal) == true)
        {
            var group = int.TryParse(key[6..], out var groupId) ? await db.ItemCategory.AsNoTracking().SingleOrDefaultAsync(g => g.CategoryId == groupId) : null;
            return group == null ? throw new InvalidOperationException(Invalid) : FromGroup(group);
        }
        var party = int.TryParse(key, out var id) ? await db.Parties.AsNoTracking().SingleOrDefaultAsync(p => p.PartyId == id) : null;
        if (party == null) throw new InvalidOperationException(Invalid);
        var same = GroupFor(await Groups(db).ToListAsync(), party);
        return same == null ? FromParty(party) : FromGroup(same);
    }

    public static IQueryable<GatePass> Passes(ApplicationDbContext db, InwardParty party)
    {
        var inward = db.GatePasses.Where(g => g.Direction == "Inward");
        int? partyId = party.PartyId, groupId = party.GroupId;
        var name = party.Name;
        if (partyId != null) return inward.Where(g => g.PartyId == partyId || g.PartyId == null && g.PartyName == name);
        if (groupId == null) return inward.Where(g => g.PartyId == null && g.PartyName == name);
        var accounts = AccountIds(db, groupId.Value);
        return inward.Where(g => g.GroupId == groupId || g.PartyId != null && accounts.Contains(g.PartyId.Value) || g.PartyId == null && g.PartyName == name);
    }

    // An item group offers its own items; anyone else offers raw materials. Items already on their gate passes are always offered.
    public static IQueryable<Items> Items(ApplicationDbContext db, InwardParty party)
    {
        var onPasses = Passes(db, party).SelectMany(g => g.Lines).Where(l => l.ItemId != null).Select(l => l.ItemId!.Value);
        var active = db.Items.Where(i => i.IsActive == true && i.Category.IsActive != false);
        int? groupId = party.GroupId;
        return groupId != null
            ? active.Where(i => i.CategoryID == groupId || onPasses.Contains(i.ItemID))
            : active.Where(i => i.ItemType == "RawMaterial" || onPasses.Contains(i.ItemID));
    }

    // The last price paid for each item on a live purchase invoice.
    public static async Task<Dictionary<long, decimal>> PurchasePricesAsync(ApplicationDbContext db, List<long> itemIds)
        => (await db.PurchaseInvoiceBody.Where(b => b.Itemid != null && itemIds.Contains(b.Itemid.Value) && b.PurPrice != null && db.PurchaseInvoice.Any(p => p.PurchaseId == b.PurchaseId))
                .Select(b => new { b.Itemid, b.Srno, b.PurPrice }).ToListAsync())
            .GroupBy(b => b.Itemid!.Value).ToDictionary(g => g.Key, g => g.OrderByDescending(b => b.Srno).First().PurPrice!.Value);

    // Phone and address for the printed invoice.
    public static string?[]? Contact(ApplicationDbContext db, string? customerId, string? name)
    {
        if (customerId?.StartsWith("group:", StringComparison.Ordinal) == true)
            return int.TryParse(customerId[6..], out var groupId) ? db.ItemCategory.Where(g => g.CategoryId == groupId).Select(g => new[] { g.ContactNumber, g.Address }).FirstOrDefault() : null;
        if (customerId != null) return db.Parties.Where(p => p.PartyId.ToString() == customerId).Select(p => new[] { p.Phone, p.Address }).FirstOrDefault();
        return db.GatePasses.Where(g => g.Direction == "Inward" && g.PartyId == null && g.PartyName == name).OrderByDescending(g => g.Id).Select(g => new[] { g.PartyPhone, g.PartyAddress }).FirstOrDefault();
    }
}
