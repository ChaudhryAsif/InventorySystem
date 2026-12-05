namespace InventorySystem.Models
{
    public class SaleInvoiceViewModel
    {
        public int? SaleId { get; set; }   // null/0 = new invoice, > 0 = edit
        public int? ProductionOrderId { get; set; }
        public bool IsInward { get; set; }
        public string? InwardPartyName { get; set; }   // filled by the server from the chosen party
        public int? GatePassId { get; set; }   // first gate pass, kept for older screens and reports
        public List<int>? GatePassIds { get; set; }   // every gate pass on the invoice
        public DateTime? SaleDate { get; set; }
        public string? CustomerID { get; set; }
        public int? BranchID { get; set; }
        public int? PaymentMode { get; set; }
        public string? RefNo { get; set; }
        public decimal GSTPer { get; set; }
        public decimal GSTAmount { get; set; }
        public decimal Discount { get; set; }
        public decimal FreightExp { get; set; }
        public decimal OtherExp { get; set; }
        public decimal TotalAmount { get; set; }
        public decimal NetAmount { get; set; }
        public string? Remarks { get; set; }
        public List<SaleItemViewModel> Items { get; set; } = [];
    }

    public class SaleItemViewModel
    {
        public long? ItemId { get; set; }
        public string? Desc { get; set; }
        public decimal Quantity { get; set; }
        public decimal SalePrice { get; set; }
        public decimal DiscPer { get; set; }
        public decimal DiscAmt { get; set; }
        public decimal Total { get; set; }
    }
}
