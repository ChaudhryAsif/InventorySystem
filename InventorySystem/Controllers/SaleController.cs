using InventorySystem.Core.Models;
using InventorySystem.Core.Options;
using InventorySystem.Core.Services;
using InventorySystem.Data;
using InventorySystem.Models;
using InventorySystem.Services.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace InventorySystem.Controllers
{
    [Authorize]
    public class SaleController : Controller
    {
        private readonly ApplicationDbContext _context;
        private readonly ILedgerPostingService _ledgerPosting;
        private readonly AccountingOptions _accountingOptions;
        private readonly IStockService _stock;

        public SaleController(ApplicationDbContext context, ILedgerPostingService ledgerPosting, IOptions<AccountingOptions> accountingOptions, IStockService stock)
        {
            _context = context;
            _ledgerPosting = ledgerPosting;
            _accountingOptions = accountingOptions.Value;
            _stock = stock;
        }

        [HttpGet]
        public IActionResult Index() => View();

        // ── Saved-invoice list page ───────────────────────────────────────────
        [HttpGet]
        public IActionResult List() => View();

        [HttpGet]
        public async Task<IActionResult> GetProductionOrders(int? saleId = null)
        {
            var orders = await _context.ProductionOrder.Where(o => (o.Status == "Completed" || o.Status == "InProduction") && o.UsesEstimatedConsumption && o.AgreedUnitPrice > 0 &&
                _context.Parties.Any(p => p.PartyId.ToString() == o.CustomerId && p.Status == "active" && (p.PartyType == "customer" || p.PartyType == "both")) &&
                _context.Items.Any(i => i.ItemID == o.FinishedItemId && i.IsActive == true &&
                    _context.ItemCategory.Any(c => c.CategoryId == i.CategoryID && c.IsActive == true)))
                .OrderByDescending(o => o.ProductionOrderId)
                .Select(o => new { o.ProductionOrderId, o.CustomerId, o.FinishedItemId, o.BranchId,
                    o.ProductName, o.ProducedQty, o.AgreedUnitPrice, o.AgreedGstPercent, o.CustomerReference,
                    CustomerName = _context.Parties.Where(p => p.PartyId.ToString() == o.CustomerId).Select(p => p.PartyName).FirstOrDefault(),
                    ItemName = _context.Items.Where(i => i.ItemID == o.FinishedItemId).Select(i => i.ItemName).FirstOrDefault(),
                    AvailableStock = _context.Stock.Where(s => s.ItemId == o.FinishedItemId && s.BranchId == o.BranchId).Sum(s => (decimal?)s.Quantity) ?? 0,
                    Invoiced = (from b in _context.SaleInvoiceBody join s in _context.SaleInvoice on b.SaleId equals s.SaleId
                        where s.ProductionOrderId == o.ProductionOrderId && (!saleId.HasValue || s.SaleId != saleId.Value) select b.Quantity ?? 0).Sum(),
                    EditQuantity = (from b in _context.SaleInvoiceBody join s in _context.SaleInvoice on b.SaleId equals s.SaleId
                        where saleId.HasValue && s.SaleId == saleId.Value && s.ProductionOrderId == o.ProductionOrderId select b.Quantity ?? 0).Sum()
                }).ToListAsync();
            return Json(new { success = true, orders = orders.Where(o => o.ProducedQty > o.Invoiced)
                .Select(o => new { o.ProductionOrderId, o.CustomerId, o.CustomerName, o.FinishedItemId, o.ItemName, o.BranchId,
                    o.AgreedUnitPrice, o.AgreedGstPercent, o.CustomerReference,
                    remainingQuantity = o.ProducedQty - o.Invoiced, availableStock = o.AvailableStock + o.EditQuantity }) });
        }

        private bool CanReadGatePasses() =>
            HttpContext?.RequestServices.GetService(typeof(IPermissionService)) is IPermissionService perms && perms.HasPermissionAsync(User, "GatePass.View").GetAwaiter().GetResult();

        // A gate pass belongs to a customer when it was saved with that party, or with that customer's item group.
        private async Task<(int? PartyId, int? GroupId)> CustomerLinkAsync(string? customer)
        {
            int? partyId = int.TryParse(customer, out var p) ? p : null;
            int? groupId = null;
            try { groupId = await SaleGroupSelection.GroupIdAsync(_context, customer); } catch (InvalidOperationException) { }
            return (partyId, groupId);
        }

        // The gate passes of one direction that belong to the chosen party.
        private async Task<IQueryable<GatePass>> PartyPassesAsync(string? customer, bool inward)
        {
            if (inward) return InwardParties.Passes(_context, await InwardParties.ResolveAsync(_context, customer));
            var (partyId, groupId) = await CustomerLinkAsync(customer);
            return _context.GatePasses.Where(g => g.Direction == "Outward" && (partyId != null && g.PartyId == partyId || groupId != null && g.GroupId == groupId));
        }

        // Every gate pass of that one party that is not cancelled; a pass can be invoiced any number of times.
        [HttpGet]
        public async Task<IActionResult> GetGatePasses(string? customer, int? saleId = null, string? invoiceType = null)
        {
            if (!CanReadGatePasses()) return Forbid();
            if (string.IsNullOrWhiteSpace(customer)) return BadRequest(new { success = false, message = "Select the customer first." });
            var inward = invoiceType == "Inward";
            IQueryable<GatePass> mine;
            try { mine = await PartyPassesAsync(customer, inward); }
            catch (InvalidOperationException ex) { return BadRequest(new { success = false, message = ex.Message }); }
            var passes = await mine.Where(g => !g.IsCancelled && g.Lines.Any(l => l.TotalQuantity > 0))
                .OrderByDescending(g => g.Id).Take(300).Include(g => g.Lines).ToListAsync();
            // Information only: how many other live invoices already used each pass.
            var passIds = passes.Select(g => g.Id).ToList();
            var viaPrimary = await _context.SaleInvoice.IgnoreQueryFilters().Where(s => !s.IsCancelled && s.GatePassId != null && passIds.Contains(s.GatePassId.Value) && s.SaleId != saleId)
                .Select(s => new { s.SaleId, Pass = s.GatePassId!.Value }).ToListAsync();
            var viaLink = await (from l in _context.SaleInvoiceGatePasses join s in _context.SaleInvoice.IgnoreQueryFilters() on l.SaleId equals s.SaleId
                                 where !s.IsCancelled && passIds.Contains(l.GatePassId) && s.SaleId != saleId select new { s.SaleId, Pass = l.GatePassId }).ToListAsync();
            var invoiced = viaPrimary.Concat(viaLink).Distinct().GroupBy(x => x.Pass).ToDictionary(x => x.Key, x => x.Count());
            var itemIds = passes.SelectMany(g => g.Lines).Where(l => l.ItemId != null).Select(l => l.ItemId!.Value).Distinct().ToList();
            var items = await _context.Items.Where(i => itemIds.Contains(i.ItemID)).Select(i => new { i.ItemID, i.ItemName, i.StockUnit, SalePrice = i.SalePrice ?? 0 }).ToDictionaryAsync(i => i.ItemID);
            var bought = inward ? await InwardParties.PurchasePricesAsync(_context, itemIds) : [];
            var result = passes.Select(g =>
            {
                return new
                {
                    id = g.Id, direction = g.Direction, passNumber = g.PassNumber, passDate = g.PassDate.ToString("yyyy-MM-dd"), partyName = g.PartyName, branchId = g.BranchId, remarks = g.Remarks,
                    invoiceCount = invoiced.TryGetValue(g.Id, out var n) ? n : 0,
                    lines = g.Lines.OrderBy(l => l.SerialNo).Select(l =>
                    {
                        var item = l.ItemId.HasValue && items.TryGetValue(l.ItemId.Value, out var i) ? i : null;
                        return new
                        {
                            itemId = l.ItemId, description = l.Description, itemName = item?.ItemName, quantity = l.TotalQuantity, unit = item?.StockUnit ?? l.Unit,
                            // The pass's own price; without one, Outward takes the sale price and Inward the last purchase price.
                            price = l.UnitPrice is > 0 ? l.UnitPrice.Value : inward ? (item != null && bought.TryGetValue(item.ItemID, out var cost) ? cost : 0) : item?.SalePrice ?? 0,
                            availStock = l.ItemId.HasValue ? _context.Stock.Where(s => s.ItemId == l.ItemId && s.BranchId == g.BranchId).Sum(s => (decimal?)s.Quantity) ?? 0 : 0
                        };
                    }).ToList()
                };
            }).ToList();
            return Json(new { success = true, passes = result });
        }

        [HttpGet]
        public async Task<IActionResult> GetGatePassItemQuantities(string? customer, DateTime? from, DateTime? to,
            string? invoiceType, bool uninvoicedOnly = false, int? saleId = null, int branchId = 1)
        {
            if (!CanReadGatePasses()) return Forbid();
            if (string.IsNullOrWhiteSpace(customer) || !from.HasValue || !to.HasValue || from.Value.Date > to.Value.Date)
                return BadRequest(new { success = false, message = "Select a party and a valid gate pass date range." });

            var inward = invoiceType == "Inward";
            IQueryable<GatePass> mine;
            try { mine = await PartyPassesAsync(customer, inward); }
            catch (InvalidOperationException ex) { return BadRequest(new { success = false, message = ex.Message }); }

            var start = from.Value.Date;
            var end = to.Value.Date;
            mine = mine.Where(p => !p.IsCancelled);
            if (!uninvoicedOnly) mine = mine.Where(p => p.PassDate.Date >= start && p.PassDate.Date <= end);

            var passes = await mine.AsNoTracking().OrderBy(p => p.PassDate).ThenBy(p => p.Id)
                .Select(p => new { p.Id, p.PassNumber, p.PassDate, p.BranchId, Lines = p.Lines
                    .Where(l => l.ItemId != null && l.TotalQuantity > 0)
                    .Select(l => new { ItemId = l.ItemId!.Value, l.TotalQuantity, l.UnitPrice }).ToList() }).ToListAsync();
            var quantities = passes.SelectMany(p => p.Lines.GroupBy(l => l.ItemId)
                .Select(g => (PassId: p.Id, ItemId: g.Key, Quantity: g.Sum(l => l.TotalQuantity))))
                .ToDictionary(x => (x.PassId, x.ItemId), x => x.Quantity);
            // Gate pass price per pass and item; a line without one takes the same default as saving the pass.
            var itemIds = passes.SelectMany(p => p.Lines).Select(l => l.ItemId).Distinct().ToList();
            var defaults = inward ? await InwardParties.PurchasePricesAsync(_context, itemIds)
                : await _context.Items.AsNoTracking().Where(i => itemIds.Contains(i.ItemID) && i.SalePrice != null).ToDictionaryAsync(i => i.ItemID, i => i.SalePrice!.Value);
            var rates = passes.SelectMany(p => p.Lines.GroupBy(l => l.ItemId).Select(g => (Key: (p.Id, g.Key),
                    Rate: g.Sum(l => l.TotalQuantity * (l.UnitPrice ?? defaults.GetValueOrDefault(g.Key))) / g.Sum(l => l.TotalQuantity))))
                .ToDictionary(x => x.Key, x => x.Rate);

            if (uninvoicedOnly && quantities.Count > 0)
            {
                var passIds = passes.Select(p => p.Id).ToList();
                var passOrder = passes.Select((p, index) => (p.Id, index)).ToDictionary(p => p.Id, p => p.index);
                var invoices = _context.SaleInvoice.AsNoTracking().Where(s => !s.IsCancelled && s.SaleId != saleId && s.IsInward == inward);
                var primary = invoices.Where(s => s.GatePassId.HasValue && passIds.Contains(s.GatePassId.Value))
                    .Select(s => new { s.SaleId, PassId = s.GatePassId!.Value });
                var linked = from link in _context.SaleInvoiceGatePasses
                             join invoice in invoices on link.SaleId equals invoice.SaleId
                             where passIds.Contains(link.GatePassId)
                             select new { link.SaleId, PassId = link.GatePassId };
                var links = (await primary.Union(linked).ToListAsync()).ToLookup(l => l.SaleId, l => l.PassId);
                var invoiceIds = links.Select(g => g.Key).ToList();
                var lines = await (from line in _context.SaleInvoiceBody
                                   join invoice in invoices on line.SaleId equals invoice.SaleId
                                   where invoiceIds.Contains(line.SaleId) && line.ItemId != null && line.Quantity > 0
                                   orderby invoice.SaleDate, line.SaleId, line.Srno
                                   select new { line.SaleId, ItemId = line.ItemId!.Value, Quantity = line.Quantity!.Value }).ToListAsync();
                foreach (var line in lines)
                {
                    var billed = line.Quantity;
                    // Older invoices store pass links at header level. Apply billed quantities oldest pass first.
                    foreach (var passId in links[line.SaleId].OrderBy(id => passOrder[id]))
                    {
                        var key = (passId, line.ItemId);
                        if (!quantities.TryGetValue(key, out var available)) continue;
                        var used = Math.Min(available, billed);
                        quantities[key] -= used;
                        billed -= used;
                        if (billed == 0) break;
                    }
                }

                // Invoices made without a gate pass billed goods too: oldest pass first, only passes dated on or before the invoice, same branch.
                var (storedId, storedName) = await StoredCustomerAsync(customer, inward);
                if (storedId != null || storedName != null)
                {
                    var unlinked = await (from line in _context.SaleInvoiceBody
                                          join invoice in invoices on line.SaleId equals invoice.SaleId
                                          where (storedId != null ? invoice.CustomerID == storedId : invoice.CustomerID == null && invoice.InwardPartyName == storedName)
                                              && invoice.GatePassId == null && !_context.SaleInvoiceGatePasses.Any(l => l.SaleId == invoice.SaleId)
                                              && line.ItemId != null && line.Quantity > 0
                                          orderby invoice.SaleDate, line.SaleId, line.Srno
                                          select new { invoice.SaleDate, invoice.BranchID, ItemId = line.ItemId!.Value, Quantity = line.Quantity!.Value }).ToListAsync();
                    foreach (var line in unlinked)
                    {
                        var billed = line.Quantity;
                        foreach (var pass in passes.Where(p => p.BranchId == (line.BranchID ?? 1) && (line.SaleDate == null || p.PassDate.Date <= line.SaleDate.Value.Date)))
                        {
                            var key = (pass.Id, line.ItemId);
                            if (!quantities.TryGetValue(key, out var available) || available <= 0) continue;
                            var used = Math.Min(available, billed);
                            quantities[key] -= used;
                            billed -= used;
                            if (billed == 0) break;
                        }
                    }
                }
            }

            var items = passes.Where(p => p.BranchId == branchId && p.PassDate.Date >= start && p.PassDate.Date <= end)
                .SelectMany(p => p.Lines.Select(l => l.ItemId).Distinct().Select(itemId => new
                {
                    itemId, id = p.Id, number = p.PassNumber, branchId = p.BranchId, quantity = quantities[(p.Id, itemId)], price = rates[(p.Id, itemId)]
                })).Where(l => l.quantity > 0).GroupBy(l => l.itemId)
                .Select(g => new { itemId = g.Key, quantity = g.Sum(l => l.quantity), value = g.Sum(l => l.quantity * l.price), passes = g.ToList() });
            return Json(new { success = true, items });
        }

        // How an invoice for this party is stored (CustomerID, or typed Inward name). Never creates an account.
        private async Task<(string? Id, string? Name)> StoredCustomerAsync(string customer, bool inward)
        {
            if (inward) { var party = await InwardParties.ResolveAsync(_context, customer); return (party.CustomerId, party.CustomerId == null ? party.Name : null); }
            if (!customer.StartsWith("group:", StringComparison.Ordinal)) return (customer, null);
            var code = FinishedGoodsCustomers.Prefix + customer[6..];
            var id = await _context.Parties.AsNoTracking().Where(p => p.PartyCode == code).Select(p => (int?)p.PartyId).FirstOrDefaultAsync();
            return (id?.ToString(), null);
        }

        // Rules for an invoice made from a gate pass; null when fine. Runs before anything is written.
        private async Task<string?> GatePassErrorAsync(SaleInvoiceViewModel model)
        {
            // GatePassIds is the full list; the single GatePassId of older callers is folded in and stays the first pass.
            var ids = (model.GatePassIds ?? []).Concat(model.GatePassId is int one ? [one] : []).Distinct().ToList();
            model.GatePassIds = ids; model.GatePassId = ids.Count > 0 ? ids[0] : null;
            if (ids.Count == 0) return null;
            if (model.ProductionOrderId != null) return "An invoice can come from a production order or a gate pass, not both.";
            var direction = model.IsInward ? "Inward" : "Outward";
            // Re-saving an invoice that already has a pass needs no gate pass permission; linking a new pass does.
            var had = model.SaleId == null ? new List<int>() : await _context.SaleInvoiceGatePasses.Where(l => l.SaleId == model.SaleId).Select(l => l.GatePassId).ToListAsync();
            if (model.SaleId != null) had.AddRange(await _context.SaleInvoice.IgnoreQueryFilters().Where(s => s.SaleId == model.SaleId && s.GatePassId != null).Select(s => s.GatePassId!.Value).ToListAsync());
            IQueryable<GatePass> mine;
            try { mine = await PartyPassesAsync(model.CustomerID, model.IsInward); }
            catch (InvalidOperationException ex) { return ex.Message; }
            foreach (var id in ids)
            {
                var unchanged = had.Contains(id);
                if (!unchanged && !CanReadGatePasses()) return "You do not have permission to use gate passes.";
                var pass = await _context.GatePasses.Where(g => g.Id == id).Select(g => new { g.Direction, g.IsCancelled }).FirstOrDefaultAsync();
                if (pass == null) return "Gate pass not found.";
                if (pass.Direction != direction) return $"Choose an {direction} gate pass for an {direction} invoice.";
                if (unchanged) continue;
                // Only this party's passes can be used.
                if (!await mine.AnyAsync(g => g.Id == id)) return "This gate pass belongs to a different customer.";
                // An invoice already made from a pass can still be edited if the pass was cancelled later.
                if (pass.IsCancelled) return "This gate pass is cancelled.";
            }
            return null;
        }

        // Replaces the invoice's gate pass links with the ones on the screen.
        private async Task SaveGatePassLinksAsync(int saleId, IEnumerable<int>? ids)
        {
            _context.SaleInvoiceGatePasses.RemoveRange(await _context.SaleInvoiceGatePasses.Where(l => l.SaleId == saleId).ToListAsync());
            _context.SaleInvoiceGatePasses.AddRange((ids ?? []).Distinct().Select(id => new SaleInvoiceGatePass { SaleId = saleId, GatePassId = id }));
            await _context.SaveChangesAsync();
        }

        [HttpGet]
        public async Task<IActionResult> GetCustomerGroups()
        {
            var groups=await _context.ItemCategory.Where(g=>g.GroupType=="FinishedGoods"&&g.IsActive==true).OrderBy(g=>g.CategoryName).ToListAsync();
            var parties=await _context.Parties.Where(p=>p.Status=="active"&&(p.PartyType=="customer"||p.PartyType=="both")).ToListAsync();
            return Json(new{success=true,customers=groups.Select(g=>new{partyId="group:"+g.CategoryId,groupId=g.CategoryId,partyName=g.CategoryName,partyType="customer",phone=g.ContactNumber,address=g.Address,contactPerson="",email="",openingBalance=parties.Where(p=>p.PartyCode=="FG-GROUP:"+g.CategoryId).Select(p=>p.OpeningBalance??0).FirstOrDefault()})});
        }
        // Everyone an Inward invoice can be made for.
        [HttpGet]
        public async Task<IActionResult> GetInwardParties()
        {
            var list = await InwardParties.ListAsync(_context);
            return Json(new { success = true, customers = list.Select(p => new { partyId = p.Key, partyName = p.Name, partyType = p.Type, phone = p.Phone, address = p.Address }) });
        }
        [HttpGet]
        public async Task<IActionResult> GetCustomerGroup(string? customer)
        {
            try{return Json(new{success=true,groupId=await SaleGroupSelection.GroupIdAsync(_context,customer)});}catch(InvalidOperationException ex){return BadRequest(new{success=false,message=ex.Message});}
        }
        [HttpGet]
        public async Task<IActionResult> GetItemOptions(string? customer,int branchId=1,int page=1,int pageSize=200,string? search=null,long? itemId=null,string? invoiceType=null)
        {
            var inward=invoiceType=="Inward";
            if(string.IsNullOrWhiteSpace(customer))return BadRequest(new{success=false,message=inward?"Select the party first.":"Select a Finished Goods customer group first."});
            IQueryable<Items> q;
            try
            {
                if(inward)q=InwardParties.Items(_context,await InwardParties.ResolveAsync(_context,customer));
                else
                {
                    var group=await SaleGroupSelection.GroupIdAsync(_context,customer);
                    if(!group.HasValue&&(!int.TryParse(customer,out var partyId)||!await _context.Parties.AnyAsync(p=>p.PartyId==partyId&&p.Status=="active"&&(p.PartyType=="customer"||p.PartyType=="both"))))return BadRequest(new{success=false,message="Select a valid customer."});
                    q=_context.Items.Where(i=>i.IsActive==true&&i.ItemType=="FinishedGoods"&&i.Category.GroupType=="FinishedGoods"&&i.Category.IsActive==true);
                    if(group.HasValue)q=q.Where(i=>i.CategoryID==group);
                }
            }
            catch(InvalidOperationException ex){return BadRequest(new{success=false,message=ex.Message});}
            if(_context.RestrictBranches&&!_context.AllowedBranchIds.Contains(branchId))return Forbid();
            if(itemId.HasValue)q=q.Where(i=>i.ItemID==itemId);
            if(!string.IsNullOrWhiteSpace(search))q=q.Where(i=>(i.ItemName??"").Contains(search)||i.Barcode==search);
            page=Math.Clamp(page,1,1000000);pageSize=Math.Clamp(pageSize,1,200);var totalCount=await q.CountAsync();
            var items=await q.OrderBy(i=>i.ItemName).ThenBy(i=>i.ItemID).Skip((page-1)*pageSize).Take(pageSize).Select(i=>new{itemID=i.ItemID,itemName=i.ItemName,categoryID=i.CategoryID,categoryName=i.Category.CategoryName,itemType=i.ItemType,stockUnit=i.StockUnit,barcode=i.Barcode,imageUrl=i.ImagePath,salePrice=i.SalePrice??0,currentStock=_context.Stock.Where(st=>st.ItemId==i.ItemID&&st.BranchId==branchId).Select(st=>(decimal?)st.Quantity).FirstOrDefault()??0}).ToListAsync();
            if(!inward)return Json(new{success=true,items,totalCount,page,pageSize});
            // An Inward invoice starts from the last purchase price.
            var bought=await InwardParties.PurchasePricesAsync(_context,items.Select(i=>i.itemID).ToList());
            return Json(new{success=true,items=items.Select(i=>new{i.itemID,i.itemName,i.categoryID,i.categoryName,i.itemType,i.stockUnit,i.barcode,i.imageUrl,salePrice=bought.TryGetValue(i.itemID,out var cost)?cost:0,i.currentStock}),totalCount,page,pageSize});
        }

        [HttpPost]
        public async Task<IActionResult> Save([FromBody] SaleInvoiceViewModel model)
        {
            if (model == null || model.Items == null || !model.Items.Any())
                return BadRequest("Invalid sale data.");

            // Create cannot use another invoice's ID to exclude its billed quantity.
            model.SaleId = null;
            var passError = await GatePassErrorAsync(model);
            if (passError != null) return BadRequest(new { success = false, message = passError });
            using var transaction = _context.Database.BeginAtomicTransaction();
            var branchId   = model.BranchID ?? 1;
            try { await ValidateInvoiceAsync(model); }
            catch (InvalidOperationException ex) { return BadRequest(new { success = false, message = ex.Message }); }

            var validItems = model.Items.Where(i => i.ItemId != null && i.Quantity > 0).ToList();

            if (!validItems.Any())
                return BadRequest("No valid items provided.");

            // Any sale may take stock below zero, so stock is not pre-validated.

            // ── All checks passed — write inside a single transaction ─────────
            try
            {
                var invoice = new SaleInvoice
                {
                    SaleDate    = model.SaleDate,
                    CustomerID  = model.CustomerID,
                    BranchID    = model.BranchID,
                    PaymentMode = model.PaymentMode,
                    ProductionOrderId = model.ProductionOrderId,
                    GatePassId  = model.GatePassId,
                    IsInward    = model.IsInward,
                    InwardPartyName = model.InwardPartyName,
                    RefNo       = model.RefNo,
                    GSTPer      = model.GSTPer,
                    GSTAmount   = model.GSTAmount,
                    Discount    = model.Discount,
                    FreightExp  = model.FreightExp,
                    OtherExp    = model.OtherExp,
                    TotalAmount = model.TotalAmount,
                    NetAmount   = model.NetAmount,
                    Remarks     = model.Remarks
                };

                _context.SaleInvoice.Add(invoice);
                _context.SaveChanges(); // materialise SaleId

                await ApplyInvoiceLinesAndStockAsync(invoice, validItems, branchId, true);
                await SaveGatePassLinksAsync(invoice.SaleId, model.GatePassIds);
                // No ledger or voucher is posted here: the Outward gate pass books the sale to the customer.


                transaction.Commit();
                return Ok(new { success = true, message = "Sale invoice saved successfully", id = invoice.SaleId });
            }
            catch (Exception ex)
            {
                transaction.Rollback();
                return StatusCode(500, new { success = false, message = "Error saving sale invoice: " + ex.Message });
            }
        }

        // ── UPDATE an existing invoice ────────────────────────────────────────
        [HttpPost]
        public async Task<IActionResult> Update([FromBody] SaleInvoiceViewModel model)
        {
            if (model == null || model.SaleId is null or <= 0)
                return BadRequest("Invalid invoice id.");
            if (model.Items == null || !model.Items.Any())
                return BadRequest("Invalid sale data.");

            if (await _context.SaleInvoice.AnyAsync(s => s.SaleId == model.SaleId && s.IsInward != model.IsInward))
                return BadRequest(new { success = false, message = "The invoice type cannot be changed. Cancel this invoice and make a new one." });
            var passError = await GatePassErrorAsync(model);
            if (passError != null) return BadRequest(new { success = false, message = passError });
            using var transaction = _context.Database.BeginAtomicTransaction();
            var branchId   = model.BranchID ?? 1;
            try { await ValidateInvoiceAsync(model); }
            catch (InvalidOperationException ex) { return BadRequest(new { success = false, message = ex.Message }); }

            var validItems = model.Items.Where(i => i.ItemId != null && i.Quantity > 0).ToList();
            if (!validItems.Any())
                return BadRequest("No valid items provided.");

            try
            {
                var invoice = _context.SaleInvoice.FirstOrDefault(s => s.SaleId == model.SaleId);
                if (invoice == null)
                    return Ok(new { success = false, message = "Invoice not found." });

                if (await _context.SaleReturn.AnyAsync(r => r.OriginalSaleId == invoice.SaleId))
                    return BadRequest(new { success = false, message = "Cancel linked returns before editing or cancelling this invoice." });

                var bodies = _context.SaleInvoiceBody.Where(b => b.SaleId == invoice.SaleId).ToList();

                // An invoice posted before accounts moved to the gate pass keeps posting when edited; newer invoices post nothing.
                var hadPosting = invoice.GLVoucherId != null
                    || await _context.AccountLedger.AnyAsync(l => l.TransactionType == TransactionTypes.SaleInvoice && l.ReferenceId == invoice.SaleId && !l.IsVoid);

                // 1) Reverse the old invoice's effects (restore stock, drop ledger + bodies)
                await ReverseInvoiceEffectsAsync(invoice, bodies);
                _context.SaveChanges();

                // 2) Stock may go below zero, so the new lines are not checked against it.

                // 3) Update header + re-apply lines/stock/ledger
                invoice.SaleDate    = model.SaleDate;
                invoice.CustomerID  = model.CustomerID;
                invoice.BranchID    = model.BranchID;
                invoice.PaymentMode = model.PaymentMode;
                invoice.ProductionOrderId = model.ProductionOrderId;
                invoice.GatePassId  = model.GatePassId;
                invoice.InwardPartyName = model.InwardPartyName;
                invoice.RefNo       = model.RefNo;
                invoice.GSTPer      = model.GSTPer;
                invoice.GSTAmount   = model.GSTAmount;
                invoice.Discount    = model.Discount;
                invoice.FreightExp  = model.FreightExp;
                invoice.OtherExp    = model.OtherExp;
                invoice.TotalAmount = model.TotalAmount;
                invoice.NetAmount   = model.NetAmount;
                invoice.Remarks     = model.Remarks;

                await ApplyInvoiceLinesAndStockAsync(invoice, validItems, branchId, true);
                await SaveGatePassLinksAsync(invoice.SaleId, model.GatePassIds);
                if (hadPosting) await PostLedgerForSaleAsync(invoice);

                transaction.Commit();
                return Ok(new { success = true, message = "Sale invoice updated successfully", id = invoice.SaleId });
            }
            catch (Exception ex)
            {
                transaction.Rollback();
                return StatusCode(500, new { success = false, message = "Error updating sale invoice: " + ex.Message });
            }
        }

        // Checks the invoice by its type and turns the chosen party into what gets stored.
        private async Task ValidateInvoiceAsync(SaleInvoiceViewModel model)
        {
            if (model.IsInward)
            {
                var party = await InwardParties.ResolveAsync(_context, model.CustomerID);
                model.CustomerID = party.CustomerId; model.InwardPartyName = party.Name;
                await InvoiceValidation.ValidateInward(_context, model);
                return;
            }
            model.InwardPartyName = null;
            if (model.CustomerID?.StartsWith("group:", StringComparison.Ordinal) == true)
            {
                await SaleGroupSelection.ValidateItemsAsync(_context, model);
                model.CustomerID = await FinishedGoodsCustomers.ResolveAsync(_context, model.CustomerID);
            }
            await InvoiceValidation.Validate(_context, model);
        }

        // ── DELETE an invoice (with stock + ledger reversal) ──────────────────
        [HttpPost]
        public async Task<IActionResult> Delete(int id)
        {
            var reason = Request.Headers["X-Operation-Reason"].ToString().Trim();
            if (reason.Length < 3 || reason.Length > 500)
                return BadRequest(new { success = false, message = "Enter a cancellation reason (3–500 characters)." });

            using var transaction = _context.Database.BeginAtomicTransaction();
            try
            {
                var invoice = _context.SaleInvoice.FirstOrDefault(s => s.SaleId == id);
                if (invoice == null)
                    return Ok(new { success = false, message = "Invoice not found." });

                if (await _context.SaleReturn.AnyAsync(r => r.OriginalSaleId == invoice.SaleId))
                    return BadRequest(new { success = false, message = "Cancel linked returns before editing or cancelling this invoice." });

                var bodies = _context.SaleInvoiceBody.Where(b => b.SaleId == id).ToList();

                await ReverseInvoiceEffectsAsync(invoice, bodies, keepBodies: true);
                invoice.IsCancelled = true;
                invoice.CancelledUtc = DateTime.UtcNow;
                invoice.CancelledBy = User.Identity?.Name;
                invoice.CancellationReason = reason;
                _context.SaveChanges();

                transaction.Commit();
                return Ok(new { success = true, message = "Sale invoice cancelled successfully." });
            }
            catch (Exception ex)
            {
                transaction.Rollback();
                return StatusCode(500, new { success = false, message = "Error deleting sale invoice: " + ex.Message });
            }
        }

        // ── LIST data (with optional search + date range) ─────────────────────
        [HttpGet]
        public IActionResult GetSales(string? search, DateTime? from, DateTime? to, int page = 1, int pageSize = 50, bool includeCancelled = false, int? orderId = null,
            string? customerId = null, int? paymentMode = null, string? status = null, long? itemId = null, decimal? minAmount = null, decimal? maxAmount = null, int? gatePassId = null)
        {
            status = string.IsNullOrWhiteSpace(status) ? (includeCancelled ? "all" : "active") : status.Trim().ToLowerInvariant();
            if (status is not ("active" or "cancelled" or "all")) status = "active";
            var query = status != "active"
                ? _context.SaleInvoice.IgnoreQueryFilters().Where(s => !_context.RestrictBranches || _context.AllowedBranchIds.Contains(s.BranchID ?? 1))
                : _context.SaleInvoice.AsQueryable();
            if (status == "cancelled") query = query.Where(s => s.IsCancelled);
            page = Math.Max(1, page); pageSize = Math.Clamp(pageSize, 1, 200);
            if (!string.IsNullOrWhiteSpace(search))
            {
                var term = search.Trim();
                var parties = _context.Parties.Where(p => p.PartyName.Contains(term)).Select(p => p.PartyId.ToString());
                query = query.Where(s => parties.Contains(s.CustomerID) || (s.InwardPartyName != null && s.InwardPartyName.Contains(term)) || (s.RefNo != null && s.RefNo.Contains(term)) || (s.Remarks != null && s.Remarks.Contains(term)) || s.SaleId.ToString().Contains(term)
                    || _context.SaleInvoiceBody.Any(b => b.SaleId == s.SaleId && b.Descr != null && b.Descr.Contains(term)));
            }


            if (orderId.HasValue) query = query.Where(s => s.ProductionOrderId == orderId.Value);
            if (gatePassId.HasValue) query = query.Where(s => s.GatePassId == gatePassId.Value || _context.SaleInvoiceGatePasses.Any(l => l.SaleId == s.SaleId && l.GatePassId == gatePassId.Value));
            if (customerId?.StartsWith("name:", StringComparison.Ordinal) == true) { var typed = customerId[5..]; query = query.Where(s => s.CustomerID == null && s.InwardPartyName == typed); }
            else if (!string.IsNullOrWhiteSpace(customerId)) { var same = InwardParties.SameParty(_context, customerId); query = query.Where(s => s.CustomerID != null && same.Contains(s.CustomerID)); }
            if (paymentMode.HasValue) query = paymentMode.Value is 1 or 2 or 3
                ? query.Where(s => s.PaymentMode == paymentMode.Value)
                : query.Where(s => s.PaymentMode != 1 && s.PaymentMode != 2 && s.PaymentMode != 3);
            if (itemId.HasValue) query = query.Where(s => _context.SaleInvoiceBody.Any(b => b.SaleId == s.SaleId && b.ItemId == itemId.Value));
            if (minAmount.HasValue) query = query.Where(s => s.NetAmount >= minAmount.Value);
            if (maxAmount.HasValue) query = query.Where(s => s.NetAmount <= maxAmount.Value);
            if (from.HasValue) query = query.Where(s => s.SaleDate >= from.Value.Date);
            if (to.HasValue)   query = query.Where(s => s.SaleDate < to.Value.Date.AddDays(1));

            var totalCount = query.Count();
            var inwardPasses = InwardSales.InwardPassIds(_context);
            var totalNet = query.Where(s => !s.IsCancelled).Counted().Sum(s => (decimal?)(s.NetAmount ?? 0)) ?? 0m;
            var sales = query
                .OrderByDescending(s => s.SaleId)
                .Select(s => new
                {
                    s.SaleId,
                    s.ProductionOrderId,
                    s.GatePassId,
                    s.IsCancelled,
                    s.IsInward,
                    SaleDate = s.SaleDate,
                    s.CustomerID,
                    CustomerName = s.InwardPartyName ?? _context.Parties
                        .Where(p => p.PartyId.ToString() == s.CustomerID)
                        .Select(p => p.PartyName)
                        .FirstOrDefault(),
                    s.RefNo,
                    s.PaymentMode,
                    s.NetAmount,
                    ItemCount = _context.SaleInvoiceBody.Count(b => b.SaleId == s.SaleId)
                })
                .Skip((page - 1) * pageSize).Take(pageSize).ToList();

            var saleIds = sales.Select(s => s.SaleId).ToList();
            var passLinks = _context.SaleInvoiceGatePasses.Where(l => saleIds.Contains(l.SaleId)).OrderBy(l => l.Id).Select(l => new { l.SaleId, l.GatePassId }).ToList()
                .GroupBy(l => l.SaleId).ToDictionary(g => g.Key, g => string.Join(", ", g.Select(l => InwardSales.PassNumber(l.GatePassId, inwardPasses))));
            var result = sales.Select(s => new
            {
                s.SaleId,
                s.ProductionOrderId,
                s.GatePassId,
                GatePassNumber = passLinks.TryGetValue(s.SaleId, out var numbers) ? numbers : s.GatePassId.HasValue ? InwardSales.PassNumber(s.GatePassId.Value, inwardPasses) : null,
                s.IsInward,
                s.IsCancelled,
                SaleDate = s.SaleDate.HasValue ? s.SaleDate.Value.ToString("yyyy-MM-dd") : "",
                CustomerName = s.CustomerName ?? $"#{s.CustomerID}",
                s.RefNo,
                PaymentMode = GetPaymentModeLabel(s.PaymentMode),
                s.NetAmount,
                s.ItemCount
            });

            var paged = result.ToList();

            return Json(new { data = paged, totalCount, totalNet, page, pageSize });
        }

        // Customers and items that appear on sales, for the Sale list filter dropdowns.
        [HttpGet]
        public IActionResult GetSaleFilterOptions()
        {
            var sales = _context.SaleInvoice.IgnoreQueryFilters().Where(s => !_context.RestrictBranches || _context.AllowedBranchIds.Contains(s.BranchID ?? 1));
            var customerIds = sales.Where(s => s.CustomerID != null).Select(s => s.CustomerID!).Distinct().ToList();
            var customers = _context.Parties.Where(p => customerIds.Contains(p.PartyId.ToString())).OrderBy(p => p.PartyName)
                .Select(p => new { id = p.PartyId.ToString(), name = p.PartyName }).ToList();
            // Inward invoices for an item group or a typed name have no party account.
            customers.AddRange(sales.Where(s => s.IsInward && s.InwardPartyName != null).Select(s => new { s.CustomerID, s.InwardPartyName }).Distinct().ToList()
                .Where(s => s.CustomerID == null || !customers.Any(c => c.id == s.CustomerID))
                .Select(s => new { id = s.CustomerID ?? "name:" + s.InwardPartyName, name = s.InwardPartyName! }).DistinctBy(c => c.id));
            customers = customers.DistinctBy(c => InwardParties.KeyOf(_context, c.id)).ToList();
            var itemIds = _context.SaleInvoiceBody.Where(b => b.ItemId != null && sales.Any(s => s.SaleId == b.SaleId)).Select(b => b.ItemId!.Value).Distinct().ToList();
            var items = _context.Items.Where(i => itemIds.Contains(i.ItemID)).OrderBy(i => i.ItemName).Select(i => new { id = i.ItemID, name = i.ItemName }).ToList();
            return Json(new { success = true, customers, items });
        }

        // Gate passes that have sales, for the Sale list gate pass filter.
        [HttpGet]
        public IActionResult GetSaleGatePasses(bool includeCancelled = false)
        {
            var sales = includeCancelled
                ? _context.SaleInvoice.IgnoreQueryFilters().Where(s => !_context.RestrictBranches || _context.AllowedBranchIds.Contains(s.BranchID ?? 1))
                : _context.SaleInvoice.AsQueryable();
            var ids = sales.Where(s => s.GatePassId != null).Select(s => s.GatePassId!.Value)
                .Concat(_context.SaleInvoiceGatePasses.Where(l => sales.Any(s => s.SaleId == l.SaleId)).Select(l => l.GatePassId)).Distinct().ToList();
            var passes = _context.GatePasses.Where(g => ids.Contains(g.Id)).OrderByDescending(g => g.Id).Select(g => new { id = g.Id, partyName = g.PartyName, g.Direction }).ToList()
                .Select(g => new { g.id, number = (g.Direction == "Inward" ? "IGP-" : "OGP-") + g.id.ToString("D6"), g.partyName });
            return Json(new { success = true, passes });
        }

        // Production orders that have sales, for the Sale list order filter and its summary line.
        [HttpGet]
        public IActionResult GetSaleOrders(bool includeCancelled = false)
        {
            var sales = includeCancelled
                ? _context.SaleInvoice.IgnoreQueryFilters().Where(s => !_context.RestrictBranches || _context.AllowedBranchIds.Contains(s.BranchID ?? 1))
                : _context.SaleInvoice.AsQueryable();
            var ids = sales.Where(s => s.ProductionOrderId != null).Select(s => s.ProductionOrderId!.Value).Distinct().ToList();
            var orders = _context.ProductionOrder.Where(o => ids.Contains(o.ProductionOrderId))
                .OrderByDescending(o => o.ProductionOrderId)
                .Select(o => new
                {
                    o.ProductionOrderId, o.ProductName, o.OrderQty, o.ProducedQty,
                    CustomerName = _context.Parties.Where(p => p.PartyId.ToString() == o.CustomerId).Select(p => p.PartyName).FirstOrDefault(),
                    Invoiced = _context.SaleInvoiceBody.Where(b => _context.SaleInvoice.Any(x => x.SaleId == b.SaleId && x.ProductionOrderId == o.ProductionOrderId)).Sum(b => (decimal?)(b.Quantity ?? 0)) ?? 0m,
                    InvoicedAmount = _context.SaleInvoice.Where(x => x.ProductionOrderId == o.ProductionOrderId).Sum(x => (decimal?)(x.NetAmount ?? 0)) ?? 0m
                }).ToList();
            return Json(new { success = true, orders });
        }

        // ── Single invoice (for view + edit) ──────────────────────────────────
        [HttpGet]
        public IActionResult GetSaleById(int id)
        {
            var invoice = _context.SaleInvoice.FirstOrDefault(s => s.SaleId == id);
            if (invoice == null) return NotFound();

            var customerName = invoice.InwardPartyName ?? _context.Parties
                .Where(p => p.PartyId.ToString() == invoice.CustomerID)
                .Select(p => p.PartyName)
                .FirstOrDefault();

            var branchId = invoice.BranchID ?? 1;

            var bodies = _context.SaleInvoiceBody
                .Where(b => b.SaleId == id)
                .Select(b => new
                {
                    b.ItemId,
                    StockUnit=_context.Items.Where(i=>i.ItemID==b.ItemId).Select(i=>i.StockUnit).FirstOrDefault(),
                    b.Descr,
                    b.Quantity,
                    b.SalePrice,
                    b.DiscPer,
                    b.DiscAmt,
                    b.Total,
                    // For edit mode: max sellable = current stock + qty already on this invoice
                    AvailStock = (_context.Stock
                        .Where(s => s.ItemId == b.ItemId && s.BranchId == branchId)
                        .Select(s => (decimal?)s.Quantity)
                        .FirstOrDefault() ?? 0) + (invoice.IsInward ? 0 : b.Quantity ?? 0)
                })
                .ToList();

            // Every pass on the invoice; an older invoice with only the single GatePassId still shows it.
            var passIdsOnInvoice = _context.SaleInvoiceGatePasses.Where(l => l.SaleId == invoice.SaleId).OrderBy(l => l.Id).Select(l => l.GatePassId).ToList();
            if (passIdsOnInvoice.Count == 0 && invoice.GatePassId.HasValue) passIdsOnInvoice.Add(invoice.GatePassId.Value);
            var inwardPasses = InwardSales.InwardPassIds(_context);
            var passesOnInvoice = passIdsOnInvoice.Select(id => new { id, number = InwardSales.PassNumber(id, inwardPasses) }).ToList();
            return Json(new
            {
                invoice.SaleId,
                invoice.ProductionOrderId,
                invoice.GatePassId,
                GatePassNumber = invoice.GatePassId.HasValue ? InwardSales.PassNumber(invoice.GatePassId.Value, inwardPasses) : null,
                invoice.IsInward,
                GatePasses = passesOnInvoice,
                SaleDate = invoice.SaleDate.HasValue ? invoice.SaleDate.Value.ToString("yyyy-MM-dd") : "",
                CustomerID = !invoice.IsInward ? invoice.CustomerID : invoice.CustomerID == null ? "name:" + invoice.InwardPartyName : InwardParties.KeyOf(_context, invoice.CustomerID),
                CustomerGroupId=invoice.IsInward?null:CustomerGroupId(invoice.CustomerID),
                CustomerName = customerName ?? $"#{invoice.CustomerID}",
                invoice.BranchID,
                invoice.PaymentMode,
                invoice.RefNo,
                invoice.GSTPer,
                invoice.GSTAmount,
                invoice.Discount,
                invoice.FreightExp,
                invoice.OtherExp,
                invoice.TotalAmount,
                invoice.NetAmount,
                invoice.Remarks,
                Items = bodies
            });
        }

        private int? CustomerGroupId(string? customer)
        {
            var code=_context.Parties.Where(p=>p.PartyId.ToString()==customer).Select(p=>p.PartyCode).FirstOrDefault();
            return code?.StartsWith("FG-GROUP:",StringComparison.Ordinal)==true&&int.TryParse(code[9..],out var id)?id:null;
        }

        // ── Print view ────────────────────────────────────────────────────────
        [HttpGet]
        public IActionResult Print(int id)
        {
            var invoice = _context.SaleInvoice.IgnoreQueryFilters().Where(s => !_context.RestrictBranches || _context.AllowedBranchIds.Contains(s.BranchID ?? 1))
                .Include(s => s.SaleInvoiceBodies)
                .FirstOrDefault(s => s.SaleId == id);
            if (invoice == null) return NotFound();

            ViewBag.CustomerName = invoice.InwardPartyName ?? _context.Parties
                .Where(p => p.PartyId.ToString() == invoice.CustomerID)
                .Select(p => p.PartyName)
                .FirstOrDefault() ?? $"#{invoice.CustomerID}";
            var contact = invoice.IsInward ? InwardParties.Contact(_context, invoice.CustomerID, invoice.InwardPartyName)
                : _context.Parties.Where(p => p.PartyId.ToString() == invoice.CustomerID).Select(p => new[] { p.Phone, p.Address }).FirstOrDefault();
            ViewBag.PartyContact = string.Join(" · ", contact?.Where(x => !string.IsNullOrWhiteSpace(x)) ?? Enumerable.Empty<string?>());
            ViewBag.PaymentMode = GetPaymentModeLabel(invoice.PaymentMode);
            var itemIds=invoice.SaleInvoiceBodies.Select(b=>b.ItemId).ToArray();ViewBag.ItemUnits=_context.Items.Where(i=>itemIds.Contains(i.ItemID)).ToDictionary(i=>i.ItemID,i=>i.StockUnit);

            return View(invoice);
        }

        [HttpGet]
        public IActionResult GetNextInvoiceNumber()
        {
            var nextId = (_context.SaleInvoice.IgnoreQueryFilters().Max(s => (int?)s.SaleId) ?? 0) + 1;
            return Json(new { invoiceNo = nextId });
        }

        [HttpGet]
        public IActionResult GetStockByItem(long itemId, int branchId = 1)
        {
            var stock = _context.Stock
                .FirstOrDefault(s => s.ItemId == itemId && s.BranchId == branchId);
            return Json(new { quantity = stock?.Quantity ?? 0 });
        }

        // ───────────────────────────────────────────────────────────────────────
        //  Private helpers — single source of truth for stock + ledger effects
        // ───────────────────────────────────────────────────────────────────────

        /// <summary>Adds line items and deducts stock; stock may go below zero when allowNegativeStock is set.</summary>
        private async Task ApplyInvoiceLinesAndStockAsync(SaleInvoice invoice, List<SaleItemViewModel> validItems, int branchId, bool allowNegativeStock = false)
        {
            foreach (var item in validItems)
            {
                _context.SaleInvoiceBody.Add(new SaleInvoiceBody
                {
                    SaleId    = invoice.SaleId,
                    ItemId    = item.ItemId,
                    Descr     = item.Desc,
                    Quantity  = item.Quantity,
                    SalePrice = item.SalePrice,
                    DiscPer   = item.DiscPer,
                    DiscAmt   = item.DiscAmt,
                    Total     = item.Total
                });

                if (!invoice.IsInward) await _stock.AdjustAsync(item.ItemId!.Value, branchId, -item.Quantity, allowNegativeStock);
            }
            _context.SaveChanges();
        }

        /// <summary>Posts the customer receivable + (for non-credit) the receipt voucher and ledger.</summary>
        private async Task PostLedgerForSaleAsync(SaleInvoice invoice)
        {
            if (!int.TryParse(invoice.CustomerID, out var customerPartyId) || customerPartyId <= 0)
                return;

            var modeLabel = GetPaymentModeLabel(invoice.PaymentMode);
            var entryDate = invoice.SaleDate ?? DateTime.Now;

            _context.AccountLedger.Add(new AccountLedger
            {
                PartyId         = customerPartyId,
                EntryDate       = entryDate,
                TransactionType = TransactionTypes.SaleInvoice,
                ReferenceId     = invoice.SaleId,
                Description     = $"Sale Invoice #{invoice.SaleId}" +
                                  (invoice.RefNo != null ? $" | Ref: {invoice.RefNo}" : ""),
                Debit           = invoice.NetAmount ?? 0,
                Credit          = 0,
                BranchId        = invoice.BranchID,
                CreatedDate     = DateTime.Now
            });

            if (invoice.PaymentMode != 0)
            {
                var voucher = new PaymentVoucher
                {
                    PartyId     = customerPartyId,
                    VoucherType = "Receipt",
                    VoucherDate = entryDate,
                    Amount      = invoice.NetAmount ?? 0,
                    PaymentMode = modeLabel,
                    SaleId      = invoice.SaleId,
                    Notes       = $"Auto-recorded — Sale #{invoice.SaleId}",
                    CreatedDate = DateTime.Now
                };
                _context.PaymentVoucher.Add(voucher);
                _context.SaveChanges(); // materialise VoucherId

                _context.AccountLedger.Add(new AccountLedger
                {
                    PartyId         = customerPartyId,
                    EntryDate       = entryDate,
                    TransactionType = TransactionTypes.Receipt,
                    ReferenceId     = voucher.VoucherId,
                    Description     = $"{modeLabel} Receipt | Sale #{invoice.SaleId}",
                    Debit           = 0,
                    Credit          = invoice.NetAmount ?? 0,
                    BranchId        = invoice.BranchID,
                    CreatedDate     = DateTime.Now
                });
            }

            _context.SaveChanges();

            if (_accountingOptions.PostToGeneralLedger)
            {
                invoice.GLVoucherId = await _ledgerPosting.PostSaleAsync(invoice);
                _context.SaveChanges();
            }
        }

        /// <summary>Restores stock and removes all ledger/voucher/body rows tied to this invoice.</summary>
        private async Task ReverseInvoiceEffectsAsync(SaleInvoice invoice, List<SaleInvoiceBody> bodies, bool keepBodies = false)
        {
            var branchId = invoice.BranchID ?? 1;

            // Restore stock (an Inward invoice never took any)
            foreach (var body in invoice.IsInward ? [] : bodies)
            {
                if (body.ItemId == null) continue;
                // Putting stock back must work even when stock is already below zero (short sales are allowed).
                await _stock.AdjustAsync(body.ItemId.Value, branchId, body.Quantity ?? 0, allowNegative: true);
            }

            // Remove the sale-invoice receivable ledger row(s)
            var saleLedgers = _context.AccountLedger
                .Where(l => l.TransactionType == TransactionTypes.SaleInvoice && l.ReferenceId == invoice.SaleId)
                .ToList();
            foreach (var historical in saleLedgers) historical.IsVoid = true;

            // Remove auto-receipt voucher(s) + their ledger rows
            var vouchers = _context.PaymentVoucher.Where(v => v.SaleId == invoice.SaleId).ToList();
            foreach (var v in vouchers)
            {
                var receiptLedgers = _context.AccountLedger
                    .Where(l => l.TransactionType == TransactionTypes.Receipt && l.ReferenceId == v.VoucherId)
                    .ToList();
                foreach (var historical in receiptLedgers) historical.IsVoid = true;
            }
            foreach (var historical in vouchers) historical.IsVoid = true;

            // Void the matching double-entry voucher, if one was posted
            if (_accountingOptions.PostToGeneralLedger && invoice.GLVoucherId != null)
            {
                await _ledgerPosting.VoidAsync(invoice.GLVoucherId);
                invoice.GLVoucherId = null;
            }

            // Remove the old line items
            if (!keepBodies) _context.SaleInvoiceBody.RemoveRange(bodies);
        }

        private static string GetPaymentModeLabel(int? mode) => mode switch
        {
            1 => "Cash",
            2 => "Cheque",
            3 => "Bank Transfer",
            _ => "Credit"
        };
    }
}
