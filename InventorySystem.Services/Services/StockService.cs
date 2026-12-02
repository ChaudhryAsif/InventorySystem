using InventorySystem.Core.Models;
using InventorySystem.Data;
using Microsoft.EntityFrameworkCore;

namespace InventorySystem.Core.Services
{
    public class StockService : IStockService
    {
        private readonly ApplicationDbContext _context;

        public StockService(ApplicationDbContext context)
        {
            _context = context;
        }

        // Finds the Stock row for (itemId, branchId); creates it if missing, else adjusts Quantity.
        public async Task AdjustAsync(long itemId, int branchId, decimal delta, bool allowNegative = false)
        {
            if (_context.RestrictBranches && !_context.AllowedBranchIds.Contains(branchId)) throw new InvalidOperationException("Branch access denied.");
            var stock = _context.Stock.Local.FirstOrDefault(s => s.ItemId == itemId && s.BranchId == branchId)
                ?? await _context.Stock.FirstOrDefaultAsync(s => s.ItemId == itemId && s.BranchId == branchId);
            if (itemId <= 0 || branchId <= 0) throw new InvalidOperationException("Invalid item or branch.");
            if (!allowNegative && (stock?.Quantity ?? 0) + delta < 0) throw new InvalidOperationException("Insufficient stock for this operation.");
            if (stock == null)
            {
                _context.Stock.Add(new Stock { ItemId = itemId, BranchId = branchId, Quantity = delta, LastUpdated = DateTime.Now });
            }
            else
            {
                stock.Quantity += delta;
                stock.LastUpdated = DateTime.Now;
            }
        }
    }
}
