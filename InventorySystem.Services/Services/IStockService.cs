namespace InventorySystem.Core.Services
{
    public interface IStockService
    {
        // allowNegative: a sale made from a gate pass may take stock below zero.
        Task AdjustAsync(long itemId, int branchId, decimal delta, bool allowNegative = false);
    }
}
